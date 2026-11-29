using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using E2EHarness.Crypto;
using E2EHarness.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace E2EHarness.Mocks;

public sealed class MockClientSession : IDisposable
{
    public string DeviceId { get; init; } = "";
    public string DeviceName { get; init; } = "";
    public string IdentityPubKey { get; init; } = "";
    public string SessionToken { get; init; } = "";
    public string NetworkMode { get; init; } = "SHARED_WIFI_LAN";
    public string SasCode { get; init; } = "";
    public SyncWireCrypto.SyncWireSessionCrypto Crypto { get; } = new();
    public WebSocket? Socket { get; set; }
    public volatile bool Revoked;

    public void Dispose()
    {
        Crypto.Dispose();
    }
}

public sealed class OutgoingTransferRecord
{
    public string Token { get; init; } = "";
    public string FileName { get; init; } = "";
    public string MimeType { get; init; } = "application/octet-stream";
    public byte[] Content { get; init; } = Array.Empty<byte>();
}

public sealed class UploadedFileRecord
{
    public string TransferId { get; init; } = "";
    public string FileName { get; init; } = "";
    public long DeclaredSize { get; init; }
    public long ActualPlainSize { get; init; }
    public string EncryptionMode { get; init; } = "";
    public string Sha256Hex { get; init; } = "";
    public byte[] Content { get; init; } = Array.Empty<byte>();
    public int AttemptCount { get; init; } = 1;
}

