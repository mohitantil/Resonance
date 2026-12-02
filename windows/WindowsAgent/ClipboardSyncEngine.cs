using System;
using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace WindowsAgent
{
    public class ClipboardSyncEngine
    {
        private string? _hotspotIp = null;
        private int _signalingPort = 7777;

        private readonly ClipboardDatabase _db;
        private readonly StorageSettings _storageSettings;
        private readonly SessionCrypto _crypto = new();
        private ClientWebSocket? _webSocket;
        private CancellationTokenSource? _wsCancellation;
        private Timer? _heartbeatTimer;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private long _lastReceiveTick;
        private long _lastPingSentTick;
        private int _unackedPings;
        private int _approvalInFlight;
        private long _connectionEpoch;

        private volatile string? _lastClipboardContent;
        private string? _pendingOutboundClipboard = null;
        private string? _pendingOutboundClipboardId = null;

        public event Action<string>? StatusChanged;
        public event Action<string>? ClipboardReceived;
        public event Action? FilesAvailableReceived;
        public event Action<PeerApprovalRequest>? ApprovalRequested;
        public event Action<PeerApprovalRequest>? ApprovalCancelled;
        public event Action<JObject>? NotificationReceived;
        public event Action<string>? NotificationDismissedReceived;

        public bool IsEncrypted => _crypto.IsEstablished;
        public bool IsApproved { get; private set; }
        public bool IsApprovalInFlight => Volatile.Read(ref _approvalInFlight) != 0;
        public bool IsAuthenticated => IsConnected && IsEncrypted && IsApproved;
        public SessionCrypto Crypto => _crypto;
        public string? SessionToken { get; private set; }
        public string? LastConnectError { get; private set; }
        public bool WasRejectedByPeer { get; private set; }
        public bool IsHotspotMode { get; private set; } = true;
        public bool IsConnected => _webSocket?.State == WebSocketState.Open;
        public string? ConnectedIp => _hotspotIp ?? _storageSettings.LastConnectedIp;

        public string? ConnectedPeerDeviceId { get; private set; }
        public string? ConnectedPeerName { get; private set; }
        public string? ConnectedPeerPlatform { get; private set; }

        public bool IsAnyPeerConnected => IsAuthenticated || (App.PeerServer?.ConnectedClientsCount > 0);

        public ClipboardSyncEngine(ClipboardDatabase db, StorageSettings? storageSettings = null)
        {
            _db = db;
            _storageSettings = storageSettings ?? App.StorageSettings;
        }

        public void ResetRejectionState()
        {
            WasRejectedByPeer = false;
        }

        public void UpdateEndpoint(string ip, int port)
        {
            _hotspotIp = ip;
            _signalingPort = port;
        }

        public void UpdateExpectedPeerMeta(string? deviceId, string? deviceName, string? platform)
        {
            ConnectedPeerDeviceId = deviceId;
            ConnectedPeerName = deviceName;
            ConnectedPeerPlatform = platform;
        }

        private void ForceCleanupDeadSocket(long? expectedEpoch = null, ClientWebSocket? expectedWs = null)
        {
            if (expectedEpoch.HasValue && Interlocked.Read(ref _connectionEpoch) != expectedEpoch.Value)
                return;
            if (expectedWs != null && !ReferenceEquals(_webSocket, expectedWs))
                return;

            _heartbeatTimer?.Dispose();
            _heartbeatTimer = null;
            IsApproved = false;
            Interlocked.Exchange(ref _approvalInFlight, 0);
            SessionToken = null;
            ConnectedPeerDeviceId = null;
            ConnectedPeerName = null;
            ConnectedPeerPlatform = null;
            _crypto.Reset();
            try { _webSocket?.Abort(); } catch { }
            try { _webSocket?.Dispose(); } catch { }
            _webSocket = null;
        }

        private async Task DisconnectPolicyViolationAsync(string reason, long expectedEpoch, ClientWebSocket expectedWs)
        {
            if (Interlocked.Read(ref _connectionEpoch) != expectedEpoch || !ReferenceEquals(_webSocket, expectedWs))
                return;

            _heartbeatTimer?.Dispose();
            _heartbeatTimer = null;
            IsApproved = false;
            Interlocked.Exchange(ref _approvalInFlight, 0);
            _wsCancellation?.Cancel();

            if (expectedWs.State == WebSocketState.Open)
            {
                try
                {
                    await expectedWs.CloseAsync(
                        WebSocketCloseStatus.PolicyViolation,
                        reason,
                        CancellationToken.None);
                }
                catch { }
            }

            ForceCleanupDeadSocket(expectedEpoch, expectedWs);
        }

        public async Task ConnectAsync()
        {
            if (_webSocket?.State == WebSocketState.Open) return;

            long myEpoch = Interlocked.Increment(ref _connectionEpoch);
            LastConnectError = null;
            try
            {
                _heartbeatTimer?.Dispose();
                _heartbeatTimer = null;
                _wsCancellation?.Cancel();
                var oldWs = _webSocket;
                _webSocket = null;
                try { oldWs?.Dispose(); } catch { }

                var targetIp = _hotspotIp ?? _storageSettings.LastConnectedIp;
                if (string.IsNullOrEmpty(targetIp))
                {
                    LastConnectError = "No peer IP configured";
                    Debug.WriteLine("ClipboardSyncEngine: ConnectAsync aborted - no IP specified.");
                    return;
                }

                _wsCancellation = new CancellationTokenSource();
                var newWs = new ClientWebSocket();
                newWs.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
                _webSocket = newWs;

                var uri = new Uri($"ws://{targetIp}:{_signalingPort}/sync");
                StatusChanged?.Invoke("Connecting to peer agent...");

                using (var connectTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_wsCancellation.Token))
                {
                    connectTimeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
                    await newWs.ConnectAsync(uri, connectTimeoutCts.Token);
                }

                Interlocked.Exchange(ref _lastReceiveTick, Environment.TickCount64);
                Interlocked.Exchange(ref _lastPingSentTick, Environment.TickCount64);
                Interlocked.Exchange(ref _unackedPings, 0);
                StatusChanged?.Invoke("Connected ✓");

                await InitiateKeyExchangeAsync();

                _ = Task.Run(() => ReceiveLoopAsync(newWs, myEpoch, _wsCancellation.Token));

                _heartbeatTimer = new Timer(
                    _ => _ = SendHeartbeatAsync(),
                    null,
                    TimeSpan.FromSeconds(25),
                    TimeSpan.FromSeconds(25));
            }
            catch (OperationCanceledException)
            {
                LastConnectError = $"Connection to {_hotspotIp} timed out";
                ForceCleanupDeadSocket(myEpoch);
                StatusChanged?.Invoke(LastConnectError);
            }
            catch (Exception ex)
            {
                LastConnectError = ex.Message;
                ForceCleanupDeadSocket(myEpoch);
                StatusChanged?.Invoke($"Connection failed: {ex.Message}");
                Debug.WriteLine($"WebSocket connection failed: {ex}");
            }
        }

        public async Task DisconnectAsync()
        {
            _heartbeatTimer?.Dispose();
            _heartbeatTimer = null;
            _wsCancellation?.Cancel();

            if (_webSocket?.State == WebSocketState.Open)
            {
                try
                {
                    await _webSocket.CloseAsync(
                        WebSocketCloseStatus.NormalClosure,
                        "Client disconnecting",
                        CancellationToken.None);
                }
                catch { }
            }

            _webSocket?.Dispose();
            _webSocket = null;
            IsApproved = false;
            Interlocked.Exchange(ref _approvalInFlight, 0);
            SessionToken = null;
            ConnectedPeerDeviceId = null;
            ConnectedPeerName = null;
            ConnectedPeerPlatform = null;
            _crypto.Reset();
            StatusChanged?.Invoke(App.PeerServer?.ConnectedClientsCount > 0 ? "Connected ✓" : "Disconnected");
        }

        public async Task ManualDisconnectAllAsync()
        {
            App.Monitor.SetManualDisconnect(true);
            await DisconnectAsync();
            if (App.PeerServer != null)
            {
                await App.PeerServer.DisconnectAllAsync();
            }
            StatusChanged?.Invoke("Manually disconnected");
        }

        public async Task OnWindowsClipboardChangedAsync(string text)
        {
            if (text == _lastClipboardContent) return;
            await SendClipboardTextAsync(text);
        }

        public async Task<bool> SendClipboardTextAsync(string text, string? existingClipboardId = null)
        {
            if (string.IsNullOrEmpty(text)) return false;

            _lastClipboardContent = text;
            var clipboardId = existingClipboardId ?? Guid.NewGuid().ToString();
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (existingClipboardId == null)
            {
                _db.InsertItem(clipboardId, "windows", text, timestamp);
            }

            var innerPayload = new
            {
                type = "clipboard",
                clipboardId,
                source = "windows",
                senderDeviceId = _storageSettings.DeviceId,
                senderName = _storageSettings.DisplayName,
                content = text
            };
            var innerJson = JsonConvert.SerializeObject(innerPayload);

            bool sentAny = false;

            if (IsAuthenticated)
            {
                var encryptedPayload = _crypto.Encrypt(innerJson);
                var envelopeJson = JsonConvert.SerializeObject(new
                {
                    type = "encrypted",
                    payload = encryptedPayload
                });
                try
                {
                    await SendRawAsync(envelopeJson, throwOnError: true);
                    sentAny = true;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Error sending clipboard over outbound WS: {ex}");
                }
            }

            if (App.PeerServer != null && App.PeerServer.ConnectedClientsCount > 0)
            {
                await App.PeerServer.SendEncryptedToAllClientsAsync(innerJson);
                sentAny = true;
            }

            if (sentAny)
            {
                StatusChanged?.Invoke($"Sent: {text[..Math.Min(text.Length, 30)]}...");
                _pendingOutboundClipboard = null;
                _pendingOutboundClipboardId = null;
                return true;
            }
            else
            {
                _pendingOutboundClipboard = text;
                _pendingOutboundClipboardId = clipboardId;
                _lastClipboardContent = null;
                StatusChanged?.Invoke($"Queued for send ({text[..Math.Min(text.Length, 20)]}...)");
                return false;
            }
        }

        public async Task FlushPendingClipboardAsync()
        {
            if (!string.IsNullOrEmpty(_pendingOutboundClipboard))
            {
                var queuedText = _pendingOutboundClipboard;
                var queuedId = _pendingOutboundClipboardId;
                await SendClipboardTextAsync(queuedText, queuedId);
            }
        }

        private async Task ReceiveLoopAsync(ClientWebSocket ws, long epoch, CancellationToken ct)
        {
            var buffer = new byte[8192];

            try
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open && ReferenceEquals(_webSocket, ws))
                {
                    using var messageBuilder = new MemoryStream();
                    WebSocketReceiveResult result;

                    do
                    {
                        result = await ws.ReceiveAsync(
                            new ArraySegment<byte>(buffer), ct);

                        Interlocked.Exchange(ref _lastReceiveTick, Environment.TickCount64);
                        Interlocked.Exchange(ref _unackedPings, 0);

                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            if (result.CloseStatus == WebSocketCloseStatus.PolicyViolation)
                            {
                                WasRejectedByPeer = true;
                                StatusChanged?.Invoke("Connection declined or revoked on peer");
                            }
                            else
                            {
                                StatusChanged?.Invoke("Peer disconnected");
                            }
                            return;
                        }

                        if (messageBuilder.Length + result.Count > 1_048_576)
                        {
                            WasRejectedByPeer = true;
                            LastConnectError = "Frame exceeds 1 MB limit";
                            await ws.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Frame exceeds 1 MB limit", CancellationToken.None);
                            return;
                        }

                        messageBuilder.Write(buffer, 0, result.Count);
                    }
                    while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Text)
                    {
                        var json = Encoding.UTF8.GetString(
                            messageBuilder.GetBuffer(), 0, (int)messageBuilder.Length);
                        RouteIncomingMessage(json, isDecrypted: false, ws, epoch);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"WebSocket receive error: {ex}");
                StatusChanged?.Invoke("Connection lost, will retry...");
            }
            finally
            {
                ForceCleanupDeadSocket(epoch, ws);
            }
        }

        private async Task InitiateKeyExchangeAsync()
        {
            try
            {
                _crypto.GenerateKeyPair();
                var ephPub = _crypto.GetPublicKeyBase64();
                var (idPub, idPriv) = _storageSettings.GetOrCreateIdentityKeyPair();
                var transcript = SessionCrypto.BuildKeyExchangeTranscript(_storageSettings.DeviceId, "windows", idPub, ephPub);
                var keySig = SessionCrypto.SignTranscript(idPriv, transcript);

                var payload = new
                {
                    type = "key_exchange",
                    pubKey = ephPub,
                    identityPubKey = idPub,
                    keySig,
                    deviceId = _storageSettings.DeviceId,
                    deviceName = _storageSettings.DisplayName,
                    platform = "windows"
                };
                var json = JsonConvert.SerializeObject(payload);
                await SendRawAsync(json);

                StatusChanged?.Invoke("🔑 Key exchange initiated...");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Key exchange initiation failed: {ex}");
            }
        }

        private void RouteIncomingMessage(string json, bool isDecrypted, ClientWebSocket ws, long epoch)
        {
            try
            {
                if (!ReferenceEquals(_webSocket, ws) || Interlocked.Read(ref _connectionEpoch) != epoch)
                    return;

                JObject? obj;
                try { obj = JObject.Parse(json); }
                catch { return; }

                var type = obj["type"]?.ToString();

                switch (type)
                {
                    case "key_exchange":
                        if (isDecrypted || IsApproved || _crypto.IsEstablished)
                            return;

                        var remotePubKey = obj["pubKey"]?.ToString();
                        var token = obj["sessionToken"]?.ToString();
                        var netMode = (obj["networkMode"]?.ToString() ?? "").Trim();
                        var rDevId = (obj["deviceId"]?.ToString() ?? "").Trim();
                        var rDevName = obj["deviceName"]?.ToString() ?? ConnectedPeerName ?? "Peer Device";
                        var rPlat = obj["platform"]?.ToString() ?? "unknown";
                        var identityPubKey = obj["identityPubKey"]?.ToString();
                        var keySig = obj["keySig"]?.ToString();

                        if (string.IsNullOrWhiteSpace(token))
                        {
                            WasRejectedByPeer = true;
                            LastConnectError = "Missing session token in key exchange";
                            _ = DisconnectPolicyViolationAsync("Missing session token", epoch, ws);
                            return;
                        }

                        if (!string.Equals(netMode, "HOTSPOT_DIRECT", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(netMode, "SHARED_WIFI_LAN", StringComparison.OrdinalIgnoreCase))
                        {
                            WasRejectedByPeer = true;
                            LastConnectError = "Missing or invalid networkMode in key exchange";
                            _ = DisconnectPolicyViolationAsync("Invalid networkMode", epoch, ws);
                            return;
                        }

                        var pinned = string.IsNullOrEmpty(rDevId) ? null : _db.GetTrustedDevice(rDevId);
                        var eval = PeerTrustEvaluator.EvaluateKeyExchange(
                            rDevId, rPlat, remotePubKey, identityPubKey, keySig, netMode, pinned);

                        if (eval.Status == PeerTrustStatus.Rejected)
                        {
                            WasRejectedByPeer = true;
                            LastConnectError = eval.RejectReason;
                            StatusChanged?.Invoke($"⛔ {eval.RejectReason}");
                            _ = DisconnectPolicyViolationAsync(eval.RejectReason, epoch, ws);
                            return;
                        }

                        if (eval.Status == PeerTrustStatus.Trusted)
                        {
                            CompleteOutboundHandshake(rDevId, rDevName, eval.NormalizedPlatform, identityPubKey!, remotePubKey!, token, netMode);
                            return;
                        }

                        var handler = ApprovalRequested;
                        if (handler == null)
                        {
                            WasRejectedByPeer = true;
                            LastConnectError = "No UI available to approve pairing";
                            _ = DisconnectPolicyViolationAsync("No UI to approve", epoch, ws);
                            return;
                        }

                        if (Interlocked.CompareExchange(ref _approvalInFlight, 1, 0) != 0)
                            return;

                        _ = Task.Run(async () =>
                        {
                            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                            var req = new PeerApprovalRequest(rDevId, rDevName, eval.NormalizedPlatform, eval.Fingerprint, tcs);
                            bool approved = false;
                            try
                            {
                                handler.Invoke(req);
                                using var delayCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                                using var reg = delayCts.Token.Register(() => tcs.TrySetResult(false));
                                approved = await tcs.Task;

                                bool stillCurrent = ReferenceEquals(_webSocket, ws) &&
                                                    Interlocked.Read(ref _connectionEpoch) == epoch &&
                                                    ws.State == WebSocketState.Open;

                                if (!stillCurrent)
                                    return;

                                if (!approved)
                                {
                                    WasRejectedByPeer = true;
                                    LastConnectError = "Connection declined by user";
                                    StatusChanged?.Invoke("Connection declined");
                                    await DisconnectPolicyViolationAsync("Declined by user", epoch, ws);
                                    return;
                                }

                                CompleteOutboundHandshake(rDevId, rDevName, eval.NormalizedPlatform, identityPubKey!, remotePubKey!, token, netMode);
                            }
                            catch (Exception ex)
                            {
                                Debug.WriteLine($"ClipboardSyncEngine outbound approval error: {ex.Message}");
                                await DisconnectPolicyViolationAsync("Handshake error", epoch, ws);
                            }
                            finally
                            {
                                Interlocked.Exchange(ref _approvalInFlight, 0);
                                if (!approved || !ReferenceEquals(_webSocket, ws) || ws.State != WebSocketState.Open)
                                    ApprovalCancelled?.Invoke(req);
                            }
                        });
                        break;

                    case "encrypted":
                        if (isDecrypted || !IsApproved || !_crypto.IsEstablished) return;
                        var encPayload = obj["payload"]?.ToString();
                        if (encPayload != null)
                        {
                            string decrypted;
                            try { decrypted = _crypto.Decrypt(encPayload); }
                            catch { return; }
                            RouteIncomingMessage(decrypted, isDecrypted: true, ws, epoch);
                        }
                        break;

                    case "clipboard":
                    case null:
                        if (!isDecrypted || !IsApproved || !_crypto.IsEstablished) return;
                        if (obj["content"] != null || obj["clipboardId"] != null)
                        {
                            AcceptExternalClipboardPayload(obj);
                        }
                        break;

                    case "files_available":
                        if (!isDecrypted || !IsApproved || !_crypto.IsEstablished) return;
                        FilesAvailableReceived?.Invoke();
                        break;

                    case "notification":
                        if (!isDecrypted || !IsApproved || !_crypto.IsEstablished) return;
                        if (!string.Equals(ConnectedPeerPlatform, "android", StringComparison.OrdinalIgnoreCase)) return;
                        NotificationReceived?.Invoke(obj);
                        break;

                    case "notification_dismissed":
                        if (!isDecrypted || !IsApproved || !_crypto.IsEstablished) return;
                        if (!string.Equals(ConnectedPeerPlatform, "android", StringComparison.OrdinalIgnoreCase)) return;
                        var dismissKey = obj["key"]?.ToString() ?? "";
                        if (!string.IsNullOrEmpty(dismissKey))
                            NotificationDismissedReceived?.Invoke(dismissKey);
                        break;

                    case "pong":
                        break;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error routing incoming message: {ex}");
            }
        }

        private void CompleteOutboundHandshake(
            string deviceId,
            string deviceName,
            string normalizedPlatform,
            string identityPubKey,
            string remotePubKey,
            string sessionToken,
            string? netMode)
        {
            ConnectedPeerDeviceId = deviceId;
            ConnectedPeerName = deviceName;
            ConnectedPeerPlatform = normalizedPlatform;
            _crypto.DeriveSharedSecret(remotePubKey);
            SessionToken = sessionToken;
            IsHotspotMode = string.Equals(netMode, "HOTSPOT_DIRECT", StringComparison.OrdinalIgnoreCase);
            IsApproved = true;

            _db.AddTrustedDevice(deviceId, deviceName, normalizedPlatform, identityPubKey);
            StatusChanged?.Invoke($"🔒 Encrypted session ({(IsHotspotMode ? "Hotspot" : "Shared Wi-Fi")})");

            if (!string.IsNullOrEmpty(_pendingOutboundClipboard))
            {
                var queuedText = _pendingOutboundClipboard;
                var queuedId = _pendingOutboundClipboardId;
                _ = Task.Run(() => SendClipboardTextAsync(queuedText, queuedId));
            }

            FilesAvailableReceived?.Invoke();
        }

        public void AcceptExternalClipboardPayload(JObject obj)
        {
            var content = obj["content"]?.ToString();
            if (content == null) return;

            var clipboardId = obj["clipboardId"]?.ToString() ?? Guid.NewGuid().ToString();
            var senderDeviceId = obj["senderDeviceId"]?.ToString();
            var source = obj["source"]?.ToString() ?? "android";

            // Prevent self-echo: drop if originated from this exact device ID (or legacy "windows" with no senderDeviceId)
            if (!string.IsNullOrEmpty(senderDeviceId))
            {
                if (senderDeviceId == _storageSettings.DeviceId) return;
            }
            else if (source == "windows")
            {
                return;
            }

            if (_db.ExistsById(clipboardId)) return;

            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var displaySource = obj["senderName"]?.ToString() ?? source;
            _db.InsertItem(clipboardId, displaySource, content, timestamp);

            _lastClipboardContent = content;

            Application.Current?.Dispatcher.Invoke(() =>
            {
                SetClipboardWithRetry(content);
                ClipboardReceived?.Invoke(content);
                StatusChanged?.Invoke($"Received: {content[..Math.Min(content.Length, 30)]}...");
            });
        }

        /// <summary>
        /// Copies text onto the Windows clipboard with COM-lock retry while suppressing
        /// outgoing DeviceSync clipboard echo only when the write succeeds.
        /// </summary>
        public bool CopyToClipboardSafely(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            var prev = _lastClipboardContent;
            _lastClipboardContent = text;
            bool ok = false;
            try
            {
                if (Application.Current?.Dispatcher != null && !Application.Current.Dispatcher.CheckAccess())
                {
                    Application.Current.Dispatcher.Invoke(() => ok = SetClipboardWithRetry(text));
                }
                else if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
                {
                    ok = SetClipboardWithRetry(text);
                }
            }
            catch
            {
                ok = false;
            }
            if (!ok)
            {
                _lastClipboardContent = prev;
            }
            return ok;
        }

        private bool SetClipboardWithRetry(string text, int maxRetries = 3)
        {
            for (int i = 0; i < maxRetries; i++)
            {
                try
                {
                    if (string.IsNullOrEmpty(text))
                        Clipboard.Clear();
                    else
                        Clipboard.SetText(text);
                    return true;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Clipboard.SetText attempt {i + 1} failed: {ex.Message}");
                    if (i < maxRetries - 1)
                        Thread.Sleep(100);
                }
            }
            return false;
        }

        private async Task SendHeartbeatAsync()
        {
            if (_webSocket?.State != WebSocketState.Open) return;

            // Only tear down if multiple active ping probes went unanswered after sending — never on a single post-minimize wakeup jump
            long now = Environment.TickCount64;
            long lastRecv = Interlocked.Read(ref _lastReceiveTick);
            long lastPing = Interlocked.Read(ref _lastPingSentTick);
            if (lastPing > lastRecv && now - lastPing > 15_000)
            {
                int missed = Interlocked.Increment(ref _unackedPings);
                if (missed >= 3 && now - lastRecv > 90_000)
                {
                    Debug.WriteLine("WebSocket heartbeat timeout (3 missed pongs) — resetting socket.");
                    ForceCleanupDeadSocket();
                    StatusChanged?.Invoke("Connection lost, reconnecting...");
                    return;
                }
            }

            try
            {
                Interlocked.Exchange(ref _lastPingSentTick, Environment.TickCount64);
                var ping = JsonConvert.SerializeObject(new { type = "ping" });
                await SendRawAsync(ping, throwOnError: true);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Heartbeat send failed, resetting dead socket: {ex.Message}");
                ForceCleanupDeadSocket();
                StatusChanged?.Invoke("Connection lost, reconnecting...");
            }
        }

        public async Task SendRawAsync(string json, bool throwOnError = false)
        {
            var ws = _webSocket;
            if (ws?.State != WebSocketState.Open) return;

            var bytes = Encoding.UTF8.GetBytes(json);
            await _sendLock.WaitAsync();
            try
            {
                if (ws.State == WebSocketState.Open)
                {
                    await ws.SendAsync(
                        new ArraySegment<byte>(bytes),
                        WebSocketMessageType.Text,
                        true,
                        _wsCancellation?.Token ?? CancellationToken.None);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"SendRawAsync error: {ex}");
                if (throwOnError) throw;
            }
            finally
            {
                _sendLock.Release();
            }
        }
    }
}
