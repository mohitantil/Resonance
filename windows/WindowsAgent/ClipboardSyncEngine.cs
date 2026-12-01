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
        private readonly SessionCrypto _crypto = new();
        private ClientWebSocket? _webSocket;
        private CancellationTokenSource? _wsCancellation;
        private Timer? _heartbeatTimer;
        private readonly SemaphoreSlim _sendLock = new(1, 1);
        private long _lastReceiveTick;
        private long _lastPingSentTick;
        private int _unackedPings;

        private volatile string? _lastClipboardContent;
        private string? _pendingOutboundClipboard = null;
        private string? _pendingOutboundClipboardId = null;

        public event Action<string>? StatusChanged;
        public event Action<string>? ClipboardReceived;
        public event Action? FilesAvailableReceived;

        public bool IsEncrypted => _crypto.IsEstablished;
        public SessionCrypto Crypto => _crypto;
        public string? SessionToken { get; private set; }
        public string? LastConnectError { get; private set; }
        public bool WasRejectedByPeer { get; private set; }
        public bool IsHotspotMode { get; private set; } = true;
        public bool IsConnected => _webSocket?.State == WebSocketState.Open;
        public string? ConnectedIp => _hotspotIp ?? App.StorageSettings?.LastConnectedIp;

        public string? ConnectedPeerDeviceId { get; private set; }
        public string? ConnectedPeerName { get; private set; }
        public string? ConnectedPeerPlatform { get; private set; }

        public bool IsAnyPeerConnected => IsConnected || (App.PeerServer?.ConnectedClientsCount > 0);

        public ClipboardSyncEngine(ClipboardDatabase db)
        {
            _db = db;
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

        private void ForceCleanupDeadSocket()
        {
            _heartbeatTimer?.Dispose();
            _heartbeatTimer = null;
            SessionToken = null;
            ConnectedPeerDeviceId = null;
            ConnectedPeerName = null;
            ConnectedPeerPlatform = null;
            _crypto.Reset();
            try { _webSocket?.Abort(); } catch { }
            try { _webSocket?.Dispose(); } catch { }
            _webSocket = null;
        }

        public async Task ConnectAsync()
        {
            if (_webSocket?.State == WebSocketState.Open) return;

            LastConnectError = null;
            try
            {
                _heartbeatTimer?.Dispose();
                _heartbeatTimer = null;
                _wsCancellation?.Cancel();
                _webSocket?.Dispose();

                var targetIp = _hotspotIp ?? App.StorageSettings?.LastConnectedIp;
                if (string.IsNullOrEmpty(targetIp))
                {
                    LastConnectError = "No peer IP configured";
                    Debug.WriteLine("ClipboardSyncEngine: ConnectAsync aborted - no IP specified.");
                    return;
                }

                _wsCancellation = new CancellationTokenSource();
                _webSocket = new ClientWebSocket();
                _webSocket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

                var uri = new Uri($"ws://{targetIp}:{_signalingPort}/sync");
                StatusChanged?.Invoke("Connecting to peer agent...");

                using (var connectTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_wsCancellation.Token))
                {
                    connectTimeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
                    await _webSocket.ConnectAsync(uri, connectTimeoutCts.Token);
                }

                Interlocked.Exchange(ref _lastReceiveTick, Environment.TickCount64);
                Interlocked.Exchange(ref _lastPingSentTick, Environment.TickCount64);
                Interlocked.Exchange(ref _unackedPings, 0);
                StatusChanged?.Invoke("Connected ✓");

                await InitiateKeyExchangeAsync();

                _ = Task.Run(() => ReceiveLoopAsync(_wsCancellation.Token));

                _heartbeatTimer = new Timer(
                    _ => _ = SendHeartbeatAsync(),
                    null,
                    TimeSpan.FromSeconds(25),
                    TimeSpan.FromSeconds(25));
            }
            catch (OperationCanceledException)
            {
                LastConnectError = $"Connection to {_hotspotIp} timed out";
                ForceCleanupDeadSocket();
                StatusChanged?.Invoke(LastConnectError);
            }
            catch (Exception ex)
            {
                LastConnectError = ex.Message;
                ForceCleanupDeadSocket();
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
                senderDeviceId = App.StorageSettings.DeviceId,
                senderName = App.StorageSettings.DisplayName,
                content = text
            };
            var innerJson = JsonConvert.SerializeObject(innerPayload);

            bool sentAny = false;

            if (_webSocket?.State == WebSocketState.Open && _crypto.IsEstablished)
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

        private async Task ReceiveLoopAsync(CancellationToken ct)
        {
            var buffer = new byte[8192];

            try
            {
                while (!ct.IsCancellationRequested && _webSocket?.State == WebSocketState.Open)
                {
                    using var messageBuilder = new MemoryStream();
                    WebSocketReceiveResult result;

                    do
                    {
                        result = await _webSocket.ReceiveAsync(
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

                        messageBuilder.Write(buffer, 0, result.Count);
                    }
                    while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Text)
                    {
                        var json = Encoding.UTF8.GetString(
                            messageBuilder.GetBuffer(), 0, (int)messageBuilder.Length);
                        RouteIncomingMessage(json);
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
                ForceCleanupDeadSocket();
            }
        }

        private async Task InitiateKeyExchangeAsync()
        {
            try
            {
                _crypto.GenerateKeyPair();
                var payload = new
                {
                    type = "key_exchange",
                    pubKey = _crypto.GetPublicKeyBase64(),
                    deviceId = App.StorageSettings.DeviceId,
                    deviceName = App.StorageSettings?.DisplayName ?? Environment.MachineName,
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

        private void RouteIncomingMessage(string json, bool isDecrypted = false)
        {
            try
            {
                JObject? obj;
                try { obj = JObject.Parse(json); }
                catch { return; }

                var type = obj["type"]?.ToString();

                switch (type)
                {
                    case "key_exchange":
                        var remotePubKey = obj["pubKey"]?.ToString();
                        var token = obj["sessionToken"]?.ToString();
                        var netMode = obj["networkMode"]?.ToString();
                        var rDevId = obj["deviceId"]?.ToString();
                        var rDevName = obj["deviceName"]?.ToString();
                        var rPlat = obj["platform"]?.ToString();
                        if (!string.IsNullOrEmpty(rDevId)) ConnectedPeerDeviceId = rDevId;
                        if (!string.IsNullOrEmpty(rDevName)) ConnectedPeerName = rDevName;
                        if (!string.IsNullOrEmpty(rPlat)) ConnectedPeerPlatform = rPlat;

                        if (remotePubKey != null)
                        {
                            _crypto.DeriveSharedSecret(remotePubKey);
                            SessionToken = token;
                            IsHotspotMode = netMode != "SHARED_WIFI_LAN" || (!string.IsNullOrEmpty(_hotspotIp) && PeerServer.IsHotspotIp(_hotspotIp));
                            if (!string.IsNullOrEmpty(ConnectedPeerDeviceId) && !string.IsNullOrEmpty(ConnectedPeerName))
                            {
                                _db.AddTrustedDevice(ConnectedPeerDeviceId, ConnectedPeerName, ConnectedPeerPlatform ?? "unknown");
                            }
                            StatusChanged?.Invoke($"🔒 Encrypted session ({(IsHotspotMode ? "Hotspot" : "Shared Wi-Fi")})");

                            if (!string.IsNullOrEmpty(_pendingOutboundClipboard))
                            {
                                var queuedText = _pendingOutboundClipboard;
                                var queuedId = _pendingOutboundClipboardId;
                                _ = Task.Run(() => SendClipboardTextAsync(queuedText, queuedId));
                            }

                            FilesAvailableReceived?.Invoke();
                        }
                        break;

                    case "encrypted":
                        var encPayload = obj["payload"]?.ToString();
                        if (encPayload != null && _crypto.IsEstablished)
                        {
                            var decrypted = _crypto.Decrypt(encPayload);
                            RouteIncomingMessage(decrypted, isDecrypted: true);
                        }
                        break;

                    case "clipboard":
                    case null:
                        if (!isDecrypted || !_crypto.IsEstablished) return;
                        if (obj["content"] != null || obj["clipboardId"] != null)
                        {
                            AcceptExternalClipboardPayload(obj);
                        }
                        break;

                    case "files_available":
                        if (!isDecrypted || !_crypto.IsEstablished) return;
                        FilesAvailableReceived?.Invoke();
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
                if (senderDeviceId == App.StorageSettings.DeviceId) return;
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

        private void SetClipboardWithRetry(string text, int maxRetries = 3)
        {
            for (int i = 0; i < maxRetries; i++)
            {
                try
                {
                    if (string.IsNullOrEmpty(text))
                        Clipboard.Clear();
                    else
                        Clipboard.SetText(text);
                    return;
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Clipboard.SetText attempt {i + 1} failed: {ex.Message}");
                    if (i < maxRetries - 1)
                        Thread.Sleep(100);
                }
            }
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