public sealed class LoopbackMockPeer : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private WebApplication? _app;
    private UdpClient? _udpClient;
    private CancellationTokenSource? _udpCts;
    private Task? _udpLoopTask;

    public string DeviceId { get; set; } = Guid.NewGuid().ToString("D");
    public string DeviceName { get; set; } = "MockAndroidPeer";
    public string WindowsPeerDeviceId { get; set; } = Guid.NewGuid().ToString("D");
    public string WindowsPeerDeviceName { get; set; } = "MockWindowsPeer";
    public string SimulatedNetworkMode { get; set; } = "SHARED_WIFI_LAN";
    public bool AutoApproveUnknownDevices { get; set; } = true;
    public bool SimulateMitmTamperServerPubKey { get; set; }
    public bool OmitSessionInitFrame { get; set; }
    public long MaxTransferBytes { get; set; } = 5L * 1024 * 1024 * 1024;

    public SyncWireCrypto.IdentityKeyPair IdentityKeys { get; } = new();

    public int HttpPort { get; private set; }
    public int UdpPort { get; private set; }
    public string BaseHttpUrl => $"http://127.0.0.1:{HttpPort}";
    public string WsUrl => $"ws://127.0.0.1:{HttpPort}/sync";

    public ConcurrentDictionary<string, string> TrustedDevices { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, MockClientSession> SessionsByToken { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, MockClientSession> SessionsByDeviceId { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, OutgoingTransferRecord> OutgoingTransfers { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, string> DeletedTransfers { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, UploadedFileRecord> UploadedFiles { get; } = new(StringComparer.Ordinal);
    public ConcurrentQueue<ClipboardPayload> ReceivedClipboards { get; } = new();
    public ConcurrentQueue<ConnectToAndroidMsg> ReceivedConnectSignals { get; } = new();

    private int _rejectedUnencryptedFramesCount;
    private int _rejectedConnectSignalsCount;
    private int _rejectedKeyExchangeCount;
    private volatile string _lastServerSas = "";
    private volatile string _lastWsRejectReason = "";

    public int RejectedUnencryptedFramesCount => Volatile.Read(ref _rejectedUnencryptedFramesCount);
    public int RejectedConnectSignalsCount => Volatile.Read(ref _rejectedConnectSignalsCount);
    public int RejectedKeyExchangeCount => Volatile.Read(ref _rejectedKeyExchangeCount);
    public string LastServerSas => _lastServerSas;
    public string LastWsRejectReason => _lastWsRejectReason;

    public void PinTrustedDevice(string deviceId, string identityPubKey)
    {
        TrustedDevices[deviceId] = identityPubKey;
    }

    public void AddOutgoingTransfer(string token, string fileName, byte[] content, string mimeType = "application/octet-stream")
    {
        OutgoingTransfers[token] = new OutgoingTransferRecord
        {
            Token = token,
            FileName = fileName,
            MimeType = mimeType,
            Content = content
        };
    }

    public async Task RevokeDeviceAsync(string deviceId)
    {
        TrustedDevices.TryRemove(deviceId, out _);
        if (SessionsByDeviceId.TryRemove(deviceId, out var session))
        {
            session.Revoked = true;
            SessionsByToken.TryRemove(session.SessionToken, out _);
            if (session.Socket != null && session.Socket.State == WebSocketState.Open)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                    await session.Socket.CloseOutputAsync((WebSocketCloseStatus)4403, "Device revoked", cts.Token);
                }
                catch
                {
                    // Best-effort close on revocation
                }
            }
            session.Dispose();
        }
    }

    public async Task StartAsync(CancellationToken ct = default)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxRequestBodySize = null;
            options.Listen(IPAddress.Loopback, 0);
        });

        var app = builder.Build();
        app.UseWebSockets();

        app.MapGet("/hello", () => Results.Json(new HelloResponse
        {
            Status = "ok",
            Device = DeviceName,
            DeviceId = DeviceId,
            Protocol = SyncWireCrypto.ProtocolVersion,
            NetworkMode = SimulatedNetworkMode,
            Features = new List<string> { "clipboard", "file_transfer", "ecdsa_v3" }
        }));

        app.MapGet("/transfers", (HttpContext ctx) =>
        {
            if (!TryAuthorize(ctx, out _))
                return Results.Unauthorized();

            var list = OutgoingTransfers.Values
                .Select(t => new TransferInfoDto
                {
                    Token = t.Token,
                    FileName = t.FileName,
                    Size = t.Content.Length,
                    MimeType = t.MimeType
                })
                .ToList();
            return Results.Json(list);
        });

        app.MapGet("/transfer/{token}", async (HttpContext ctx, string token) =>
        {
            if (!TryAuthorize(ctx, out var session) || session == null)
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            if (!OutgoingTransfers.TryGetValue(token, out var record))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            bool isHotspot = string.Equals(SimulatedNetworkMode, "HOTSPOT_DIRECT", StringComparison.Ordinal);
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{record.FileName}\"";
            ctx.Response.Headers["X-File-Size"] = record.Content.Length.ToString();
            ctx.Response.Headers["X-Encryption-Mode"] = isHotspot ? "NONE" : "CHUNKED_AES_GCM";
            ctx.Response.ContentType = record.MimeType;

            if (isHotspot)
            {
                await ctx.Response.Body.WriteAsync(record.Content, ctx.RequestAborted);
            }
            else
            {
                await using var ms = new MemoryStream(record.Content, writable: false);
                await session.Crypto.EncryptStreamChunkedAsync(ms, ctx.Response.Body, null, ctx.RequestAborted);
            }
        });

        app.MapDelete("/transfer/{token}", (HttpContext ctx, string token) =>
        {
            if (!TryAuthorize(ctx, out _))
                return Results.Unauthorized();

            var status = ctx.Request.Query["status"].FirstOrDefault() ?? "completed";
            OutgoingTransfers.TryRemove(token, out _);
            DeletedTransfers[token] = status;
            return Results.Json(new { status = "ok", token, outcome = status });
        });

        app.MapPost("/upload", async (HttpContext ctx) =>
        {
            if (!TryAuthorize(ctx, out var session) || session == null)
                return Results.Unauthorized();

            var sizeHeader = ctx.Request.Headers["X-File-Size"].FirstOrDefault();
            if (!long.TryParse(sizeHeader, out long declaredSize) || declaredSize <= 0)
                return Results.BadRequest(new { error = "Missing or non-positive X-File-Size" });

            if (declaredSize > MaxTransferBytes)
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

            var encMode = ctx.Request.Headers["X-Encryption-Mode"].FirstOrDefault() ?? "CHUNKED_AES_GCM";
            bool isHotspot = string.Equals(SimulatedNetworkMode, "HOTSPOT_DIRECT", StringComparison.Ordinal);

            if (string.Equals(encMode, "NONE", StringComparison.OrdinalIgnoreCase) && !isHotspot)
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            if (!string.Equals(encMode, "NONE", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(encMode, "CHUNKED_AES_GCM", StringComparison.OrdinalIgnoreCase))
            {
                return Results.BadRequest(new { error = $"Unsupported X-Encryption-Mode: {encMode}" });
            }

            var rawFileName = ctx.Request.Headers["X-File-Name"].FirstOrDefault() ?? "upload.bin";
            var fileName = WebUtility.UrlDecode(rawFileName);
            var transferId = ctx.Request.Headers["X-Transfer-Id"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(transferId))
                transferId = Guid.NewGuid().ToString("N");

            using var plainMs = new MemoryStream();
            if (string.Equals(encMode, "NONE", StringComparison.OrdinalIgnoreCase))
            {
                var buf = new byte[64 * 1024];
                long totalRead = 0;
                while (true)
                {
                    int r = await ctx.Request.Body.ReadAsync(buf, ctx.RequestAborted);
                    if (r == 0) break;
                    totalRead += r;
                    if (totalRead > MaxTransferBytes)
                        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                    if (totalRead > declaredSize)
                        return Results.BadRequest(new { error = "Upload body exceeds declared X-File-Size" });
                    await plainMs.WriteAsync(buf.AsMemory(0, r), ctx.RequestAborted);
                }

                if (totalRead != declaredSize)
                    return Results.BadRequest(new { error = $"Upload body length {totalRead} != declared {declaredSize}" });
            }
            else
            {
                try
                {
                    long decryptedLen = await session.Crypto.DecryptStreamChunkedAsync(
                        ctx.Request.Body, plainMs, null, ctx.RequestAborted);
                    if (decryptedLen != declaredSize || decryptedLen > MaxTransferBytes)
                        return Results.BadRequest(new { error = $"Decrypted length {decryptedLen} != declared {declaredSize}" });
                }
                catch (Exception ex) when (ex is CryptographicException or EndOfStreamException or ArgumentException)
                {
                    return Results.BadRequest(new { error = $"Encrypted stream error: {ex.Message}" });
                }
            }

            var plainBytes = plainMs.ToArray();
            var shaHex = Convert.ToHexString(SHA256.HashData(plainBytes)).ToLowerInvariant();
            UploadedFiles.AddOrUpdate(
                transferId,
                _ => new UploadedFileRecord
                {
                    TransferId = transferId,
                    FileName = fileName,
                    DeclaredSize = declaredSize,
                    ActualPlainSize = plainBytes.Length,
                    EncryptionMode = encMode,
                    Sha256Hex = shaHex,
                    Content = plainBytes,
                    AttemptCount = 1
                },
                (_, existing) => new UploadedFileRecord
                {
                    TransferId = transferId,
                    FileName = fileName,
                    DeclaredSize = declaredSize,
                    ActualPlainSize = plainBytes.Length,
                    EncryptionMode = encMode,
                    Sha256Hex = shaHex,
                    Content = plainBytes,
                    AttemptCount = existing.AttemptCount + 1
                });

            return Results.Json(new
            {
                status = "ok",
                transferId,
                fileName,
                bytes = plainBytes.Length,
                sha256 = shaHex
            });
        });

        app.Map("/sync", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            await HandleWebSocketAsync(ws, ctx.RequestAborted);
        });

        _app = app;
        await app.StartAsync(ct);

        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        var firstUri = new Uri(addresses!.Addresses.First());
        HttpPort = firstUri.Port;

        _udpClient = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        UdpPort = ((IPEndPoint)_udpClient.Client.LocalEndPoint!).Port;
        _udpCts = new CancellationTokenSource();
        _udpLoopTask = Task.Run(() => RunUdpLoopAsync(_udpCts.Token));
    }

    public async Task SendEncryptedClipboardAsync(string targetDeviceId, string content, string? clipboardId = null, CancellationToken ct = default)
    {
        if (!SessionsByDeviceId.TryGetValue(targetDeviceId, out var session) || session.Revoked || session.Socket == null)
            throw new InvalidOperationException($"No active session for device '{targetDeviceId}'");

        var clip = new ClipboardPayload
        {
            ClipboardId = clipboardId ?? Guid.NewGuid().ToString("D"),
            Source = "android",
            Content = content
        };
        var envelope = new EncryptedEnvelope
        {
            Payload = session.Crypto.EncryptString(JsonSerializer.Serialize(clip))
        };
        await SendTextFrameAsync(session.Socket, JsonSerializer.Serialize(envelope), ct);
    }

    public async Task SendFilesAvailableAsync(string targetDeviceId, List<TransferInfoDto> files, CancellationToken ct = default)
    {
        if (!SessionsByDeviceId.TryGetValue(targetDeviceId, out var session) || session.Revoked || session.Socket == null)
            throw new InvalidOperationException($"No active session for device '{targetDeviceId}'");

        var payload = new FilesAvailablePayload { Files = files };
        var envelope = new EncryptedEnvelope
        {
            Payload = session.Crypto.EncryptString(JsonSerializer.Serialize(payload))
        };
        await SendTextFrameAsync(session.Socket, JsonSerializer.Serialize(envelope), ct);
    }

    private bool TryAuthorize(HttpContext ctx, out MockClientSession? session)
    {
        session = null;
        var auth = ctx.Request.Headers.Authorization.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(auth) || !auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return false;

        var token = auth.Substring("Bearer ".Length).Trim();
        if (!SessionsByToken.TryGetValue(token, out var found) || found.Revoked)
            return false;

        session = found;
        return true;
    }

    private async Task HandleWebSocketAsync(WebSocket ws, CancellationToken ct)
    {
        MockClientSession? session = null;
        try
        {
            var firstFrame = await ReceiveTextFrameAsync(ws, ct);
            if (firstFrame == null)
                return;

            var c2s = JsonSerializer.Deserialize<KeyExchangeC2S>(firstFrame, JsonOpts);
            if (c2s == null ||
                !string.Equals(c2s.Type, "key_exchange", StringComparison.Ordinal) ||
                !string.Equals(c2s.ProtocolVersion, SyncWireCrypto.ProtocolVersion, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(c2s.DeviceId) ||
                string.Equals(c2s.DeviceId.Trim(), "unknown", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(c2s.PubKey) ||
                string.IsNullOrWhiteSpace(c2s.IdentityPubKey) ||
                string.IsNullOrWhiteSpace(c2s.ClientNonce) ||
                string.IsNullOrWhiteSpace(c2s.Signature))
            {
                await RejectWsAsync(ws, "Invalid key_exchange payload", ct);
                return;
            }

            var c2sTranscript = SyncWireCrypto.BuildC2STranscript(
                c2s.DeviceId, c2s.PubKey, c2s.IdentityPubKey, c2s.ClientNonce);

            if (!SyncWireCrypto.VerifySignature(c2s.IdentityPubKey, c2sTranscript, c2s.Signature))
            {
                await RejectWsAsync(ws, "Invalid ECDSA C2S signature", ct);
                return;
            }

            if (TrustedDevices.TryGetValue(c2s.DeviceId, out var pinnedIdentityKey))
            {
                if (string.IsNullOrWhiteSpace(pinnedIdentityKey) ||
                    !string.Equals(pinnedIdentityKey, c2s.IdentityPubKey, StringComparison.Ordinal))
                {
                    await RejectWsAsync(ws, "Pinned identityPubKey mismatch or legacy empty key", ct);
                    return;
                }
            }
            else if (!AutoApproveUnknownDevices)
            {
                await RejectWsAsync(ws, "Pairing declined by user", ct);
                return;
            }
            else
            {
                TrustedDevices[c2s.DeviceId] = c2s.IdentityPubKey;
            }

            session = new MockClientSession
            {
                DeviceId = c2s.DeviceId,
                DeviceName = string.IsNullOrWhiteSpace(c2s.DeviceName) ? "WindowsPeer" : c2s.DeviceName,
                IdentityPubKey = c2s.IdentityPubKey,
                SessionToken = Guid.NewGuid().ToString("N"),
                NetworkMode = SimulatedNetworkMode,
                Socket = ws
            };

            session.Crypto.GenerateKeyPair();
            var serverEphemeralPub = session.Crypto.GetPublicKeyBase64();
            session.Crypto.DeriveSharedSecret(c2s.PubKey);

            var sas = SyncWireCrypto.ComputeSasCode(
                c2s.PubKey, serverEphemeralPub, c2s.IdentityPubKey, IdentityKeys.PublicKeySpkiBase64);
            _lastServerSas = sas;

            var serverNonce = SyncWireCrypto.GenerateNonceBase64();
            var s2cTranscript = SyncWireCrypto.BuildS2CTranscript(
                DeviceId,
                serverEphemeralPub,
                c2s.PubKey,
                IdentityKeys.PublicKeySpkiBase64,
                c2s.ClientNonce,
                serverNonce,
                SimulatedNetworkMode);
            var sig = IdentityKeys.SignData(s2cTranscript);

            var s2c = new KeyExchangeS2C
            {
                DeviceId = DeviceId,
                DeviceName = DeviceName,
                PubKey = SimulateMitmTamperServerPubKey
                    ? Convert.ToBase64String(RandomNumberGenerator.GetBytes(91))
                    : serverEphemeralPub,
                IdentityPubKey = IdentityKeys.PublicKeySpkiBase64,
                ServerNonce = serverNonce,
                NetworkMode = SimulatedNetworkMode,
                Signature = sig,
                SessionToken = null
            };

            await SendTextFrameAsync(ws, JsonSerializer.Serialize(s2c), ct);

            SessionsByToken[session.SessionToken] = session;
            if (SessionsByDeviceId.TryGetValue(session.DeviceId, out var oldSession))
            {
                oldSession.Revoked = true;
                SessionsByToken.TryRemove(oldSession.SessionToken, out _);
            }
            SessionsByDeviceId[session.DeviceId] = session;

            if (!OmitSessionInitFrame)
            {
                var init = new SessionInitPayload
                {
                    SessionToken = session.SessionToken,
                    NetworkMode = SimulatedNetworkMode
                };
                var envelope = new EncryptedEnvelope
                {
                    Payload = session.Crypto.EncryptString(JsonSerializer.Serialize(init))
                };
                await SendTextFrameAsync(ws, JsonSerializer.Serialize(envelope), ct);
            }

            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested && !session.Revoked)
            {
                var frame = await ReceiveTextFrameAsync(ws, ct);
                if (frame == null)
                    break;

                using var doc = JsonDocument.Parse(frame);
                var frameType = doc.RootElement.TryGetProperty("type", out var tProp) ? tProp.GetString() : null;

                if (!string.Equals(frameType, "encrypted", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _rejectedUnencryptedFramesCount);
                    continue;
                }

                var payloadStr = doc.RootElement.TryGetProperty("payload", out var pProp) ? pProp.GetString() : null;
                if (string.IsNullOrWhiteSpace(payloadStr))
                {
                    Interlocked.Increment(ref _rejectedUnencryptedFramesCount);
                    continue;
                }

                string innerJson;
                try
                {
                    innerJson = session.Crypto.DecryptString(payloadStr);
                }
                catch
                {
                    Interlocked.Increment(ref _rejectedUnencryptedFramesCount);
                    continue;
                }

                using var innerDoc = JsonDocument.Parse(innerJson);
                var innerType = innerDoc.RootElement.TryGetProperty("type", out var itProp) ? itProp.GetString() : null;
                if (string.Equals(innerType, "clipboard", StringComparison.Ordinal))
                {
                    var clip = JsonSerializer.Deserialize<ClipboardPayload>(innerJson, JsonOpts);
                    if (clip != null)
                        ReceivedClipboards.Enqueue(clip);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException)
        {
        }
        finally
        {
            if (session != null && ReferenceEquals(SessionsByDeviceId.GetValueOrDefault(session.DeviceId), session))
            {
                SessionsByDeviceId.TryRemove(session.DeviceId, out _);
                SessionsByToken.TryRemove(session.SessionToken, out _);
                session.Dispose();
            }
        }
    }

    private async Task RejectWsAsync(WebSocket ws, string reason, CancellationToken ct)
    {
        Interlocked.Increment(ref _rejectedKeyExchangeCount);
        _lastWsRejectReason = reason;
        if (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseReceived)
        {
            using var closeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            closeCts.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                await ws.CloseOutputAsync((WebSocketCloseStatus)4403, reason, closeCts.Token);
            }
            catch
            {
                // Ignore transport teardown errors
            }
        }
    }

    private async Task RunUdpLoopAsync(CancellationToken ct)
    {
        if (_udpClient == null) return;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await _udpClient.ReceiveAsync(ct);
                var json = Encoding.UTF8.GetString(result.Buffer);
                using var doc = JsonDocument.Parse(json);
                var msgType = doc.RootElement.TryGetProperty("type", out var tProp) ? tProp.GetString() : null;

                if (string.Equals(msgType, "devicesync_discover_windows", StringComparison.Ordinal))
                {
                    var reply = new WindowsHereMsg
                    {
                        DeviceId = WindowsPeerDeviceId,
                        DeviceName = WindowsPeerDeviceName,
                        Port = UdpPort,
                        Protocol = SyncWireCrypto.ProtocolVersion
                    };
                    var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(reply));
                    await _udpClient.SendAsync(bytes, result.RemoteEndPoint, ct);
                }
                else if (string.Equals(msgType, "devicesync_connect_to_android", StringComparison.Ordinal))
                {
                    var msg = JsonSerializer.Deserialize<ConnectToAndroidMsg>(json, JsonOpts);
                    bool targetValid = msg != null &&
                        (string.IsNullOrEmpty(msg.TargetDeviceId) ||
                         string.Equals(msg.TargetDeviceId, WindowsPeerDeviceId, StringComparison.Ordinal));
                    bool portValid = msg != null && msg.AndroidPort >= 1 && msg.AndroidPort <= 65535;

                    if (msg != null && targetValid && portValid)
                    {
                        ReceivedConnectSignals.Enqueue(msg);
                    }
                    else
                    {
                        Interlocked.Increment(ref _rejectedConnectSignalsCount);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Ignore malformed UDP datagrams
            }
        }
    }

    private static async Task<string?> ReceiveTextFrameAsync(WebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var res = await ws.ReceiveAsync(buffer, ct);
            if (res.MessageType == WebSocketMessageType.Close)
                return null;
            ms.Write(buffer, 0, res.Count);
            if (res.EndOfMessage)
                return Encoding.UTF8.GetString(ms.ToArray());
        }
    }

    private static async Task SendTextFrameAsync(WebSocket ws, string text, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_udpCts != null)
        {
            _udpCts.Cancel();
            if (_udpLoopTask != null)
            {
                try { await _udpLoopTask; } catch { }
            }
            _udpCts.Dispose();
        }
        _udpClient?.Dispose();

        foreach (var session in SessionsByDeviceId.Values)
            session.Dispose();
        SessionsByDeviceId.Clear();
        SessionsByToken.Clear();

        if (_app != null)
        {
            try
            {
                await _app.StopAsync();
                await _app.DisposeAsync();
            }
            catch
            {
                // Best-effort cleanup
            }
        }

        IdentityKeys.Dispose();
    }
}
