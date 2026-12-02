using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace WindowsAgent
{
    public record PeerApprovalRequest(
        string DeviceId,
        string DeviceName,
        string Platform,
        string Fingerprint,
        TaskCompletionSource<bool> Decision);

    /// <summary>
    /// Embedded user-mode HTTP/1.1 + WebSocket server running on port 7777.
    /// Allows any peer (another Windows PC or an Android phone) to connect to this Windows PC
    /// without requiring administrator rights or netsh URL ACLs.
    /// </summary>
    public class PeerServer
    {
        public class InboundPeerSession
        {
            public string SessionId { get; init; } = Guid.NewGuid().ToString();
            public string RemoteIp { get; init; } = "";
            public bool IsHotspot { get; init; }
            public SessionCrypto Crypto { get; } = new();
            public string SessionToken { get; } = Guid.NewGuid().ToString();
            public WebSocket WebSocket { get; init; } = null!;
            public SemaphoreSlim SendLock { get; } = new(1, 1);
            public string DeviceId { get; set; } = "";
            public string DeviceName { get; set; } = "Peer Device";
            public string Platform { get; set; } = "unknown";
            public volatile bool IsApproved;
            public volatile bool IsHandshakePending;
            public long LastReceiveTick;
            public int UnackedWatchdogs;
        }

        private class StagedServerTransfer
        {
            public TransferQueueItem Item { get; init; } = null!;
            public TransferInfo Info { get; init; } = null!;
            public Action<long, long>? OnProgress { get; init; }
            public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public CancellationToken RegistrationCt { get; init; }
            public CancellationToken WatchdogCt { get; init; }
        }

        private readonly ClipboardDatabase _db;
        private readonly StorageSettings _storageSettings;
        private readonly ClipboardSyncEngine _syncEngine;
        private readonly int _port;

        private TcpListener? _listener;
        private CancellationTokenSource? _cts;

        private readonly ConcurrentDictionary<string, InboundPeerSession> _sessions = new();
        private readonly ConcurrentDictionary<string, StagedServerTransfer> _stagedTransfers = new();

        public event Action<string>? StatusChanged;
        public event Action<TransferEntry>? FileReceived;
        public event Action<TransferEntry>? FileSent;
        public event Action<PeerApprovalRequest>? ApprovalRequested;
        public event Action<PeerApprovalRequest>? ApprovalCancelled;
        public event Action<JObject>? NotificationReceived;
        public event Action<string>? NotificationDismissedReceived;
        public event Action? ClientsChanged;

        public bool HasPendingHandshakes => _sessions.Values.Any(s => s.IsHandshakePending);

        public int ConnectedClientsCount =>
            _sessions.Values.Count(s => s.IsApproved && s.Crypto.IsEstablished && s.WebSocket.State == WebSocketState.Open);

        public bool AreAllClientsOnHotspot
        {
            get
            {
                var approved = _sessions.Values.Where(s => s.IsApproved && s.Crypto.IsEstablished).ToList();
                return approved.Count > 0 && approved.All(s => s.IsHotspot);
            }
        }

        public string? PrimaryConnectedPeerSummary
        {
            get
            {
                var first = _sessions.Values.FirstOrDefault(s => s.IsApproved && s.Crypto.IsEstablished && s.WebSocket.State == WebSocketState.Open);
                return first == null ? null : $"{first.DeviceName} ({first.RemoteIp})";
            }
        }

        internal bool IsPeerConnected(string ip, string? deviceId = null) =>
            _sessions.Values.Any(s =>
                s.IsApproved &&
                s.Crypto.IsEstablished &&
                s.WebSocket.State == WebSocketState.Open &&
                (s.RemoteIp == ip || (!string.IsNullOrEmpty(deviceId) && s.DeviceId == deviceId)));

        internal List<DiscoveredPeer> GetConnectedPeerSnapshots() =>
            _sessions.Values
                .Where(s => s.IsApproved && s.Crypto.IsEstablished && s.WebSocket.State == WebSocketState.Open)
                .Select(s => new DiscoveredPeer(s.RemoteIp, s.DeviceName, s.Platform, s.DeviceId, s.IsHotspot))
                .ToList();

        public PeerServer(ClipboardDatabase db, StorageSettings storageSettings, ClipboardSyncEngine syncEngine, int port = NetworkMonitor.SignalingPort)
        {
            _db = db;
            _storageSettings = storageSettings;
            _syncEngine = syncEngine;
            _port = port;
        }

        public void Start()
        {
            if (_listener != null) return;
            _cts = new CancellationTokenSource();
            try
            {
                _listener = new TcpListener(IPAddress.Any, _port);
                _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _listener.Start();
                Debug.WriteLine($"PeerServer: Listening on TCP 0.0.0.0:{_port}");
                _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"PeerServer: Failed to bind port {_port}: {ex.Message}");
            }
        }

        public void Stop()
        {
            _cts?.Cancel();
            try { _listener?.Stop(); } catch { }
            _listener = null;
            _ = DisconnectAllAsync();
        }

        public async Task DisconnectAllAsync()
        {
            foreach (var kv in _sessions.ToArray())
            {
                if (_sessions.TryRemove(kv.Key, out var session))
                {
                    await CloseSessionQuietlyAsync(session, WebSocketCloseStatus.NormalClosure, "Disconnected");
                }
            }
            ClientsChanged?.Invoke();
        }

        public async Task RevokeAndDisconnectDeviceAsync(string deviceId)
        {
            _db.RevokeTrustedDevice(deviceId);
            foreach (var kv in _sessions.Where(p => p.Value.DeviceId == deviceId).ToArray())
            {
                if (_sessions.TryRemove(kv.Key, out var session))
                {
                    await CloseSessionQuietlyAsync(session, WebSocketCloseStatus.PolicyViolation, "Access revoked");
                }
            }
            ClientsChanged?.Invoke();
        }

        public async Task SendEncryptedToAllClientsAsync(string innerJson)
        {
            foreach (var session in _sessions.Values)
            {
                if (!session.IsApproved || !session.Crypto.IsEstablished || session.WebSocket.State != WebSocketState.Open)
                    continue;

                try
                {
                    var encrypted = session.Crypto.Encrypt(innerJson);
                    var envelope = JsonConvert.SerializeObject(new { type = "encrypted", payload = encrypted });
                    await SendWebSocketTextAsync(session, envelope);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"PeerServer: Error sending encrypted message to {session.SessionId}: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Stages a local file on this Windows server, pushes a files_available notification to
        /// connected client(s), streams via GET /transfer/{token}, and awaits completion.
        /// </summary>
        public async Task<bool> ServeUploadAsync(
            TransferQueueItem item,
            Action<long, long>? onProgress,
            CancellationToken ct)
        {
            if (ConnectedClientsCount == 0) return false;
            var fi = new FileInfo(item.FilePath);
            long maxBytes = FileUploader.GetMaxTransferBytes(AreAllClientsOnHotspot);
            if (!fi.Exists || fi.Length > maxBytes) return false;

            var info = new TransferInfo
            {
                Token = item.Id,
                FileName = fi.Name,
                MimeType = "application/octet-stream",
                Size = fi.Length
            };

            using var timeoutScope = new TransferTimeoutScope(fi.Length, ct);
            var staged = new StagedServerTransfer
            {
                Item = item,
                Info = info,
                OnProgress = (sent, total) =>
                {
                    timeoutScope.Touch();
                    onProgress?.Invoke(sent, total);
                },
                RegistrationCt = ct,
                WatchdogCt = timeoutScope.Token
            };
            _stagedTransfers[info.Token] = staged;

            using var ctReg = ct.Register(() => staged.Completion.TrySetCanceled(ct));
            using var stallReg = timeoutScope.Token.Register(() => staged.Completion.TrySetResult(false));

            try
            {
                var notifyPayload = JsonConvert.SerializeObject(new
                {
                    type = "files_available",
                    count = 1,
                    transfers = new[]
                    {
                        new { token = info.Token, fileName = info.FileName, mimeType = info.MimeType, size = info.Size }
                    }
                });

                await SendEncryptedToAllClientsAsync(notifyPayload);

                // Wait for peer client to stream GET /transfer/{token} + DELETE ack, bounded by 45s stall watchdog & size-scaled deadline
                var completedTask = await Task.WhenAny(staged.Completion.Task, Task.Delay(Timeout.Infinite, timeoutScope.Token));
                if (completedTask == staged.Completion.Task && await staged.Completion.Task)
                {
                    var entry = new TransferEntry
                    {
                        TransferId = info.Token,
                        FileName = info.FileName,
                        FileSize = info.Size,
                        MimeType = info.MimeType,
                        Direction = "sent",
                        Status = "completed",
                        LocalPath = item.FilePath,
                        Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                    };
                    _db.InsertTransfer(entry);
                    FileSent?.Invoke(entry);
                    StatusChanged?.Invoke($"Sent: {info.FileName} ✓");
                    return true;
                }
                if (!ct.IsCancellationRequested && (timeoutScope.TimedOutStall || timeoutScope.TimedOutOverall))
                {
                    string reason = timeoutScope.TimedOutStall ? "stalled (no progress for 45s)" : "timed out";
                    StatusChanged?.Invoke($"Send {reason}: {info.FileName}");
                }
                return false;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"PeerServer: ServeUploadAsync error for {info.FileName}: {ex.Message}");
                return false;
            }
            finally
            {
                _stagedTransfers.TryRemove(info.Token, out _);
            }
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _listener != null)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(ct);
                    _ = Task.Run(() => HandleTcpClientAsync(client, ct), ct);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    Debug.WriteLine($"PeerServer accept error: {ex.Message}");
                    await Task.Delay(200, ct).ConfigureAwait(false);
                }
            }
        }

        private async Task HandleTcpClientAsync(TcpClient client, CancellationToken ct)
        {
            client.NoDelay = true;
            var remoteIp = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "";

            try
            {
                using var netStream = client.GetStream();
                var header = await ReadHttpRequestAsync(netStream, ct);
                if (header == null)
                {
                    client.Close();
                    return;
                }

                var bodyStream = new PrefixedStream(header.LeftoverBytes, netStream);
                var path = header.PathOnly;

                if (header.Method == "GET" && path == "/hello")
                {
                    await HandleHelloAsync(netStream, remoteIp);
                    client.Close();
                    return;
                }

                if (header.Method == "GET" && path == "/sync" && header.IsWebSocketUpgrade)
                {
                    await HandleWebSocketSessionAsync(client, bodyStream, netStream, header, remoteIp, ct);
                    return; // HandleWebSocketSessionAsync disposes TcpClient
                }

                if (header.Method == "GET" && path == "/transfers")
                {
                    await HandleGetTransfersAsync(netStream, header);
                    client.Close();
                    return;
                }

                if (header.Method == "GET" && path.StartsWith("/transfer/", StringComparison.Ordinal))
                {
                    var token = path["/transfer/".Length..];
                    await HandleGetTransferFileAsync(netStream, header, token, ct);
                    client.Close();
                    return;
                }

                if (header.Method == "DELETE" && path.StartsWith("/transfer/", StringComparison.Ordinal))
                {
                    var token = path["/transfer/".Length..];
                    await HandleDeleteTransferAsync(netStream, header, token);
                    client.Close();
                    return;
                }

                if (header.Method == "POST" && path == "/upload")
                {
                    await HandlePostUploadAsync(bodyStream, netStream, header, ct);
                    try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                    await Task.Delay(30, ct);
                    client.Close();
                    return;
                }

                await WriteJsonResponseAsync(netStream, 404, "Not Found", """{"error":"not found"}""");
                try { client.Client.Shutdown(SocketShutdown.Send); } catch { }
                client.Close();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"PeerServer client error ({remoteIp}): {ex.Message}");
                try { client.Close(); } catch { }
            }
        }

        private async Task HandleHelloAsync(Stream stream, string remoteIp)
        {
            bool isHotspot = IsHotspotIp(remoteIp);
            var json = JsonConvert.SerializeObject(new
            {
                status = "ok",
                device = _storageSettings.DisplayName,
                deviceId = _storageSettings.DeviceId,
                platform = "windows",
                protocol = "2.0",
                networkMode = isHotspot ? "HOTSPOT_DIRECT" : "SHARED_WIFI_LAN",
                features = new[] { "clipboard", "file_transfer", "file_upload", "e2ee" }
            });
            await WriteJsonResponseAsync(stream, 200, "OK", json);
        }

        private async Task HandleWebSocketSessionAsync(
            TcpClient client,
            PrefixedStream bodyStream,
            NetworkStream netStream,
            HttpRequestHeader header,
            string remoteIp,
            CancellationToken ct)
        {
            var wsKey = header.GetHeader("sec-websocket-key");
            if (string.IsNullOrWhiteSpace(wsKey))
            {
                await WriteJsonResponseAsync(netStream, 400, "Bad Request", """{"error":"missing websocket key"}""");
                client.Close();
                return;
            }

            var acceptBytes = SHA1.HashData(Encoding.ASCII.GetBytes(wsKey.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"));
            var acceptKey = Convert.ToBase64String(acceptBytes);

            var upgradeResponse =
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {acceptKey}\r\n\r\n";
            var respBytes = Encoding.ASCII.GetBytes(upgradeResponse);
            await netStream.WriteAsync(respBytes, ct);
            await netStream.FlushAsync(ct);

            using var ws = WebSocket.CreateFromStream(bodyStream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(30));
            var session = new InboundPeerSession
            {
                RemoteIp = remoteIp,
                IsHotspot = IsHotspotIp(remoteIp),
                WebSocket = ws,
                LastReceiveTick = Environment.TickCount64
            };
            session.Crypto.GenerateKeyPair();
            _sessions[session.SessionId] = session;

            // Watchdog probes idle connections gently and only aborts after 3 missed live cycles (survives window minimize/OS sleep)
            using var watchdog = new Timer(async _ =>
            {
                if (ws.State != WebSocketState.Open) return;
                long idleMs = Environment.TickCount64 - Volatile.Read(ref session.LastReceiveTick);
                if (idleMs > 40_000)
                {
                    int missed = Interlocked.Increment(ref session.UnackedWatchdogs);
                    if (missed >= 3 && idleMs > 120_000)
                    {
                        Debug.WriteLine($"PeerServer: Watchdog timeout on {session.SessionId}");
                        try { ws.Abort(); } catch { }
                        return;
                    }
                    try { await SendWebSocketTextAsync(session, """{"type":"ping"}"""); }
                    catch { try { ws.Abort(); } catch { } }
                }
            }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));

            var buf = new byte[8192];
            try
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    using var msgMs = new MemoryStream();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await ws.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                        Volatile.Write(ref session.LastReceiveTick, Environment.TickCount64);
                        Interlocked.Exchange(ref session.UnackedWatchdogs, 0);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            try { await ws.CloseOutputAsync(result.CloseStatus ?? WebSocketCloseStatus.NormalClosure, result.CloseStatusDescription ?? "", CancellationToken.None); } catch { }
                            return;
                        }
                        if (msgMs.Length + result.Count > 1_048_576)
                        {
                            await CloseSessionQuietlyAsync(session, WebSocketCloseStatus.MessageTooBig, "Frame exceeds 1 MB limit");
                            return;
                        }
                        msgMs.Write(buf, 0, result.Count);
                    } while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Text)
                    {
                        var text = Encoding.UTF8.GetString(msgMs.GetBuffer(), 0, (int)msgMs.Length);
                        await RouteServerMessageAsync(session, text);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"PeerServer WebSocket session ended ({remoteIp}): {ex.Message}");
            }
            finally
            {
                _sessions.TryRemove(session.SessionId, out _);
                session.Crypto.Reset();
                if (ConnectedClientsCount == 0)
                {
                    foreach (var kv in _stagedTransfers.ToArray())
                    {
                        kv.Value.Completion.TrySetResult(false);
                    }
                }
                ClientsChanged?.Invoke();
                StatusChanged?.Invoke(ConnectedClientsCount > 0 || _syncEngine.IsConnected
                    ? "Connected ✓"
                    : "Peer disconnected");
                try { client.Close(); } catch { }
            }
        }

        private async Task RouteServerMessageAsync(InboundPeerSession session, string rawJson, bool isDecrypted = false)
        {
            JObject obj;
            try { obj = JObject.Parse(rawJson); }
            catch { return; }

            var type = obj["type"]?.ToString();
            switch (type)
            {
                case "key_exchange":
                    if (isDecrypted || session.IsApproved || session.IsHandshakePending)
                        return;

                    var remotePubKey = obj["pubKey"]?.ToString();
                    var deviceId = (obj["deviceId"]?.ToString() ?? "").Trim();
                    var deviceName = obj["deviceName"]?.ToString() ?? "Peer Device";
                    var platform = obj["platform"]?.ToString() ?? "unknown";
                    var identityPubKey = obj["identityPubKey"]?.ToString();
                    var keySig = obj["keySig"]?.ToString();

                    var pinned = string.IsNullOrWhiteSpace(deviceId) ? null : _db.GetTrustedDevice(deviceId);
                    var eval = PeerTrustEvaluator.EvaluateKeyExchange(
                        deviceId, platform, remotePubKey, identityPubKey, keySig, networkMode: null, pinned);

                    if (eval.Status == PeerTrustStatus.Rejected)
                    {
                        await CloseSessionQuietlyAsync(session, WebSocketCloseStatus.PolicyViolation, eval.RejectReason);
                        return;
                    }

                    if (eval.Status == PeerTrustStatus.Trusted)
                    {
                        if (ShouldDropForSplitBrain(session, deviceId))
                        {
                            await CloseSessionQuietlyAsync(session, WebSocketCloseStatus.NormalClosure, "Deterministic client tie-breaker");
                            return;
                        }
                        _db.AddTrustedDevice(deviceId, deviceName, eval.NormalizedPlatform, identityPubKey!);
                        await CompleteInboundKeyExchangeAsync(session, deviceId, deviceName, eval.NormalizedPlatform, remotePubKey!);
                        return;
                    }

                    var handler = ApprovalRequested;
                    if (handler == null)
                    {
                        await CloseSessionQuietlyAsync(session, WebSocketCloseStatus.PolicyViolation, "No UI to approve");
                        return;
                    }

                    session.IsHandshakePending = true;
                    _ = Task.Run(async () =>
                    {
                        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        var req = new PeerApprovalRequest(deviceId, deviceName, eval.NormalizedPlatform, eval.Fingerprint, tcs);
                        bool approved = false;
                        try
                        {
                            handler.Invoke(req);
                            using var delayCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                            using var reg = delayCts.Token.Register(() => tcs.TrySetResult(false));
                            approved = await tcs.Task;

                            if (!approved || session.WebSocket.State != WebSocketState.Open)
                            {
                                await CloseSessionQuietlyAsync(session, WebSocketCloseStatus.PolicyViolation, "Declined by user");
                                return;
                            }

                            if (ShouldDropForSplitBrain(session, deviceId))
                            {
                                await CloseSessionQuietlyAsync(session, WebSocketCloseStatus.NormalClosure, "Deterministic client tie-breaker");
                                return;
                            }

                            _db.AddTrustedDevice(deviceId, deviceName, eval.NormalizedPlatform, identityPubKey!);
                            await CompleteInboundKeyExchangeAsync(session, deviceId, deviceName, eval.NormalizedPlatform, remotePubKey!);
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"PeerServer: Approval workflow error: {ex.Message}");
                            await CloseSessionQuietlyAsync(session, WebSocketCloseStatus.PolicyViolation, "Handshake error");
                        }
                        finally
                        {
                            session.IsHandshakePending = false;
                            if (!approved || session.WebSocket.State != WebSocketState.Open)
                                ApprovalCancelled?.Invoke(req);
                        }
                    });
                    break;

                case "encrypted":
                    if (isDecrypted || !session.IsApproved || !session.Crypto.IsEstablished) return;
                    var enc = obj["payload"]?.ToString();
                    if (enc != null)
                    {
                        string decrypted;
                        try { decrypted = session.Crypto.Decrypt(enc); }
                        catch { return; }
                        await RouteServerMessageAsync(session, decrypted, isDecrypted: true);
                    }
                    break;

                case "clipboard":
                case null:
                    if (!session.IsApproved || !isDecrypted) return;
                    if (obj["content"] != null || obj["clipboardId"] != null)
                        _syncEngine.AcceptExternalClipboardPayload(obj);
                    break;

                case "notification":
                    if (!isDecrypted || !session.IsApproved || !session.Crypto.IsEstablished) return;
                    if (!string.Equals(session.Platform, "android", StringComparison.OrdinalIgnoreCase)) return;
                    NotificationReceived?.Invoke(obj);
                    break;

                case "notification_dismissed":
                    if (!isDecrypted || !session.IsApproved || !session.Crypto.IsEstablished) return;
                    if (!string.Equals(session.Platform, "android", StringComparison.OrdinalIgnoreCase)) return;
                    var dismissKey = obj["key"]?.ToString() ?? "";
                    if (!string.IsNullOrEmpty(dismissKey))
                        NotificationDismissedReceived?.Invoke(dismissKey);
                    break;

                case "ping":
                    var pong = JsonConvert.SerializeObject(new { type = "pong" });
                    await SendWebSocketTextAsync(session, pong);
                    break;
            }
        }

        private bool ShouldDropForSplitBrain(InboundPeerSession session, string deviceId)
        {
            if (_syncEngine.IsConnected && _syncEngine.ConnectedPeerDeviceId == deviceId)
            {
                if (string.CompareOrdinal(_storageSettings.DeviceId, deviceId) < 0)
                    return true;
                _ = _syncEngine.DisconnectAsync();
            }
            return false;
        }

        private async Task CompleteInboundKeyExchangeAsync(
            InboundPeerSession session,
            string deviceId,
            string deviceName,
            string normalizedPlatform,
            string remotePubKey)
        {
            session.DeviceId = deviceId;
            session.DeviceName = deviceName;
            session.Platform = normalizedPlatform;
            session.Crypto.GenerateKeyPair();
            session.Crypto.DeriveSharedSecret(remotePubKey);

            var ephPub = session.Crypto.GetPublicKeyBase64();
            var netMode = session.IsHotspot ? "HOTSPOT_DIRECT" : "SHARED_WIFI_LAN";
            var (idPub, idPriv) = _storageSettings.GetOrCreateIdentityKeyPair();
            var transcript = SessionCrypto.BuildKeyExchangeTranscript(_storageSettings.DeviceId, "windows", idPub, ephPub, netMode);
            var keySig = SessionCrypto.SignTranscript(idPriv, transcript);

            var reply = JsonConvert.SerializeObject(new
            {
                type = "key_exchange",
                pubKey = ephPub,
                identityPubKey = idPub,
                keySig,
                sessionToken = session.SessionToken,
                networkMode = netMode,
                deviceId = _storageSettings.DeviceId,
                deviceName = _storageSettings.DisplayName,
                platform = "windows"
            });

            var replyBytes = Encoding.UTF8.GetBytes(reply);
            await session.SendLock.WaitAsync();
            try
            {
                if (session.WebSocket.State != WebSocketState.Open) return;
                session.IsApproved = true;
                await session.WebSocket.SendAsync(new ArraySegment<byte>(replyBytes), WebSocketMessageType.Text, true, CancellationToken.None);
            }
            finally
            {
                session.SendLock.Release();
            }

            _storageSettings.LastConnectedIp = session.RemoteIp;
            ClientsChanged?.Invoke();
            StatusChanged?.Invoke($"Connected ✓ ({deviceName})");
            await _syncEngine.FlushPendingClipboardAsync();
        }

        private async Task HandleGetTransfersAsync(Stream stream, HttpRequestHeader header)
        {
            if (AuthenticateHeader(header) == null)
            {
                await WriteJsonResponseAsync(stream, 401, "Unauthorized", """{"error":"unauthorized"}""");
                return;
            }

            var list = _stagedTransfers.Values.Select(s => new
            {
                token = s.Info.Token,
                fileName = s.Info.FileName,
                mimeType = s.Info.MimeType,
                size = s.Info.Size
            }).ToList();

            await WriteJsonResponseAsync(stream, 200, "OK", JsonConvert.SerializeObject(list));
        }

        private async Task HandleGetTransferFileAsync(Stream stream, HttpRequestHeader header, string token, CancellationToken ct)
        {
            var session = AuthenticateHeader(header);
            if (session == null)
            {
                await WriteJsonResponseAsync(stream, 401, "Unauthorized", """{"error":"unauthorized"}""");
                return;
            }

            if (!_stagedTransfers.TryGetValue(token, out var staged) || !File.Exists(staged.Item.FilePath))
            {
                await WriteJsonResponseAsync(stream, 404, "Not Found", """{"error":"not found"}""");
                return;
            }

            long sessionMaxBytes = FileUploader.GetMaxTransferBytes(session.IsHotspot);
            if (staged.Info.Size > sessionMaxBytes)
            {
                await WriteJsonResponseAsync(stream, 413, "Payload Too Large", """{"error":"file exceeds network transfer limit"}""");
                return;
            }

            bool encrypt = !session.IsHotspot;
            var encMode = encrypt ? "CHUNKED_AES_GCM" : "NONE";
            var encodedName = Uri.EscapeDataString(staged.Info.FileName);

            var headersSb = new StringBuilder();
            headersSb.Append("HTTP/1.1 200 OK\r\n");
            headersSb.Append($"Content-Type: {staged.Info.MimeType}\r\n");
            headersSb.Append($"Content-Disposition: attachment; filename*=UTF-8''{encodedName}\r\n");
            headersSb.Append($"X-File-Size: {staged.Info.Size}\r\n");
            headersSb.Append($"X-Encryption-Mode: {encMode}\r\n");
            if (!encrypt)
                headersSb.Append($"Content-Length: {staged.Info.Size}\r\n");
            headersSb.Append("Connection: close\r\n\r\n");

            using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(ct, staged.WatchdogCt);
            var streamCt = streamCts.Token;

            var hdrBytes = Encoding.ASCII.GetBytes(headersSb.ToString());
            await stream.WriteAsync(hdrBytes, streamCt);

            try
            {
                using var fs = new FileStream(staged.Item.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
                if (encrypt)
                {
                    await session.Crypto.EncryptStreamChunkedAsync(
                        fs,
                        stream,
                        sent => staged.OnProgress?.Invoke(sent, staged.Info.Size),
                        streamCt);
                }
                else
                {
                    var buffer = new byte[64 * 1024];
                    long totalSent = 0;
                    int r;
                    while ((r = await fs.ReadAsync(buffer, streamCt)) > 0)
                    {
                        await stream.WriteAsync(buffer.AsMemory(0, r), streamCt);
                        totalSent += r;
                        staged.OnProgress?.Invoke(totalSent, staged.Info.Size);
                    }
                    await stream.FlushAsync(streamCt);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"PeerServer stream interrupted for {token}: {ex.Message}");
                staged.Completion.TrySetResult(false);
            }
        }

        private async Task HandleDeleteTransferAsync(Stream stream, HttpRequestHeader header, string token)
        {
            if (AuthenticateHeader(header) == null)
            {
                await WriteJsonResponseAsync(stream, 401, "Unauthorized", """{"error":"unauthorized"}""");
                return;
            }

            var status = header.QueryParams.TryGetValue("status", out var st) ? st : "completed";
            bool succeeded = status != "failed";
            if (_stagedTransfers.TryGetValue(token, out var staged))
            {
                staged.Completion.TrySetResult(succeeded);
            }

            await WriteJsonResponseAsync(stream, 200, "OK", JsonConvert.SerializeObject(new { status = succeeded ? "completed" : "failed" }));
        }

        private async Task HandlePostUploadAsync(PrefixedStream bodyStream, Stream responseStream, HttpRequestHeader header, CancellationToken ct)
        {
            var session = AuthenticateHeader(header);
            if (session == null)
            {
                await WriteJsonResponseAsync(responseStream, 401, "Unauthorized", """{"error":"unauthorized"}""");
                return;
            }

            long sessionMaxBytes = FileUploader.GetMaxTransferBytes(session.IsHotspot);
            if (!long.TryParse(header.GetHeader("x-file-size"), out long fileSize) || fileSize < 0 || fileSize > sessionMaxBytes)
            {
                await WriteJsonResponseAsync(responseStream, 400, "Bad Request", """{"error":"invalid file size"}""");
                return;
            }

            var encMode = (header.GetHeader("x-encryption-mode") ?? "NONE").Trim().ToUpperInvariant();
            if (!session.IsHotspot && encMode != "CHUNKED_AES_GCM")
            {
                await WriteJsonResponseAsync(responseStream, 400, "Bad Request", """{"error":"encryption required on Wi-Fi LAN"}""");
                return;
            }
            if (encMode != "NONE" && encMode != "CHUNKED_AES_GCM")
            {
                await WriteJsonResponseAsync(responseStream, 400, "Bad Request", """{"error":"unsupported encryption mode"}""");
                return;
            }

            var rawName = header.GetHeader("x-file-name") ?? $"file_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
            var decodedName = Uri.UnescapeDataString(rawName);
            var invalidChars = Path.GetInvalidFileNameChars();
            var safeName = new string(Path.GetFileName(decodedName).Select(c => invalidChars.Contains(c) ? '_' : c).ToArray());
            if (string.IsNullOrWhiteSpace(safeName)) safeName = $"transfer_{Guid.NewGuid():N}";

            var mimeType = header.GetHeader("content-type") ?? "application/octet-stream";
            var transferId = header.GetHeader("x-transfer-id");
            if (string.IsNullOrWhiteSpace(transferId)) transferId = Guid.NewGuid().ToString();

            var downloadFolder = _storageSettings.DownloadFolder;
            Directory.CreateDirectory(downloadFolder);
            var finalPath = Path.Combine(downloadFolder, safeName);
            var baseName = Path.GetFileNameWithoutExtension(safeName);
            var ext = Path.GetExtension(safeName);
            int counter = 1;
            while (File.Exists(finalPath))
                finalPath = Path.Combine(downloadFolder, $"{baseName} ({counter++}){ext}");

            var partPath = finalPath + ".part";
            var te = header.GetHeader("transfer-encoding") ?? "";
            long contentLength = long.TryParse(header.GetHeader("content-length"), out var cl) ? cl : -1;

            Stream inputStream = te.Contains("chunked", StringComparison.OrdinalIgnoreCase)
                ? new ChunkedHttpRequestStream(bodyStream)
                : contentLength >= 0
                    ? new BoundedReadStream(bodyStream, contentLength)
                    : bodyStream;

            using var receiveTimeout = new TransferTimeoutScope(fileSize, ct);
            var transferCt = receiveTimeout.Token;

            try
            {
                long totalWritten = 0;
                int lastPct = -1;

                await using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
                {
                    if (encMode == "CHUNKED_AES_GCM")
                    {
                        var maxAllowed = fileSize > 0 ? Math.Min(fileSize, sessionMaxBytes) : sessionMaxBytes;
                        totalWritten = await session.Crypto.DecryptStreamChunkedAsync(
                            inputStream,
                            fs,
                            bytes =>
                            {
                                receiveTimeout.Touch();
                                var pct = fileSize > 0 ? (int)((bytes * 100L) / fileSize) : 0;
                                if (pct != lastPct)
                                {
                                    lastPct = pct;
                                    StatusChanged?.Invoke($"Receiving {safeName}: {pct}%");
                                }
                            },
                            transferCt,
                            maxPlainBytes: maxAllowed);
                    }
                    else
                    {
                        var buffer = new byte[64 * 1024];
                        int r;
                        while ((r = await inputStream.ReadAsync(buffer, transferCt)) > 0)
                        {
                            receiveTimeout.Touch();
                            await fs.WriteAsync(buffer.AsMemory(0, r), transferCt);
                            totalWritten += r;
                            if (totalWritten > sessionMaxBytes)
                                throw new IOException($"Upload exceeds {(session.IsHotspot ? "15 GB" : "5 GB")} limit");
                            var pct = fileSize > 0 ? (int)((totalWritten * 100L) / fileSize) : 0;
                            if (pct != lastPct)
                            {
                                lastPct = pct;
                                StatusChanged?.Invoke($"Receiving {safeName}: {pct}%");
                            }
                        }
                    }
                }

                if (fileSize > 0 && totalWritten != fileSize)
                    throw new IOException($"Incomplete upload: expected {fileSize}, got {totalWritten}");

                // Drain trailing HTTP chunked 0-terminator (\r\n0\r\n\r\n) before sending response so Winsock won't emit TCP RST on close
                if (te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
                {
                    var tailBuf = new byte[64];
                    while (await inputStream.ReadAsync(tailBuf, transferCt) > 0) { }
                }

                await FileDownloader.MoveFileWithRetryAsync(partPath, finalPath, transferCt);

                var entry = new TransferEntry
                {
                    TransferId = transferId,
                    FileName = Path.GetFileName(finalPath),
                    FileSize = totalWritten,
                    MimeType = mimeType,
                    Direction = "received",
                    Status = "completed",
                    LocalPath = finalPath,
                    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                };
                _db.InsertTransfer(entry);
                FileReceived?.Invoke(entry);
                StatusChanged?.Invoke($"Downloaded: {entry.FileName} ✓");

                await WriteJsonResponseAsync(responseStream, 200, "OK", JsonConvert.SerializeObject(new { status = "completed", transferId }));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && (receiveTimeout.TimedOutStall || receiveTimeout.TimedOutOverall))
            {
                if (File.Exists(partPath)) { try { File.Delete(partPath); } catch { } }
                string reason = receiveTimeout.TimedOutStall ? "stalled (no progress for 45s)" : "timed out";
                RecordFailedReceive(transferId, safeName, fileSize, mimeType);
                StatusChanged?.Invoke($"Receive {reason}: {safeName}");
                await WriteJsonResponseAsync(responseStream, 408, "Request Timeout", JsonConvert.SerializeObject(new { error = $"upload {reason}" }));
            }
            catch (Exception ex)
            {
                if (File.Exists(partPath)) { try { File.Delete(partPath); } catch { } }
                RecordFailedReceive(transferId, safeName, fileSize, mimeType);
                StatusChanged?.Invoke($"Receive failed: {safeName}");
                Debug.WriteLine($"PeerServer POST /upload error: {ex.Message}");
                int statusCode = ex is CryptographicException or InvalidDataException ? 400 : 500;
                string statusText = statusCode == 400 ? "Bad Request" : "Internal Server Error";
                await WriteJsonResponseAsync(responseStream, statusCode, statusText, JsonConvert.SerializeObject(new { error = ex.Message }));
            }
        }

        private void RecordFailedReceive(string transferId, string fileName, long fileSize, string mimeType)
        {
            var entry = new TransferEntry
            {
                TransferId = transferId,
                FileName = fileName,
                FileSize = fileSize,
                MimeType = mimeType,
                Direction = "received",
                Status = "failed",
                LocalPath = null,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            };
            try
            {
                _db.InsertTransfer(entry);
                FileReceived?.Invoke(entry);
            }
            catch (Exception dbEx)
            {
                Debug.WriteLine($"PeerServer failed to record failed transfer: {dbEx.Message}");
            }
        }

        private InboundPeerSession? AuthenticateHeader(HttpRequestHeader header)
        {
            var auth = header.GetHeader("authorization");
            if (string.IsNullOrWhiteSpace(auth) || !auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                return null;
            var token = auth["Bearer ".Length..].Trim();
            return _sessions.Values.FirstOrDefault(s => s.IsApproved && s.SessionToken == token);
        }

        private static async Task SendWebSocketTextAsync(InboundPeerSession session, string text)
        {
            if (session.WebSocket.State != WebSocketState.Open) return;
            var bytes = Encoding.UTF8.GetBytes(text);
            await session.SendLock.WaitAsync();
            try
            {
                if (session.WebSocket.State == WebSocketState.Open)
                    await session.WebSocket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None);
            }
            finally
            {
                session.SendLock.Release();
            }
        }

        private static async Task CloseSessionQuietlyAsync(InboundPeerSession session, WebSocketCloseStatus status, string desc)
        {
            session.IsApproved = false;
            session.Crypto.Reset();
            try
            {
                if (session.WebSocket.State == WebSocketState.Open || session.WebSocket.State == WebSocketState.CloseReceived)
                {
                    using var cts = new CancellationTokenSource(1000);
                    await session.WebSocket.CloseOutputAsync(status, desc, cts.Token);
                }
            }
            catch { }
        }

        internal readonly record struct LocalSubnetBinding(
            IPAddress LocalAddress,
            IPAddress SubnetMask,
            NetworkInterfaceType InterfaceType,
            IReadOnlyList<IPAddress> GatewayAddresses,
            IReadOnlyList<IPAddress> DhcpServerAddresses);

        internal static bool IsHotspotIp(string ip)
        {
            if (string.IsNullOrWhiteSpace(ip) || !IPAddress.TryParse(ip.Trim(), out var parsed))
                return false;

            if (parsed.IsIPv4MappedToIPv6) parsed = parsed.MapToIPv4();
            if (IPAddress.IsLoopback(parsed) || parsed.AddressFamily != AddressFamily.InterNetwork)
                return false;

            try
            {
                var bindings = CollectLocalSubnetBindings();
                bool tetheringOn = IsWindowsMobileHotspotEnabled();
                return EvaluateHotspotMatch(parsed, bindings, tetheringOn);
            }
            catch
            {
                return false;
            }
        }

        internal static bool EvaluateHotspotMatch(
            IPAddress peerAddr,
            IReadOnlyList<LocalSubnetBinding> bindings,
            bool isMobileHotspotOn = false)
        {
            if (peerAddr.IsIPv4MappedToIPv6) peerAddr = peerAddr.MapToIPv4();
            if (IPAddress.IsLoopback(peerAddr) || peerAddr.AddressFamily != AddressFamily.InterNetwork)
                return false;

            foreach (var b in bindings)
            {
                if (!IsPrivateRfc1918Ipv4(b.LocalAddress)) continue;
                if (!IsInSameSubnet(peerAddr, b.LocalAddress, b.SubnetMask)) continue;

                // 1. Peer IP is the OS-assigned default gateway or DHCP server for this link (phone hotspot / USB tether host)
                if (b.GatewayAddresses.Any(g => g.Equals(peerAddr)) ||
                    b.DhcpServerAddresses.Any(d => d.Equals(peerAddr)))
                {
                    return true;
                }

                // 2. Local Wireless SoftAP / Mobile Hotspot host interface (no external router gateway/DHCP server)
                if (b.GatewayAddresses.Count == 0 && b.DhcpServerAddresses.Count == 0 &&
                    b.InterfaceType == NetworkInterfaceType.Wireless80211)
                {
                    return true;
                }

                // 3. OS WinRT reports Mobile Hotspot active and peer shares an unmanaged private non-tunnel interface
                if (isMobileHotspotOn && b.GatewayAddresses.Count == 0 && b.DhcpServerAddresses.Count == 0 &&
                    b.InterfaceType != NetworkInterfaceType.Ethernet)
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool IsInSameSubnet(IPAddress a, IPAddress b, IPAddress mask)
        {
            var aBytes = a.GetAddressBytes();
            var bBytes = b.GetAddressBytes();
            var mBytes = mask.GetAddressBytes();
            if (aBytes.Length != 4 || bBytes.Length != 4 || mBytes.Length != 4) return false;
            for (int i = 0; i < 4; i++)
            {
                if ((aBytes[i] & mBytes[i]) != (bBytes[i] & mBytes[i])) return false;
            }
            return true;
        }

        internal static bool IsPrivateRfc1918Ipv4(IPAddress addr)
        {
            if (addr.AddressFamily != AddressFamily.InterNetwork) return false;
            var b = addr.GetAddressBytes();
            return b[0] == 10 ||
                   (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                   (b[0] == 192 && b[1] == 168);
        }

        private static List<LocalSubnetBinding> CollectLocalSubnetBindings()
        {
            var list = new List<LocalSubnetBinding>();
            foreach (var iface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (iface.OperationalStatus != OperationalStatus.Up ||
                    iface.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    iface.NetworkInterfaceType == NetworkInterfaceType.Tunnel ||
                    iface.NetworkInterfaceType == NetworkInterfaceType.Ppp)
                    continue;

                var props = iface.GetIPProperties();
                var gateways = props.GatewayAddresses
                    .Select(g => g.Address)
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(a))
                    .ToList();
                var dhcps = props.DhcpServerAddresses
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.Any.Equals(a))
                    .ToList();

                foreach (var ua in props.UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                    list.Add(new LocalSubnetBinding(ua.Address, ua.IPv4Mask, iface.NetworkInterfaceType, gateways, dhcps));
                }
            }
            return list;
        }

        private static bool IsWindowsMobileHotspotEnabled()
        {
            try
            {
                var profile = Windows.Networking.Connectivity.NetworkInformation.GetInternetConnectionProfile();
                if (profile == null) return false;
                var manager = Windows.Networking.NetworkOperators.NetworkOperatorTetheringManager.CreateFromConnectionProfile(profile);
                return manager?.TetheringOperationalState == Windows.Networking.NetworkOperators.TetheringOperationalState.On;
            }
            catch
            {
                return false;
            }
        }

        // ─── Minimal HTTP/1.1 Framing Helpers ───────────────────────────────

        private class HttpRequestHeader
        {
            public string Method { get; init; } = "";
            public string RawTarget { get; init; } = "/";
            public string PathOnly { get; init; } = "/";
            public Dictionary<string, string> QueryParams { get; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
            public byte[] LeftoverBytes { get; init; } = Array.Empty<byte>();
            public bool IsWebSocketUpgrade =>
                string.Equals(GetHeader("upgrade"), "websocket", StringComparison.OrdinalIgnoreCase);

            public string? GetHeader(string name) => Headers.TryGetValue(name, out var v) ? v : null;
        }

        private static async Task<HttpRequestHeader?> ReadHttpRequestAsync(Stream stream, CancellationToken ct)
        {
            var buf = new byte[16 * 1024];
            int filled = 0;
            int headerEnd = -1;

            while (filled < buf.Length)
            {
                int r = await stream.ReadAsync(buf.AsMemory(filled, buf.Length - filled), ct);
                if (r <= 0) break;
                filled += r;
                headerEnd = IndexOfHeaderEnd(buf, filled);
                if (headerEnd >= 0) break;
            }

            if (headerEnd < 0) return null;

            var headerText = Encoding.ASCII.GetString(buf, 0, headerEnd);
            var lines = headerText.Split("\r\n", StringSplitOptions.None);
            if (lines.Length == 0) return null;

            var firstParts = lines[0].Split(' ');
            if (firstParts.Length < 2) return null;

            var rawTarget = firstParts[1];
            var qIdx = rawTarget.IndexOf('?');
            var pathOnly = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;
            var hdr = new HttpRequestHeader
            {
                Method = firstParts[0].ToUpperInvariant(),
                RawTarget = rawTarget,
                PathOnly = pathOnly,
                LeftoverBytes = buf.AsSpan(headerEnd + 4, filled - (headerEnd + 4)).ToArray()
            };

            if (qIdx >= 0 && qIdx + 1 < rawTarget.Length)
            {
                foreach (var pair in rawTarget[(qIdx + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eq = pair.IndexOf('=');
                    if (eq > 0)
                        hdr.QueryParams[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
                }
            }

            for (int i = 1; i < lines.Length; i++)
            {
                var colon = lines[i].IndexOf(':');
                if (colon > 0)
                    hdr.Headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
            }

            return hdr;
        }

        private static int IndexOfHeaderEnd(byte[] buf, int len)
        {
            for (int i = 0; i <= len - 4; i++)
            {
                if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
                    return i;
            }
            return -1;
        }

        private static async Task WriteJsonResponseAsync(Stream stream, int code, string reason, string json)
        {
            var body = Encoding.UTF8.GetBytes(json);
            var header = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {code} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header);
            await stream.WriteAsync(body);
            await stream.FlushAsync();
        }

        private sealed class PrefixedStream : Stream
        {
            private readonly byte[] _prefix;
            private int _offset;
            private readonly Stream _inner;

            public PrefixedStream(byte[] prefix, Stream inner)
            {
                _prefix = prefix;
                _inner = inner;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => _inner.CanWrite;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_offset < _prefix.Length)
                {
                    int n = Math.Min(count, _prefix.Length - _offset);
                    Buffer.BlockCopy(_prefix, _offset, buffer, offset, n);
                    _offset += n;
                    return n;
                }
                return _inner.Read(buffer, offset, count);
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                if (_offset < _prefix.Length)
                {
                    int n = Math.Min(buffer.Length, _prefix.Length - _offset);
                    _prefix.AsSpan(_offset, n).CopyTo(buffer.Span);
                    _offset += n;
                    return ValueTask.FromResult(n);
                }
                return _inner.ReadAsync(buffer, ct);
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
                ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

            public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => _inner.WriteAsync(buffer, ct);
            public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => _inner.WriteAsync(buffer, offset, count, ct);
            public override void Flush() => _inner.Flush();
            public override Task FlushAsync(CancellationToken ct) => _inner.FlushAsync(ct);
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }

        private sealed class BoundedReadStream : Stream
        {
            private readonly Stream _inner;
            private long _remaining;
            public BoundedReadStream(Stream inner, long length) { _inner = inner; _remaining = length; }
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                if (_remaining <= 0) return 0;
                int toRead = (int)Math.Min(buffer.Length, _remaining);
                int r = await _inner.ReadAsync(buffer[..toRead], ct);
                _remaining -= r;
                return r;
            }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        private sealed class ChunkedHttpRequestStream : Stream
        {
            private readonly Stream _inner;
            private long _chunkRemaining = -1;
            private bool _eof;
            public ChunkedHttpRequestStream(Stream inner) { _inner = inner; }
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                if (_eof) return 0;
                if (_chunkRemaining <= 0)
                {
                    if (_chunkRemaining == 0) await ConsumeCrlfAsync(ct);
                    var line = await ReadLineAsync(ct);
                    if (line == null) { _eof = true; return 0; }
                    var semi = line.IndexOf(';');
                    var hex = (semi >= 0 ? line[..semi] : line).Trim();
                    _chunkRemaining = Convert.ToInt64(hex, 16);
                    if (_chunkRemaining == 0)
                    {
                        await ConsumeCrlfAsync(ct);
                        _eof = true;
                        return 0;
                    }
                }
                int toRead = (int)Math.Min(buffer.Length, _chunkRemaining);
                int r = await _inner.ReadAsync(buffer[..toRead], ct);
                if (r == 0) { _eof = true; return 0; }
                _chunkRemaining -= r;
                return r;
            }

            private async Task ConsumeCrlfAsync(CancellationToken ct)
            {
                var b = new byte[2];
                int got = 0;
                while (got < 2)
                {
                    int r = await _inner.ReadAsync(b.AsMemory(got, 2 - got), ct);
                    if (r <= 0) break;
                    got += r;
                }
            }

            private async Task<string?> ReadLineAsync(CancellationToken ct)
            {
                var sb = new StringBuilder();
                var single = new byte[1];
                while (true)
                {
                    int r = await _inner.ReadAsync(single, ct);
                    if (r <= 0) return sb.Length > 0 ? sb.ToString() : null;
                    if (single[0] == '\n') return sb.ToString().TrimEnd('\r');
                    sb.Append((char)single[0]);
                }
            }

            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
