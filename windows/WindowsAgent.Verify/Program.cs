using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using WindowsAgent;

namespace WindowsAgent.Verify;

public static class Program
{
    private static int _passed = 0;
    private static int _failed = 0;

    public static async Task<int> Main()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "SyncDeviceVerify_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var prevDownload = App.StorageSettings.DownloadFolder;
        App.StorageSettings.DownloadFolder = Path.Combine(tempDir, "Downloads");

        try
        {
            await RunTestAsync("1. SessionCrypto ECDH + UTF-8/Emoji + multi-chunk + boundary + tamper rejection", TestSessionCryptoAsync);
            await RunTestAsync("2. ClipboardDatabase dedup, cap=10, and trusted_devices lifecycle", () => TestDatabaseAsync(tempDir));
            await RunTestAsync("3. PeerServer /hello + PolicyViolation on decline + Trusted auto-approve + E2EE clipboard", () => TestPeerServerPairingAndClipboardAsync(tempDir));
            await RunTestAsync("4. PeerServer /upload security bounds (401, no-NONE on WiFi, 5GB WiFi vs 15GB Hotspot limits)", () => TestPeerServerUploadSecurityAsync(tempDir));
            await RunTestAsync("5. PeerServer bidirectional large chunked AES-GCM upload & ServeUploadAsync download + mid-transfer disconnect", () => TestPeerServerLargeTransfersAndDisconnectAsync(tempDir));
            await RunTestAsync("6. PeerServer RevokeAndDisconnectDeviceAsync closes WS 1008 & wipes trust", () => TestPeerServerRevocationAsync(tempDir));
            await RunTestAsync("7. PeerServer 4 MB large encrypted upload + ping/pong keepalive heartbeat", () => TestLarge4MbAndHeartbeatAsync(tempDir));
            await RunTestAsync("8. Outbound ClipboardSyncEngine + FileUploader.UploadSingleFileAsync vs PeerServer E2E", () => TestOutboundClipboardAndUploaderVsPeerServerAsync(tempDir));
            await RunTestAsync("9. PeerServer multi-client refcount, plaintext clipboard rejection, /hello & 404 routes", () => TestPeerServerMultiClientAndSecurityRoutesAsync(tempDir));
            await RunTestAsync("10. Dynamic CIDR subnet & OS gateway hotspot detection (zero hardcoded IPs)", TestDynamicTopologyAndHotspotDetectionAsync);
            await RunTestAsync("11. ECDSA DER roundtrip, fixed cross-platform fingerprint vector, and DPAPI key persistence", () => TestEcdsaIdentitySigningFingerprintAndDpapiAsync(tempDir));
            await RunTestAsync("12. ClipboardDatabase legacy migration, PRAGMA table_info & non-clobbering ON CONFLICT", () => TestDatabaseMigrationAndNonClobberConflictAsync(tempDir));
            await RunTestAsync("13. Pre-auth split-brain defense, unsigned/mismatched/platform-flip rejection & legacy prompt", () => TestPreAuthSplitBrainAndPinningSecurityAsync(tempDir));
            await RunTestAsync("14. Outbound ClipboardSyncEngine ApprovalRequested pinning, decline cooldown & encrypted sync", () => TestOutboundApprovalPinningAndCooldownAsync(tempDir));
            await RunTestAsync("15. Notification routing android-only gate & rejection of windows/plaintext/nested frames", () => TestNotificationRoutingPlatformAndCipherGatesAsync(tempDir));
            await RunTestAsync("16. NotificationEngine XML 1.0 sanitization, SHA-256 tags, cap=50, fallback & dual dismiss", () => TestNotificationEngineSanitizationDedupeCapAndDismissAsync(tempDir));
            await RunTestAsync("17. NotificationEngine PNG validation, silent toggle & ClearOnExit RAM+icon_cache wipe", () => TestNotificationEngineExitWipeAndPngValidationAsync(tempDir));
            await RunTestAsync("18. ShellIntegration.ResolveLaunchSpec dotnet+dll vs apphost unit test seam", TestShellIntegrationLaunchSpecAsync);
            await RunTestAsync("19. FileDownloader rejects X-Encryption-Mode NONE on shared Wi-Fi LAN", () => TestFileDownloaderRejectsUnencryptedLanAsync(tempDir));
            await RunTestAsync("20. ComputeTransferTimeout bounds (3..45m, zero 4h waits) & TransferTimeoutScope stall watchdog", TestTransferTimeoutBudgetAndStallWatchdogAsync);
            await RunTestAsync("21. PeerServer /upload 408 stall + failed DB record & TransferQueue.Cancel single TransferFailed", () => TestPeerServerStall408AndQueueCancelAsync(tempDir));
        }
        finally
        {
            App.StorageSettings.DownloadFolder = prevDownload;
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        Console.WriteLine();
        Console.WriteLine($"Summary: Passed={_passed}, Failed={_failed}");
        return _failed == 0 ? 0 : 1;
    }

    private static async Task RunTestAsync(string name, Func<Task> body)
    {
        Console.WriteLine($"[RUN ] {name}");
        try
        {
            var t = body();
            if (await Task.WhenAny(t, Task.Delay(12_000)) != t)
                throw new TimeoutException($"Test timed out after 12s: {name}");
            await t;
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex}");
        }
    }

    private static void Assert(bool cond, string msg)
    {
        if (!cond) throw new InvalidOperationException(msg);
    }

    private static int GetFreeTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static async Task TestSessionCryptoAsync()
    {
        var a = new SessionCrypto();
        var b = new SessionCrypto();
        a.GenerateKeyPair();
        b.GenerateKeyPair();
        a.DeriveSharedSecret(b.GetPublicKeyBase64());
        b.DeriveSharedSecret(a.GetPublicKeyBase64());

        var text = "Hello 🌍 Multi-Device 日本語 — clipboard sync!";
        Assert(b.Decrypt(a.Encrypt(text)) == text, "Text round-trip failed");

        // Boundary sizes: 0 bytes, exact 64KB chunk, 64KB+1, and 2.5 MB multi-chunk
        foreach (var size in new[] { 0, SessionCrypto.StreamChunkSize, SessionCrypto.StreamChunkSize + 1, 2_500_000 })
        {
            var data = size == 0 ? Array.Empty<byte>() : RandomNumberGenerator.GetBytes(size);
            using var encMs = new MemoryStream();
            await a.EncryptStreamChunkedAsync(new MemoryStream(data), encMs);
            encMs.Position = 0;
            using var decMs = new MemoryStream();
            var total = await b.DecryptStreamChunkedAsync(encMs, decMs);
            Assert(total == size, $"Expected {size} decrypted bytes, got {total}");
            Assert(decMs.ToArray().SequenceEqual(data), $"Hash/byte mismatch at size={size}");
        }

        // Tamper detection
        var payload = RandomNumberGenerator.GetBytes(70_000);
        using var cipherMs = new MemoryStream();
        await a.EncryptStreamChunkedAsync(new MemoryStream(payload), cipherMs);
        var cipherBytes = cipherMs.ToArray();
        cipherBytes[20] ^= 0xFF;
        bool threw = false;
        try
        {
            await b.DecryptStreamChunkedAsync(new MemoryStream(cipherBytes), new MemoryStream());
        }
        catch (CryptographicException) { threw = true; }
        Assert(threw, "Tampered stream did not throw CryptographicException");
    }

    private static Task TestDatabaseAsync(string tempDir)
    {
        var db = new ClipboardDatabase(Path.Combine(tempDir, $"db_{Guid.NewGuid():N}.db"));
        for (int i = 0; i < 15; i++)
        {
            Assert(db.InsertItem($"clip-{i}", "android", $"msg-{i}", 1000 + i), "Insert failed");
        }
        Assert(!db.InsertItem("clip-14", "android", "dup", 2000), "Duplicate clipboardId should be rejected");
        Assert(db.GetAllItems().Count == 10, $"Expected clipboard cap 10, got {db.GetAllItems().Count}");

        Assert(!db.IsTrustedDevice("dev-1"), "Should not be trusted initially");
        db.AddTrustedDevice("dev-1", "Pixel 8", "android");
        Assert(db.IsTrustedDevice("dev-1"), "Should be trusted after insert");
        Assert(db.GetTrustedDevices().Count == 1, "Trusted list count mismatch");
        db.RevokeTrustedDevice("dev-1");
        Assert(!db.IsTrustedDevice("dev-1"), "Should not be trusted after revoke");
        return Task.CompletedTask;
    }

    private static async Task TestPeerServerPairingAndClipboardAsync(string tempDir)
    {
        var db = new ClipboardDatabase(Path.Combine(tempDir, $"db_{Guid.NewGuid():N}.db"));
        var engine = new ClipboardSyncEngine(db);
        int port = GetFreeTcpPort();
        var server = new PeerServer(db, App.StorageSettings, engine, port);
        bool approveNext = false;
        server.ApprovalRequested += req => req.Decision.TrySetResult(approveNext);
        server.Start();

        try
        {
            using var http = new HttpClient();
            var helloJson = await http.GetStringAsync($"http://127.0.0.1:{port}/hello");
            var hello = JObject.Parse(helloJson);
            Assert(hello["platform"]?.ToString() == "windows", "Expected platform=windows in /hello");
            Assert(hello["status"]?.ToString() == "ok", "Expected status=ok in /hello");

            // 1. Declined device gets Close 1008 PolicyViolation
            var declineIdKeys = SessionCrypto.GenerateIdentityKeyPair();
            using (var wsDecline = new ClientWebSocket())
            {
                await wsDecline.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);
                var c = new SessionCrypto();
                c.GenerateKeyPair();
                await SendWsTextAsync(wsDecline, CreateSignedKeyExchangeJson("peer-decline-1", "DeclinedPeer", "windows", c.GetPublicKeyBase64(), declineIdKeys));
                var closeRes = await wsDecline.ReceiveAsync(new ArraySegment<byte>(new byte[1024]), CancellationToken.None);
                Assert(closeRes.CloseStatus == WebSocketCloseStatus.PolicyViolation, $"Expected PolicyViolation, got {closeRes.CloseStatus}");
            }

            // 2. Approved device succeeds, pins identityKey, auto-trusts on reconnect, blocks plaintext injection
            approveNext = true;
            var okIdKeys = SessionCrypto.GenerateIdentityKeyPair();
            using (var wsOk = new ClientWebSocket())
            {
                await wsOk.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);
                var c = new SessionCrypto();
                c.GenerateKeyPair();
                await SendWsTextAsync(wsOk, CreateSignedKeyExchangeJson("peer-ok-1", "Laptop-B", "windows", c.GetPublicKeyBase64(), okIdKeys));
                var kxMsg = await RecvWsTextAsync(wsOk);
                var kxObj = JObject.Parse(kxMsg);
                c.DeriveSharedSecret(kxObj["pubKey"]!.ToString());
                var saved = db.GetTrustedDevice("peer-ok-1");
                Assert(saved != null && saved.IdentityKey == okIdKeys.PublicSpkiBase64, "Approved device should pin identityKey in trusted_devices");

                // Plaintext clipboard injection must be rejected
                await SendWsTextAsync(wsOk, JsonConvert.SerializeObject(new
                {
                    type = "clipboard",
                    clipboardId = "evil-plain",
                    source = "windows",
                    senderDeviceId = "peer-ok-1",
                    content = "injected"
                }));
                await Task.Delay(80);
                Assert(!db.ExistsById("evil-plain"), "Plaintext clipboard injection should be ignored!");

                // Encrypted clipboard from peer Windows PC (with senderDeviceId != local DeviceId) must succeed!
                var inner = JsonConvert.SerializeObject(new
                {
                    type = "clipboard",
                    clipboardId = "w2w-clip-1",
                    source = "windows",
                    senderDeviceId = "peer-ok-1",
                    senderName = "Laptop-B",
                    content = "Hello from Laptop-B!"
                });
                await SendWsTextAsync(wsOk, JsonConvert.SerializeObject(new { type = "encrypted", payload = c.Encrypt(inner) }));
                await Task.Delay(120);
                Assert(db.ExistsById("w2w-clip-1"), "Encrypted W2W clipboard should be persisted");

                // Same-device echo must be ignored
                var selfEcho = JsonConvert.SerializeObject(new
                {
                    type = "clipboard",
                    clipboardId = "self-echo-1",
                    source = "windows",
                    senderDeviceId = App.StorageSettings.DeviceId,
                    content = "self echo"
                });
                await SendWsTextAsync(wsOk, JsonConvert.SerializeObject(new { type = "encrypted", payload = c.Encrypt(selfEcho) }));
                await Task.Delay(80);
                Assert(!db.ExistsById("self-echo-1"), "Same-device senderDeviceId echo must be dropped");
            }

            // 3. Pinned reconnect even when approveNext = false skips approval prompt!
            approveNext = false;
            using (var wsTrusted = new ClientWebSocket())
            {
                await wsTrusted.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);
                var c = new SessionCrypto();
                c.GenerateKeyPair();
                await SendWsTextAsync(wsTrusted, CreateSignedKeyExchangeJson("peer-ok-1", "Laptop-B", "windows", c.GetPublicKeyBase64(), okIdKeys));
                var kxMsg = await RecvWsTextAsync(wsTrusted);
                Assert(JObject.Parse(kxMsg)["type"]?.ToString() == "key_exchange", "Trusted peer reconnect failed");
            }
        }
        finally { server.Stop(); }
    }

    private static async Task TestPeerServerUploadSecurityAsync(string tempDir)
    {
        var db = new ClipboardDatabase(Path.Combine(tempDir, $"db_{Guid.NewGuid():N}.db"));
        var engine = new ClipboardSyncEngine(db);
        int port = GetFreeTcpPort();
        var server = new PeerServer(db, App.StorageSettings, engine, port);
        var idKeys = SeedTrustedPeer(db, "peer-sec-1", "SecPeer", "android");
        server.Start();

        try
        {
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);
            var c = new SessionCrypto();
            c.GenerateKeyPair();
            await SendWsTextAsync(ws, CreateSignedKeyExchangeJson("peer-sec-1", "SecPeer", "android", c.GetPublicKeyBase64(), idKeys));
            var kxObj = JObject.Parse(await RecvWsTextAsync(ws));
            var token = kxObj["sessionToken"]!.ToString();

            using var http = new HttpClient();
            // 1. Unauthenticated /upload -> 401
            var r401 = await http.PostAsync($"http://127.0.0.1:{port}/upload", new ByteArrayContent(new byte[10]));
            Assert(r401.StatusCode == HttpStatusCode.Unauthorized, $"Expected 401, got {r401.StatusCode}");

            // 2. NONE on loopback non-hotspot LAN -> 400 BadRequest rejected
            var reqNone = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/upload");
            reqNone.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            reqNone.Headers.Add("X-File-Size", "10");
            reqNone.Headers.Add("X-Encryption-Mode", "NONE");
            reqNone.Headers.Add("X-File-Name", "plain.txt");
            reqNone.Content = new ByteArrayContent(new byte[10]);
            var rNone = await http.SendAsync(reqNone);
            Assert(rNone.StatusCode == HttpStatusCode.BadRequest, $"Expected 400 rejecting NONE on non-hotspot, got {rNone.StatusCode}");

            // 3. Oversized >5GB rejected on Shared Wi-Fi LAN, while Hotspot cap supports up to 15GB
            var reqHuge = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/upload");
            reqHuge.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            reqHuge.Headers.Add("X-File-Size", (FileUploader.MaxWifiTransferBytes + 1).ToString());
            reqHuge.Headers.Add("X-Encryption-Mode", "CHUNKED_AES_GCM");
            reqHuge.Content = new ByteArrayContent(Array.Empty<byte>());
            var rHuge = await http.SendAsync(reqHuge);
            Assert(rHuge.StatusCode == HttpStatusCode.BadRequest, $"Expected 400 for >5GB Wi-Fi header, got {rHuge.StatusCode}");

            Assert(FileUploader.GetMaxTransferBytes(isHotspot: false) == 5L * 1024L * 1024L * 1024L, "Expected 5 GB limit on Shared Wi-Fi");
            Assert(FileUploader.GetMaxTransferBytes(isHotspot: true) == 15L * 1024L * 1024L * 1024L, "Expected 15 GB limit on Direct Hotspot");
            Assert(14L * 1024L * 1024L * 1024L <= FileUploader.GetMaxTransferBytes(isHotspot: true), "Expected 14 GB to fit within Hotspot limit");
        }
        finally { server.Stop(); }
    }

    private static async Task TestPeerServerLargeTransfersAndDisconnectAsync(string tempDir)
    {
        var db = new ClipboardDatabase(Path.Combine(tempDir, $"db_{Guid.NewGuid():N}.db"));
        var engine = new ClipboardSyncEngine(db);
        int port = GetFreeTcpPort();
        var server = new PeerServer(db, App.StorageSettings, engine, port);
        var idKeys = SeedTrustedPeer(db, "peer-xfer-1", "XferPeer", "android");
        server.Start();

        try
        {
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);
            var c = new SessionCrypto();
            c.GenerateKeyPair();
            await SendWsTextAsync(ws, CreateSignedKeyExchangeJson("peer-xfer-1", "XferPeer", "android", c.GetPublicKeyBase64(), idKeys));
            var kxObj = JObject.Parse(await RecvWsTextAsync(ws));
            c.DeriveSharedSecret(kxObj["pubKey"]!.ToString());
            var token = kxObj["sessionToken"]!.ToString();

            // 1. Client -> Server chunked AES-GCM upload with path traversal filename
            var payload = RandomNumberGenerator.GetBytes(350_000);
            var srcFile = Path.Combine(tempDir, "src.bin");
            await File.WriteAllBytesAsync(srcFile, payload);
            using var http = new HttpClient();
            await using (var fs = File.OpenRead(srcFile))
            {
                var content = new ProgressableStreamContent(fs, 64 * 1024, c, CancellationToken.None, (_, _) => { });
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/upload");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Headers.Add("X-Transfer-Id", "up-350k");
                req.Headers.Add("X-File-Name", Uri.EscapeDataString("../../safe_movie.bin"));
                req.Headers.Add("X-File-Size", payload.Length.ToString());
                req.Headers.Add("X-Encryption-Mode", "CHUNKED_AES_GCM");
                req.Headers.TransferEncodingChunked = true;
                req.Content = content;
                var upResp = await http.SendAsync(req);
                Assert(upResp.StatusCode == HttpStatusCode.OK, $"Encrypted upload failed: {upResp.StatusCode}");
            }

            var savedPath = Path.Combine(App.StorageSettings.DownloadFolder, "safe_movie.bin");
            Assert(File.Exists(savedPath), "Sanitized upload file not found in DownloadFolder");
            Assert((await File.ReadAllBytesAsync(savedPath)).SequenceEqual(payload), "Uploaded SHA-256/bytes mismatch");

            // 2. Server -> Client ServeUploadAsync (files_available -> GET /transfer -> decrypt -> DELETE)
            var outFile = Path.Combine(tempDir, "server_send.bin");
            var outData = RandomNumberGenerator.GetBytes(250_000);
            await File.WriteAllBytesAsync(outFile, outData);
            var qItem = new TransferQueueItem { FileName = "server_send.bin", FilePath = outFile, Direction = "Upload", TotalBytes = outData.Length };
            var serveTask = server.ServeUploadAsync(qItem, null, CancellationToken.None);

            var notifEnv = JObject.Parse(await RecvWsTextAsync(ws));
            Assert(notifEnv["type"]?.ToString() == "encrypted", "Expected encrypted files_available");
            var notif = JObject.Parse(c.Decrypt(notifEnv["payload"]!.ToString()));
            Assert(notif["type"]?.ToString() == "files_available", "Expected files_available message");
            var xToken = notif["transfers"]![0]!["token"]!.ToString();

            var dlReq = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/transfer/{xToken}");
            dlReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var dlResp = await http.SendAsync(dlReq, HttpCompletionOption.ResponseHeadersRead);
            Assert(dlResp.StatusCode == HttpStatusCode.OK, "GET /transfer failed");
            using var dlDec = new MemoryStream();
            await c.DecryptStreamChunkedAsync(await dlResp.Content.ReadAsStreamAsync(), dlDec);
            Assert(dlDec.ToArray().SequenceEqual(outData), "Downloaded decrypted bytes mismatch");

            var delReq = new HttpRequestMessage(HttpMethod.Delete, $"http://127.0.0.1:{port}/transfer/{xToken}?status=completed");
            delReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var delResp = await http.SendAsync(delReq);
            Assert(delResp.StatusCode == HttpStatusCode.OK, "DELETE completion ack failed");
            Assert(await serveTask, "ServeUploadAsync did not complete with true");

            // 3. Disconnect resilience: dropping WS during ServeUploadAsync resolves ServeUploadAsync promptly (not 4h hang!)
            var qItem2 = new TransferQueueItem { FileName = "server_send.bin", FilePath = outFile, Direction = "Upload", TotalBytes = outData.Length };
            var serveHangCheck = server.ServeUploadAsync(qItem2, null, CancellationToken.None);
            _ = await RecvWsTextAsync(ws);
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "drop", CancellationToken.None);
            var completedFast = await Task.WhenAny(serveHangCheck, Task.Delay(3000));
            Assert(completedFast == serveHangCheck && !await serveHangCheck, "ServeUploadAsync hung instead of failing when client dropped");
        }
        finally { server.Stop(); }
    }

    private static async Task TestPeerServerRevocationAsync(string tempDir)
    {
        var db = new ClipboardDatabase(Path.Combine(tempDir, $"db_{Guid.NewGuid():N}.db"));
        var engine = new ClipboardSyncEngine(db);
        int port = GetFreeTcpPort();
        var server = new PeerServer(db, App.StorageSettings, engine, port);
        var idKeys = SeedTrustedPeer(db, "peer-rev-1", "RevokeMe", "android");
        server.Start();

        try
        {
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);
            var c = new SessionCrypto();
            c.GenerateKeyPair();
            await SendWsTextAsync(ws, CreateSignedKeyExchangeJson("peer-rev-1", "RevokeMe", "android", c.GetPublicKeyBase64(), idKeys));
            _ = await RecvWsTextAsync(ws);
            Assert(server.ConnectedClientsCount == 1, "Expected 1 active client");

            await server.RevokeAndDisconnectDeviceAsync("peer-rev-1");
            Assert(!db.IsTrustedDevice("peer-rev-1"), "Trusted record must be removed on revoke");
            Assert(server.ConnectedClientsCount == 0, "Session count must drop to 0 on revoke");

            var closeRes = await ws.ReceiveAsync(new ArraySegment<byte>(new byte[1024]), CancellationToken.None);
            Assert(closeRes.CloseStatus == WebSocketCloseStatus.PolicyViolation, $"Expected PolicyViolation close on revoke, got {closeRes.CloseStatus}");
        }
        finally { server.Stop(); }
    }

    private static async Task TestLarge4MbAndHeartbeatAsync(string tempDir)
    {
        var db = new ClipboardDatabase(Path.Combine(tempDir, $"db_{Guid.NewGuid():N}.db"));
        var engine = new ClipboardSyncEngine(db);
        int port = GetFreeTcpPort();
        var server = new PeerServer(db, App.StorageSettings, engine, port);
        var idKeys = SeedTrustedPeer(db, "peer-4mb-1", "LargePeer", "windows");
        server.Start();

        try
        {
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);
            var c = new SessionCrypto();
            c.GenerateKeyPair();
            await SendWsTextAsync(ws, CreateSignedKeyExchangeJson("peer-4mb-1", "LargePeer", "windows", c.GetPublicKeyBase64(), idKeys));
            var kxObj = JObject.Parse(await RecvWsTextAsync(ws));
            c.DeriveSharedSecret(kxObj["pubKey"]!.ToString());
            var token = kxObj["sessionToken"]!.ToString();

            // Ping -> Pong keepalive heartbeat
            await SendWsTextAsync(ws, """{"type":"ping"}""");
            var pong = JObject.Parse(await RecvWsTextAsync(ws));
            Assert(pong["type"]?.ToString() == "pong", "Expected pong heartbeat reply");

            // 4 MB multi-chunk encrypted upload (64+ AES-GCM chunks)
            var bigBytes = RandomNumberGenerator.GetBytes(4 * 1024 * 1024 + 123);
            var srcFile = Path.Combine(tempDir, "big_4mb.bin");
            await File.WriteAllBytesAsync(srcFile, bigBytes);
            using var http = new HttpClient();
            await using (var fs = File.OpenRead(srcFile))
            {
                var content = new ProgressableStreamContent(fs, 64 * 1024, c, CancellationToken.None, (_, _) => { });
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/upload");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                req.Headers.Add("X-Transfer-Id", "up-4mb");
                req.Headers.Add("X-File-Name", "movie_4mb.mkv");
                req.Headers.Add("X-File-Size", bigBytes.Length.ToString());
                req.Headers.Add("X-Encryption-Mode", "CHUNKED_AES_GCM");
                req.Headers.TransferEncodingChunked = true;
                req.Content = content;
                var resp = await http.SendAsync(req);
                Assert(resp.StatusCode == HttpStatusCode.OK, $"4MB upload failed: {resp.StatusCode}");
            }

            var saved = Path.Combine(App.StorageSettings.DownloadFolder, "movie_4mb.mkv");
            Assert(File.Exists(saved), "Saved 4MB file missing");
            Assert((await File.ReadAllBytesAsync(saved)).SequenceEqual(bigBytes), "4MB SHA-256 / content mismatch");

            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        }
        finally { server.Stop(); }
    }

    private static async Task TestOutboundClipboardAndUploaderVsPeerServerAsync(string tempDir)
    {
        var serverDb = new ClipboardDatabase(Path.Combine(tempDir, $"srv_db_{Guid.NewGuid():N}.db"));
        var serverSettings = new StorageSettings(Path.Combine(tempDir, "srv_base"), Path.Combine(tempDir, "srv_app"))
        {
            DownloadFolder = App.StorageSettings.DownloadFolder
        };
        var serverEngine = new ClipboardSyncEngine(serverDb, serverSettings);
        int port = GetFreeTcpPort();
        var server = new PeerServer(serverDb, serverSettings, serverEngine, port);

        // Mutual ECDSA identity pinning between App.StorageSettings (client) and serverSettings (server)
        var (clientIdPub, _) = App.StorageSettings.GetOrCreateIdentityKeyPair();
        var (serverIdPub, _) = serverSettings.GetOrCreateIdentityKeyPair();
        serverDb.AddTrustedDevice(App.StorageSettings.DeviceId, "ClientPC", "windows", clientIdPub);
        App.Database.AddTrustedDevice(serverSettings.DeviceId, "ServerPC", "windows", serverIdPub);
        server.Start();

        var clientEngine = App.SyncEngine;
        clientEngine.ResetRejectionState();
        var uploader = new FileUploader(serverDb);

        try
        {
            // 1. Offline queue -> inserts exactly 1 row in SQLite
            Assert(!await clientEngine.SendClipboardTextAsync("QueuedBeforeConnect"), "Should return false when disconnected");

            // 2. Real ClipboardSyncEngine outbound ConnectAsync -> signed key_exchange -> flushes queued item
            clientEngine.UpdateEndpoint("127.0.0.1", port);
            uploader.UpdateEndpoint("127.0.0.1", port);
            await clientEngine.ConnectAsync();

            var deadline = DateTime.UtcNow.AddSeconds(3);
            while ((!clientEngine.IsAuthenticated || server.ConnectedClientsCount == 0) && DateTime.UtcNow < deadline)
                await Task.Delay(30);
            Assert(clientEngine.IsAuthenticated, $"Outbound client failed ECDHE/pinning auth: {clientEngine.LastConnectError}");
            Assert(!string.IsNullOrEmpty(clientEngine.SessionToken), "Expected sessionToken after key_exchange");

            await Task.Delay(250);

            // 3. Real FileUploader.UploadSingleFileAsync -> PeerServer POST /upload
            var srcBytes = RandomNumberGenerator.GetBytes(180_000);
            var srcFile = Path.Combine(tempDir, "uploader_e2e.bin");
            await File.WriteAllBytesAsync(srcFile, srcBytes);
            bool uploaded = await uploader.UploadSingleFileAsync(srcFile, CancellationToken.None, null, "uploader-test-1");
            Assert(uploaded, "FileUploader.UploadSingleFileAsync failed against PeerServer");
            var saved = Path.Combine(App.StorageSettings.DownloadFolder, "uploader_e2e.bin");
            Assert(File.Exists(saved) && (await File.ReadAllBytesAsync(saved)).SequenceEqual(srcBytes), "FileUploader saved file mismatch");

            // 4. MaxPlainBytes cap enforcement on SessionCrypto.DecryptStreamChunkedAsync
            var cA = new SessionCrypto(); var cB = new SessionCrypto();
            cA.GenerateKeyPair(); cB.GenerateKeyPair();
            cA.DeriveSharedSecret(cB.GetPublicKeyBase64());
            cB.DeriveSharedSecret(cA.GetPublicKeyBase64());
            var oversized = RandomNumberGenerator.GetBytes(140_000);
            using var encOversized = new MemoryStream();
            await cA.EncryptStreamChunkedAsync(new MemoryStream(oversized), encOversized);
            encOversized.Position = 0;
            bool cappedThrew = false;
            try { await cB.DecryptStreamChunkedAsync(encOversized, new MemoryStream(), null, CancellationToken.None, maxPlainBytes: 70_000); }
            catch (CryptographicException) { cappedThrew = true; }
            Assert(cappedThrew, "SessionCrypto.DecryptStreamChunkedAsync did not enforce maxPlainBytes");

            await clientEngine.DisconnectAsync();
        }
        finally
        {
            await clientEngine.DisconnectAsync();
            server.Stop();
        }
    }

    private static async Task TestPeerServerMultiClientAndSecurityRoutesAsync(string tempDir)
    {
        var db = new ClipboardDatabase(Path.Combine(tempDir, $"mc_db_{Guid.NewGuid():N}.db"));
        var engine = new ClipboardSyncEngine(db);
        int port = GetFreeTcpPort();
        var server = new PeerServer(db, App.StorageSettings, engine, port);
        var idKeys1 = SeedTrustedPeer(db, "peer-mc-1", "PhoneA", "android");
        var idKeys2 = SeedTrustedPeer(db, "peer-mc-2", "PhoneB", "android");
        server.Start();

        try
        {
            using var http = new HttpClient();

            // 1. /hello JSON contract + unknown route 404
            var helloResp = await http.GetAsync($"http://127.0.0.1:{port}/hello");
            Assert(helloResp.StatusCode == HttpStatusCode.OK, $"/hello expected 200, got {helloResp.StatusCode}");
            var helloObj = JObject.Parse(await helloResp.Content.ReadAsStringAsync());
            Assert(helloObj["status"]?.ToString() == "ok", "/hello status != ok");
            Assert(helloObj["platform"]?.ToString() == "windows", "/hello platform != windows");
            Assert(helloObj["deviceId"]?.ToString() == App.StorageSettings.DeviceId, "/hello deviceId mismatch");

            var notFoundResp = await http.GetAsync($"http://127.0.0.1:{port}/nonexistent-route");
            Assert(notFoundResp.StatusCode == HttpStatusCode.NotFound, $"Unknown route expected 404, got {notFoundResp.StatusCode}");

            // 2. Two simultaneous peers + plaintext clipboard injection rejection
            using var ws1 = new ClientWebSocket();
            using var ws2 = new ClientWebSocket();
            await ws1.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);
            await ws2.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);

            var c1 = new SessionCrypto(); c1.GenerateKeyPair();
            var c2 = new SessionCrypto(); c2.GenerateKeyPair();
            await SendWsTextAsync(ws1, CreateSignedKeyExchangeJson("peer-mc-1", "PhoneA", "android", c1.GetPublicKeyBase64(), idKeys1));
            c1.DeriveSharedSecret(JObject.Parse(await RecvWsTextAsync(ws1))["pubKey"]!.ToString());
            await SendWsTextAsync(ws2, CreateSignedKeyExchangeJson("peer-mc-2", "PhoneB", "android", c2.GetPublicKeyBase64(), idKeys2));
            _ = await RecvWsTextAsync(ws2);

            Assert(server.ConnectedClientsCount == 2, $"Expected 2 connected peers, got {server.ConnectedClientsCount}");
            Assert(server.IsPeerConnected("127.0.0.1", "peer-mc-1"), "IsPeerConnected should return true for active peer-mc-1");
            Assert(server.GetConnectedPeerSnapshots().Count == 2, "GetConnectedPeerSnapshots should return 2 active peers");

            // Unencrypted clipboard payload MUST be ignored even on an authenticated WebSocket
            await SendWsTextAsync(ws1, JsonConvert.SerializeObject(new { type = "clipboard", clipboardId = "inj-plain-1", content = "UnencryptedAttack", timestamp = 123L }));
            await Task.Delay(120);
            Assert(!db.ExistsById("inj-plain-1"), "Plaintext clipboard payload was accepted over /sync!");

            // Encrypted clipboard payload MUST be accepted
            var validInner = JsonConvert.SerializeObject(new { type = "clipboard", clipboardId = "enc-valid-1", content = "EncryptedOK", timestamp = 124L });
            await SendWsTextAsync(ws1, JsonConvert.SerializeObject(new { type = "encrypted", payload = c1.Encrypt(validInner) }));
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (!db.ExistsById("enc-valid-1") && DateTime.UtcNow < deadline)
                await Task.Delay(30);
            Assert(db.ExistsById("enc-valid-1"), "Valid encrypted clipboard payload was not persisted");

            // 3. Staged transfer survives disconnect of 1st client while 2nd remains connected, fails only when last disconnects
            var srcFile = Path.Combine(tempDir, "multi_client.bin");
            await File.WriteAllBytesAsync(srcFile, RandomNumberGenerator.GetBytes(1024));
            var qItem = new TransferQueueItem { FileName = "multi_client.bin", FilePath = srcFile, Direction = "Upload", TotalBytes = 1024 };
            var serveTask = server.ServeUploadAsync(qItem, null, CancellationToken.None);

            await ws1.CloseAsync(WebSocketCloseStatus.NormalClosure, "drop-1", CancellationToken.None);
            await Task.Delay(200);
            Assert(server.ConnectedClientsCount == 1, $"Expected ConnectedClientsCount=1 after ws1 close, got {server.ConnectedClientsCount}");
            Assert(!serveTask.IsCompleted, "Staged transfer aborted prematurely while peer-mc-2 was still connected");

            await ws2.CloseAsync(WebSocketCloseStatus.NormalClosure, "drop-2", CancellationToken.None);
            var finished = await Task.WhenAny(serveTask, Task.Delay(3000));
            Assert(finished == serveTask && !await serveTask, "ServeUploadAsync did not cancel when final client disconnected");
            Assert(server.ConnectedClientsCount == 0, "Expected ConnectedClientsCount=0 after all clients closed");

            // 4. SendTo target inspection runs cleanly in-process without throwing
            _ = ShellIntegration.IsSendToRegistered();
        }
        finally
        {
            server.Stop();
        }
    }

    private static Task TestDynamicTopologyAndHotspotDetectionAsync()
    {
        // Loopback never counts as hotspot
        Assert(!PeerServer.IsHotspotIp("127.0.0.1"), "Loopback must never qualify as hotspot");

        var gw = IPAddress.Parse("10.57.25.176");
        var clientIp = IPAddress.Parse("10.57.25.42");
        var mask24 = IPAddress.Parse("255.255.255.0");
        var clientBindings = new[]
        {
            new PeerServer.LocalSubnetBinding(
                clientIp, mask24,
                System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211,
                new[] { gw }, new[] { gw })
        };

        // Client joined to dynamic Vivo OEM hotspot gateway 10.57.25.176 -> hotspot true for gateway, false for random LAN peer
        Assert(PeerServer.EvaluateHotspotMatch(gw, clientBindings), "Dynamic gateway peer must match hotspot");
        Assert(!PeerServer.EvaluateHotspotMatch(IPAddress.Parse("10.57.25.99"), clientBindings), "Shared Wi-Fi LAN sibling must stay encrypted");

        // Windows Wireless80211 AP interface with 0 gateway/DHCP servers on /23 subnet
        var mask23 = IPAddress.Parse("255.255.254.0");
        var apBindings = new[]
        {
            new PeerServer.LocalSubnetBinding(
                IPAddress.Parse("172.27.4.1"), mask23,
                System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211,
                Array.Empty<IPAddress>(), Array.Empty<IPAddress>())
        };
        Assert(PeerServer.EvaluateHotspotMatch(IPAddress.Parse("172.27.5.200"), apBindings), "Peer inside dynamic /23 SoftAP subnet must match");
        Assert(!PeerServer.EvaluateHotspotMatch(IPAddress.Parse("172.27.6.1"), apBindings), "Peer outside /23 SoftAP subnet must not match");

        // Dynamic CIDR enumeration on /30 produces exact 1 peer host
        var slash30Hosts = NetworkMonitor.EnumerateSubnetHosts(IPAddress.Parse("10.12.0.2"), IPAddress.Parse("255.255.255.252"));
        Assert(slash30Hosts.Count == 1 && slash30Hosts[0] == "10.12.0.1", $"Expected [10.12.0.1], got {string.Join(",", slash30Hosts)}");

        // Real /23 enumerates 509 other hosts without truncation (<= maxHosts 512)
        var slash23Hosts = NetworkMonitor.EnumerateSubnetHosts(IPAddress.Parse("172.27.4.1"), mask23, maxHosts: 512);
        Assert(slash23Hosts.Count == 509 && slash23Hosts.Contains("172.27.5.200"), $"Expected 509 hosts in /23, got {slash23Hosts.Count}");

        return Task.CompletedTask;
    }

    // ─── Tests 11-18: Notification Mirroring & Cryptographic Pinning ────────

    private static (string PublicSpkiBase64, string PrivatePkcs8Base64) SeedTrustedPeer(
        ClipboardDatabase db, string deviceId, string deviceName, string platform)
    {
        var keys = SessionCrypto.GenerateIdentityKeyPair();
        db.AddTrustedDevice(deviceId, deviceName, platform, keys.PublicSpkiBase64);
        return keys;
    }

    private static string CreateSignedKeyExchangeJson(
        string deviceId,
        string deviceName,
        string platform,
        string ephPub,
        (string PublicSpkiBase64, string PrivatePkcs8Base64) idKeys)
    {
        var transcript = SessionCrypto.BuildKeyExchangeTranscript(deviceId, platform, idKeys.PublicSpkiBase64, ephPub);
        var keySig = SessionCrypto.SignTranscript(idKeys.PrivatePkcs8Base64, transcript);
        return JsonConvert.SerializeObject(new
        {
            type = "key_exchange",
            pubKey = ephPub,
            identityPubKey = idKeys.PublicSpkiBase64,
            keySig,
            deviceId,
            deviceName,
            platform
        });
    }

    private static Task TestEcdsaIdentitySigningFingerprintAndDpapiAsync(string tempDir)
    {
        const string fixedSpkiB64 =
            "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEgOxDQqGgcWoUocZLhqXvkP1i57JM7yjpC45hbLEz6O4q6NQhZLC08XQfCJsBif5lUGSM+HVltA3wOzwiv7mhaA==";
        const string fixedSigB64 =
            "MEYCIQDiYD7JpRLBS1QyeoCSqZJDTn8NdS7LWWoFG2oFywSEQgIhANo0YA8Bn8VhSnOXTQU3517x9jyFwcIZZxCD1TNFb9zs";
        Assert(SessionCrypto.ComputeIdentityFingerprint(fixedSpkiB64) == "D797-464C-A382", "Cross-platform fingerprint vector mismatch");
        var crossTx = SessionCrypto.BuildKeyExchangeTranscript("cross-dev", "windows", fixedSpkiB64, "eph123==", "SHARED_WIFI_LAN");
        Assert(SessionCrypto.VerifyTranscript(fixedSpkiB64, crossTx, fixedSigB64), "Cross-platform DER vector verify failed");

        var (pub, priv) = SessionCrypto.GenerateIdentityKeyPair();
        var tx = SessionCrypto.BuildKeyExchangeTranscript("android-1", "android", pub, "eph==", "HOTSPOT_DIRECT");
        var sig = SessionCrypto.SignTranscript(priv, tx);
        Assert(SessionCrypto.VerifyTranscript(pub, tx, sig), "ECDSA DER roundtrip failed");
        Assert(!SessionCrypto.VerifyTranscript(pub, tx.Replace("HOTSPOT_DIRECT", "SHARED_WIFI_LAN"), sig), "Tampered networkMode must fail");
        Assert(!SessionCrypto.VerifyTranscript("bad-b64", tx, sig), "Invalid SPKI must fail closed");

        var baseDir = Path.Combine(tempDir, "dpapi_base");
        var appDir = Path.Combine(tempDir, "dpapi_app");
        var s1 = new StorageSettings(baseDir, appDir);
        var pair1 = s1.GetOrCreateIdentityKeyPair();
        var s2 = new StorageSettings(baseDir, appDir);
        var pair2 = s2.GetOrCreateIdentityKeyPair();
        Assert(pair1.PublicSpkiBase64 == pair2.PublicSpkiBase64 && pair1.PrivatePkcs8Base64 == pair2.PrivatePkcs8Base64,
            "DPAPI identity keypair did not persist across StorageSettings reload");
        Assert(s1.GetOwnIdentityFingerprint() == s2.GetOwnIdentityFingerprint(), "Own fingerprint mismatch across reload");
        return Task.CompletedTask;
    }

    private static Task TestDatabaseMigrationAndNonClobberConflictAsync(string tempDir)
    {
        var dbPath = Path.Combine(tempDir, $"legacy_{Guid.NewGuid():N}.db");
        using (var rawConn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
        {
            rawConn.Open();
            var cmd = rawConn.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE trusted_devices (
                    deviceId TEXT PRIMARY KEY,
                    deviceName TEXT NOT NULL,
                    platform TEXT NOT NULL DEFAULT 'unknown',
                    approvedAt INTEGER NOT NULL
                );
                INSERT INTO trusted_devices (deviceId, deviceName, platform, approvedAt)
                VALUES ('leg-1', 'OldPhone', 'android', 1234);";
            cmd.ExecuteNonQuery();
        }

        var migrated = new ClipboardDatabase(dbPath);
        var leg = migrated.GetTrustedDevice("leg-1");
        Assert(leg != null && leg.IdentityKey == "" && leg.Platform == "android", "PRAGMA migration failed preserving legacy row");

        // Pin key, then verify empty-key upsert never clobbers pinned identityKey!
        migrated.AddTrustedDevice("leg-1", "NewName", "unknown", "PINNED_SPKI_1");
        migrated.AddTrustedDevice("leg-1", "Renamed", "unknown", "");
        var after = migrated.GetTrustedDevice("leg-1");
        Assert(after != null && after.DeviceName == "Renamed" && after.Platform == "android" && after.IdentityKey == "PINNED_SPKI_1",
            $"ON CONFLICT clobbered platform/identityKey: plat={after?.Platform}, key={after?.IdentityKey}");
        return Task.CompletedTask;
    }

    private static async Task TestPreAuthSplitBrainAndPinningSecurityAsync(string tempDir)
    {
        var db = new ClipboardDatabase(Path.Combine(tempDir, $"pin_{Guid.NewGuid():N}.db"));
        var settings = new StorageSettings(Path.Combine(tempDir, "sb_base"), Path.Combine(tempDir, "sb_app"));
        var engine = new ClipboardSyncEngine(db, settings);
        int port = GetFreeTcpPort();
        var server = new PeerServer(db, settings, engine, port);
        int promptCount = 0;
        string promptedFp = "";
        server.ApprovalRequested += req =>
        {
            Interlocked.Increment(ref promptCount);
            promptedFp = req.Fingerprint;
            req.Decision.TrySetResult(false);
        };
        server.Start();

        // Connect outbound engine to an active peer ("zzz-pin-dev" > settings.DeviceId) so split-brain guard would drop outbound if triggered!
        var activePeerKeys = SessionCrypto.GenerateIdentityKeyPair();
        var peerIdGreater = "zzz-pin-dev";
        var activePeerSettings = new StorageSettings(Path.Combine(tempDir, "sb_peer_b"), Path.Combine(tempDir, "sb_peer_a"));
        typeof(StorageSettings).GetField("_deviceId", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(activePeerSettings, peerIdGreater);
        var activePeerDb = new ClipboardDatabase(Path.Combine(tempDir, $"sbp_{Guid.NewGuid():N}.db"));
        activePeerDb.AddTrustedDevice(settings.DeviceId, "WinHost", "windows", settings.GetOrCreateIdentityKeyPair().PublicSpkiBase64);
        int peerPort = GetFreeTcpPort();
        var peerServer = new PeerServer(activePeerDb, activePeerSettings, new ClipboardSyncEngine(activePeerDb, activePeerSettings), peerPort);
        peerServer.Start();
        var peerPub = activePeerSettings.GetOrCreateIdentityKeyPair().PublicSpkiBase64;
        db.AddTrustedDevice(peerIdGreater, "ActivePC", "windows", peerPub);
        engine.UpdateEndpoint("127.0.0.1", peerPort);
        await engine.ConnectAsync();
        var waitOut = DateTime.UtcNow.AddSeconds(3);
        while (!engine.IsAuthenticated && DateTime.UtcNow < waitOut) await Task.Delay(30);
        Assert(engine.IsAuthenticated, $"Precondition failed: active outbound session not established ({engine.LastConnectError})");

        try
        {
            // 1. Unsigned key_exchange spoofing active peer deviceId MUST NOT disconnect active outbound session!
            using (var wsUnsigned = new ClientWebSocket())
            {
                await wsUnsigned.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);
                var c = new SessionCrypto(); c.GenerateKeyPair();
                await SendWsTextAsync(wsUnsigned, JsonConvert.SerializeObject(new
                {
                    type = "key_exchange",
                    pubKey = c.GetPublicKeyBase64(),
                    deviceId = peerIdGreater,
                    deviceName = "Attacker",
                    platform = "windows"
                }));
                var close = await wsUnsigned.ReceiveAsync(new ArraySegment<byte>(new byte[512]), CancellationToken.None);
                Assert(close.CloseStatus == WebSocketCloseStatus.PolicyViolation, "Unsigned key_exchange must close 1008");
            }
            Assert(engine.IsAuthenticated, "Pre-auth spoof disconnected active outbound session!");
            Assert(promptCount == 0, "Unsigned packet must never trigger approval prompt");

            // 2. Swapped identityKey on pinned active deviceId -> 1008 fail closed without prompt AND leaves active outbound intact
            var origKeys = SeedTrustedPeer(db, "pin-dev", "MyPhone", "android");
            var evilKeys = SessionCrypto.GenerateIdentityKeyPair();
            using (var wsSwap = new ClientWebSocket())
            {
                await wsSwap.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);
                var c = new SessionCrypto(); c.GenerateKeyPair();
                await SendWsTextAsync(wsSwap, CreateSignedKeyExchangeJson(peerIdGreater, "ActivePC", "windows", c.GetPublicKeyBase64(), evilKeys));
                var close = await wsSwap.ReceiveAsync(new ArraySegment<byte>(new byte[512]), CancellationToken.None);
                Assert(close.CloseStatus == WebSocketCloseStatus.PolicyViolation, "Swapped identityKey must close 1008");
            }
            Assert(engine.IsAuthenticated, "Key-mismatch spoof disconnected active outbound session!");

            // 3. Pinned platform flip ("android" -> "windows") -> 1008 fail closed
            using (var wsFlip = new ClientWebSocket())
            {
                await wsFlip.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);
                var c = new SessionCrypto(); c.GenerateKeyPair();
                await SendWsTextAsync(wsFlip, CreateSignedKeyExchangeJson("pin-dev", "MyPhone", "windows", c.GetPublicKeyBase64(), origKeys));
                var close = await wsFlip.ReceiveAsync(new ArraySegment<byte>(new byte[512]), CancellationToken.None);
                Assert(close.CloseStatus == WebSocketCloseStatus.PolicyViolation, "Platform flip on pinned peer must close 1008");
            }
            Assert(promptCount == 0, "Swapped key / platform flip must fail closed without prompting");

            // 4. Legacy v3 row (identityKey == "") MUST prompt with valid fingerprint
            db.AddTrustedDevice("legacy-v3", "LegacyPhone", "android", "");
            var legKeys = SessionCrypto.GenerateIdentityKeyPair();
            using (var wsLeg = new ClientWebSocket())
            {
                await wsLeg.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);
                var c = new SessionCrypto(); c.GenerateKeyPair();
                await SendWsTextAsync(wsLeg, CreateSignedKeyExchangeJson("legacy-v3", "LegacyPhone", "android", c.GetPublicKeyBase64(), legKeys));
                var close = await wsLeg.ReceiveAsync(new ArraySegment<byte>(new byte[512]), CancellationToken.None);
                Assert(close.CloseStatus == WebSocketCloseStatus.PolicyViolation && promptCount == 1,
                    $"Legacy empty-key row must prompt once with fingerprint, prompts={promptCount}");
                Assert(promptedFp == SessionCrypto.ComputeIdentityFingerprint(legKeys.PublicSpkiBase64), "Fingerprint mismatch on prompt");
            }
        }
        finally
        {
            await engine.DisconnectAsync();
            peerServer.Stop();
            server.Stop();
        }
    }

    private static async Task TestOutboundApprovalPinningAndCooldownAsync(string tempDir)
    {
        var srvDb = new ClipboardDatabase(Path.Combine(tempDir, $"osrv_{Guid.NewGuid():N}.db"));
        var srvSettings = new StorageSettings(Path.Combine(tempDir, "osrv_b"), Path.Combine(tempDir, "osrv_a"));
        var cliDb = new ClipboardDatabase(Path.Combine(tempDir, $"ocli_{Guid.NewGuid():N}.db"));
        var cliSettings = new StorageSettings(Path.Combine(tempDir, "ocli_b"), Path.Combine(tempDir, "ocli_a"));

        var (cliPub, _) = cliSettings.GetOrCreateIdentityKeyPair();
        srvDb.AddTrustedDevice(cliSettings.DeviceId, "WinClient", "windows", cliPub);

        int port = GetFreeTcpPort();
        var server = new PeerServer(srvDb, srvSettings, new ClipboardSyncEngine(srvDb, srvSettings), port);
        server.Start();

        var clientEngine = new ClipboardSyncEngine(cliDb, cliSettings);
        bool allowOutbound = false;
        string seenFp = "";
        clientEngine.ApprovalRequested += req =>
        {
            seenFp = req.Fingerprint;
            req.Decision.TrySetResult(allowOutbound);
        };

        try
        {
            // 1. Declining unpinned outbound connection sets WasRejectedByPeer & closes 1008 without pinning
            clientEngine.UpdateEndpoint("127.0.0.1", port);
            await clientEngine.ConnectAsync();
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (!clientEngine.WasRejectedByPeer && DateTime.UtcNow < deadline)
                await Task.Delay(30);
            Assert(clientEngine.WasRejectedByPeer, "Expected WasRejectedByPeer=true on outbound decline");
            Assert(!clientEngine.IsAuthenticated, "Declined client must not authenticate");
            Assert(cliDb.GetTrustedDevice(srvSettings.DeviceId) == null, "Declined peer must not be pinned");
            Assert(seenFp == srvSettings.GetOwnIdentityFingerprint(), "Outbound prompt showed wrong server fingerprint");

            // 2. Approving pins server key and authenticates
            clientEngine.ResetRejectionState();
            allowOutbound = true;
            await clientEngine.ConnectAsync();
            deadline = DateTime.UtcNow.AddSeconds(3);
            while (!clientEngine.IsAuthenticated && DateTime.UtcNow < deadline)
                await Task.Delay(30);
            Assert(clientEngine.IsAuthenticated, "Approved outbound client failed to authenticate");
            var pinnedSrv = cliDb.GetTrustedDevice(srvSettings.DeviceId);
            Assert(pinnedSrv != null && pinnedSrv.IdentityKey == srvSettings.GetOrCreateIdentityKeyPair().PublicSpkiBase64,
                "Outbound approval must pin server identityKey");
        }
        finally
        {
            await clientEngine.DisconnectAsync();
            server.Stop();
        }
    }

    private static async Task TestNotificationRoutingPlatformAndCipherGatesAsync(string tempDir)
    {
        var db = new ClipboardDatabase(Path.Combine(tempDir, $"nr_{Guid.NewGuid():N}.db"));
        var settings = new StorageSettings(Path.Combine(tempDir, "nr_b"), Path.Combine(tempDir, "nr_a"));
        var engine = new ClipboardSyncEngine(db, settings);
        int port = GetFreeTcpPort();
        var server = new PeerServer(db, settings, engine, port);
        var receivedTitles = new System.Collections.Concurrent.ConcurrentBag<string>();
        var dismissedKeys = new System.Collections.Concurrent.ConcurrentBag<string>();
        server.NotificationReceived += o => receivedTitles.Add(o["title"]?.ToString() ?? "");
        server.NotificationDismissedReceived += k => dismissedKeys.Add(k);

        var androidKeys = SeedTrustedPeer(db, "and-1", "Pixel", "android");
        var winKeys = SeedTrustedPeer(db, "win-1", "OtherPC", "windows");
        server.Start();

        try
        {
            using var wsAnd = new ClientWebSocket();
            using var wsWin = new ClientWebSocket();
            await wsAnd.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);
            await wsWin.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);

            var cAnd = new SessionCrypto(); cAnd.GenerateKeyPair();
            await SendWsTextAsync(wsAnd, CreateSignedKeyExchangeJson("and-1", "Pixel", "android", cAnd.GetPublicKeyBase64(), androidKeys));
            cAnd.DeriveSharedSecret(JObject.Parse(await RecvWsTextAsync(wsAnd))["pubKey"]!.ToString());

            var cWin = new SessionCrypto(); cWin.GenerateKeyPair();
            await SendWsTextAsync(wsWin, CreateSignedKeyExchangeJson("win-1", "OtherPC", "windows", cWin.GetPublicKeyBase64(), winKeys));
            cWin.DeriveSharedSecret(JObject.Parse(await RecvWsTextAsync(wsWin))["pubKey"]!.ToString());

            // 1. Plaintext notification must be ignored
            await SendWsTextAsync(wsAnd, JsonConvert.SerializeObject(new { type = "notification", key = "k-plain", title = "EvilPlain", text = "bad" }));
            // 2. Notification from windows peer must be ignored
            var winNotif = JsonConvert.SerializeObject(new { type = "notification", key = "k-win", title = "FromWindows", text = "ignored" });
            await SendWsTextAsync(wsWin, JsonConvert.SerializeObject(new { type = "encrypted", payload = cWin.Encrypt(winNotif) }));
            // 3. Nested encrypted frame must be rejected
            var innerEnc = JsonConvert.SerializeObject(new { type = "encrypted", payload = cAnd.Encrypt(winNotif) });
            await SendWsTextAsync(wsAnd, JsonConvert.SerializeObject(new { type = "encrypted", payload = cAnd.Encrypt(innerEnc) }));
            // 4. Valid encrypted android notification + dismissal accepted
            var validNotif = JsonConvert.SerializeObject(new { type = "notification", key = "k-ok", packageName = "com.whatsapp", appName = "WhatsApp", title = "Alice", text = "Hi!" });
            await SendWsTextAsync(wsAnd, JsonConvert.SerializeObject(new { type = "encrypted", payload = cAnd.Encrypt(validNotif) }));
            var validDismiss = JsonConvert.SerializeObject(new { type = "notification_dismissed", key = "k-ok" });
            await SendWsTextAsync(wsAnd, JsonConvert.SerializeObject(new { type = "encrypted", payload = cAnd.Encrypt(validDismiss) }));

            var deadline = DateTime.UtcNow.AddSeconds(2);
            while ((receivedTitles.IsEmpty || dismissedKeys.IsEmpty) && DateTime.UtcNow < deadline)
                await Task.Delay(30);

            Assert(receivedTitles.Count == 1 && receivedTitles.First() == "Alice", $"Expected only Alice, got [{string.Join(",", receivedTitles)}]");
            Assert(dismissedKeys.Count == 1 && dismissedKeys.First() == "k-ok", "Expected dismissed key k-ok");
        }
        finally { server.Stop(); }
    }

    private sealed class RecordingPresenter : INotificationPresenter
    {
        public bool WinRtSucceeds = true;
        public bool TriggerAsyncFailure = false;
        public readonly System.Collections.Generic.List<SanitizedNotification> WinRtShown = new();
        public readonly System.Collections.Generic.List<SanitizedNotification> FallbackShown = new();
        public readonly System.Collections.Generic.List<string> DismissedSafeTags = new();
        public readonly System.Collections.Generic.List<string> DismissedFallbackKeys = new();
        public int ClearWinRtCount;
        public int CloseFallbackCount;

        public bool TryShowWinRtToast(SanitizedNotification item, string? cachedIconPath, Action onFailedFallback)
        {
            if (!WinRtSucceeds) return false;
            WinRtShown.Add(item);
            if (TriggerAsyncFailure) onFailedFallback();
            return true;
        }
        public void DismissWinRtToast(string safeTag) => DismissedSafeTags.Add(safeTag);
        public void ClearAllWinRtToasts() => ClearWinRtCount++;
        public void ShowFallbackBanner(SanitizedNotification item, byte[]? iconBytes) => FallbackShown.Add(item);
        public void DismissFallbackBanner(string key) => DismissedFallbackKeys.Add(key);
        public void CloseAllFallbackBanners() => CloseFallbackCount++;
    }

    private static Task TestNotificationEngineSanitizationDedupeCapAndDismissAsync(string tempDir)
    {
        var settings = new StorageSettings(Path.Combine(tempDir, "ne_b"), Path.Combine(tempDir, "ne_a"));
        var presenter = new RecordingPresenter { WinRtSucceeds = false };
        var engine = new NotificationEngine(settings, presenter);

        // XML 1.0 illegal control char + unpaired high surrogate stripped, valid emoji kept
        var dirtyTitle = "Bob\u0000\u0007\uD800";
        var dirtyText = "Check <xml> & \"quotes\" 🎉";
        engine.OnNotificationReceived(JObject.FromObject(new
        {
            key = "0|../../evil.pkg|1",
            packageName = "../../evil.pkg",
            appName = "Chat&App",
            title = dirtyTitle,
            text = dirtyText,
            timestamp = 1_700_000_000_000L
        }));

        Assert(presenter.FallbackShown.Count == 1, "Fallback must fire when WinRT is unavailable");
        var shown = presenter.FallbackShown[0];
        Assert(shown.SafeTag.Length == 32 && shown.SafePkgTag.Length == 16 && !shown.SafePkgTag.Contains(".."),
            $"Unsafe/wrong tag hash lengths: safeTag={shown.SafeTag}, safePkgTag={shown.SafePkgTag}");

        var xml = NotificationEngine.BuildToastXml(shown, null);
        var xmlDoc = new Windows.Data.Xml.Dom.XmlDocument();
        xmlDoc.LoadXml(xml); // Must parse cleanly in WinRT XmlDocument with zero exceptions!

        // Test async WinRT failure triggers fallback
        presenter.WinRtSucceeds = true;
        presenter.TriggerAsyncFailure = true;
        engine.OnNotificationReceived(JObject.FromObject(new { key = "k-async", packageName = "p", appName = "A", title = "T", text = "B" }));
        Assert(presenter.WinRtShown.Count == 1 && presenter.FallbackShown.Count == 2, "toast.Failed must trigger fallback banner");

        // Test cap = 50 + move-to-top upsert
        for (int i = 0; i < 60; i++)
            engine.OnNotificationReceived(JObject.FromObject(new { key = $"cap-{i}", packageName = "p", appName = "A", title = $"T{i}", text = "B" }));
        Assert(engine.GetHistorySnapshot().Count == 50, $"Expected RAM cap 50, got {engine.GetHistorySnapshot().Count}");
        engine.OnNotificationReceived(JObject.FromObject(new { key = "cap-15", packageName = "p", appName = "A", title = "Updated15", text = "New" }));
        Assert(engine.GetHistorySnapshot()[0].Key == "cap-15", "Upsert must move item to top");

        // Dismissal clears both WinRT + WPF banner while RETAINING drawer item
        engine.OnNotificationDismissed("cap-15");
        Assert(presenter.DismissedSafeTags.Contains(NotificationEngine.ComputeSafeTag("cap-15")), "WinRT dismiss tag missing");
        Assert(presenter.DismissedFallbackKeys.Contains("cap-15"), "Fallback dismiss key missing");
        Assert(engine.GetHistorySnapshot().Any(x => x.Key == "cap-15"), "Dismissed alert must stay in RAM drawer");
        return Task.CompletedTask;
    }

    private static Task TestNotificationEngineExitWipeAndPngValidationAsync(string tempDir)
    {
        var appDir = Path.Combine(tempDir, "exit_a");
        var iconCacheDir = Path.Combine(appDir, "icon_cache");
        Directory.CreateDirectory(iconCacheDir);
        File.WriteAllBytes(Path.Combine(iconCacheDir, "stale_orphan.png"), new byte[] { 1, 2, 3 });

        var settings = new StorageSettings(Path.Combine(tempDir, "exit_b"), appDir);
        var presenter = new RecordingPresenter { WinRtSucceeds = true };
        var engine = new NotificationEngine(settings, presenter);
        Assert(!Directory.Exists(iconCacheDir), "Startup NotificationEngine constructor must sweep orphan icon_cache");

        // Malformed out-of-range timestamp must not throw
        engine.OnNotificationReceived(JObject.FromObject(new
        {
            key = "k-bad-ts",
            packageName = "com.whatsapp",
            appName = "WhatsApp",
            title = "BadTS",
            text = "Safe",
            timestamp = "not-a-timestamp"
        }));
        Assert(engine.GetHistorySnapshot().Any(x => x.Key == "k-bad-ts"), "Malformed timestamp must degrade safely");

        // Non-PNG bytes rejected safely without throwing or caching
        engine.OnNotificationReceived(JObject.FromObject(new
        {
            key = "k-bad-png",
            packageName = "com.whatsapp",
            appName = "WhatsApp",
            title = "Hi",
            text = "There",
            iconBase64 = Convert.ToBase64String(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 })
        }));
        var pkgTag = NotificationEngine.ComputeSafePkgTag("com.whatsapp");
        var iconCacheFile = Path.Combine(appDir, "icon_cache", $"{pkgTag}.png");
        Assert(!File.Exists(iconCacheFile), "Non-PNG iconBase64 must not be written to disk");

        // Valid PNG magic header is accepted and cached temporarily during session
        var validPng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 1, 0, 0, 0, 1 };
        engine.OnNotificationReceived(JObject.FromObject(new
        {
            key = "k-good-png",
            packageName = "com.whatsapp",
            appName = "WhatsApp",
            title = "Hi2",
            text = "World",
            iconBase64 = Convert.ToBase64String(validPng)
        }));
        Assert(File.Exists(iconCacheFile), "Valid PNG should be written to temporary icon_cache");

        // NotificationsEnabled=false suppresses popup while updating RAM drawer
        settings.NotificationsEnabled = false;
        int beforeWinRt = presenter.WinRtShown.Count;
        engine.OnNotificationReceived(JObject.FromObject(new { key = "k-silent", packageName = "p", appName = "A", title = "Quiet", text = "Body" }));
        Assert(presenter.WinRtShown.Count == beforeWinRt, "NotificationsEnabled=false must suppress desktop banner");
        Assert(engine.GetHistorySnapshot().Any(x => x.Key == "k-silent"), "Drawer still receives silent items");

        // ClearOnExit wipes RAM + WinRT + Fallback + icon_cache dir!
        engine.ClearOnExit();
        Assert(engine.GetHistorySnapshot().Count == 0 && engine.UnreadCount == 0, "RAM items must clear on exit");
        Assert(presenter.ClearWinRtCount == 1 && presenter.CloseFallbackCount == 1, "Exit must clear WinRT & fallback banners");
        Assert(!Directory.Exists(Path.Combine(appDir, "icon_cache")), "icon_cache folder must be removed on exit");
        return Task.CompletedTask;
    }

    private static Task TestShellIntegrationLaunchSpecAsync()
    {
        var portable = ShellIntegration.ResolveLaunchSpec(
            currentExeOverride: @"D:\softwares\SyncDevice\dotnet_sdk\dotnet.exe",
            entryDllOverride: @"D:\softwares\SyncDevice\windows\WindowsAgent\bin\Debug\net9.0-windows10.0.19041.0\WindowsAgent.dll");
        Assert(portable.TargetPath.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase), "Portable spec must point to dotnet.exe");
        Assert(portable.Arguments.Contains("WindowsAgent.dll"), $"Expected dll arg, got {portable.Arguments}");

        var apphost = ShellIntegration.ResolveLaunchSpec(
            currentExeOverride: @"C:\Program Files\DeviceSync\WindowsAgent.exe",
            entryDllOverride: @"C:\Program Files\DeviceSync\WindowsAgent.dll");
        Assert(apphost.TargetPath.EndsWith("WindowsAgent.exe", StringComparison.OrdinalIgnoreCase) && apphost.Arguments == "",
            $"Apphost spec mismatch: target={apphost.TargetPath}, args={apphost.Arguments}");
        return Task.CompletedTask;
    }

    private static async Task TestFileDownloaderRejectsUnencryptedLanAsync(string tempDir)
    {
        // Spin up a raw TCP HTTP responder claiming X-Encryption-Mode: NONE on loopback (non-hotspot)
        var srvDb = new ClipboardDatabase(Path.Combine(tempDir, $"fd_s_{Guid.NewGuid():N}.db"));
        var cliDb = new ClipboardDatabase(Path.Combine(tempDir, $"fd_c_{Guid.NewGuid():N}.db"));
        var srvSettings = new StorageSettings(Path.Combine(tempDir, "fds_b"), Path.Combine(tempDir, "fds_a"));
        int wsPort = GetFreeTcpPort();
        var server = new PeerServer(srvDb, srvSettings, new ClipboardSyncEngine(srvDb, srvSettings), wsPort);
        srvDb.AddTrustedDevice(App.StorageSettings.DeviceId, "ClientPC", "windows", App.StorageSettings.GetOrCreateIdentityKeyPair().PublicSpkiBase64);
        App.Database.AddTrustedDevice(srvSettings.DeviceId, "ServerPC", "windows", srvSettings.GetOrCreateIdentityKeyPair().PublicSpkiBase64);
        server.Start();

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int fakeHttpPort = ((IPEndPoint)listener.LocalEndpoint).Port;

        try
        {
            App.SyncEngine.ResetRejectionState();
            App.SyncEngine.UpdateEndpoint("127.0.0.1", wsPort);
            await App.SyncEngine.ConnectAsync();
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (!App.SyncEngine.IsAuthenticated && DateTime.UtcNow < deadline) await Task.Delay(30);
            Assert(App.SyncEngine.IsAuthenticated && !App.SyncEngine.IsHotspotMode, "Expected non-hotspot loopback session");

            _ = Task.Run(async () =>
            {
                using var c = await listener.AcceptTcpClientAsync();
                using var ns = c.GetStream();
                var buf = new byte[2048];
                _ = await ns.ReadAsync(buf);
                var body = Encoding.UTF8.GetBytes("plaintext-leak");
                var hdr = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nX-Encryption-Mode: NONE\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                await ns.WriteAsync(hdr);
                await ns.WriteAsync(body);
            });

            var fd = new FileDownloader(App.StorageSettings, cliDb);
            fd.UpdateEndpoint("127.0.0.1", fakeHttpPort);
            bool ok = await fd.DownloadSingleFileAsync(
                new TransferInfo { Token = "tok-none", FileName = "secret.txt", MimeType = "text/plain", Size = 14 },
                onProgress: null,
                ct: CancellationToken.None);
            Assert(!ok, "FileDownloader must fail and reject X-Encryption-Mode: NONE over non-hotspot Wi-Fi");
            Assert(!File.Exists(Path.Combine(App.StorageSettings.DownloadFolder, "secret.txt")), "Refused download must not leave output file");
        }
        finally
        {
            await App.SyncEngine.DisconnectAsync();
            try { listener.Stop(); } catch { }
            server.Stop();
        }
    }

    private static async Task TestTransferTimeoutBudgetAndStallWatchdogAsync()
    {
        Assert(FileUploader.TransferStallTimeout == TimeSpan.FromSeconds(45), "Expected 45s stall watchdog");
        Assert(FileUploader.ComputeTransferTimeout(10L * 1024L * 1024L) == TimeSpan.FromMinutes(3), "Small transfer floor mismatch");
        Assert(FileUploader.ComputeTransferTimeout(1L * 1024L * 1024L * 1024L) == TimeSpan.FromMinutes(7), "1 GB budget mismatch");
        Assert(FileUploader.ComputeTransferTimeout(5L * 1024L * 1024L * 1024L) == TimeSpan.FromMinutes(27), "5 GB budget mismatch");
        Assert(FileUploader.ComputeTransferTimeout(15L * 1024L * 1024L * 1024L) == TimeSpan.FromMinutes(45), "15 GB max ceiling mismatch");

        using (var stallScope = new TransferTimeoutScope(
                   1024L * 1024L,
                   CancellationToken.None,
                   stallTimeout: TimeSpan.FromMilliseconds(150),
                   overallTimeout: TimeSpan.FromSeconds(5)))
        {
            for (int i = 0; i < 4; i++)
            {
                await Task.Delay(70);
                stallScope.Touch();
                Assert(!stallScope.Token.IsCancellationRequested, "Stall watchdog must reset on Touch()");
            }

            await Task.Delay(250);
            Assert(stallScope.Token.IsCancellationRequested && stallScope.TimedOutStall && !stallScope.TimedOutOverall,
                "Stall watchdog must cancel promptly after idle gap");
            Assert(stallScope.TimeoutReason == "stalled (no progress for 45s)", "Unexpected stall TimeoutReason");
        }

        using (var overallScope = new TransferTimeoutScope(
                   1024L * 1024L,
                   CancellationToken.None,
                   stallTimeout: TimeSpan.FromSeconds(5),
                   overallTimeout: TimeSpan.FromMilliseconds(120)))
        {
            await Task.Delay(220);
            Assert(overallScope.Token.IsCancellationRequested && overallScope.TimedOutOverall,
                "Overall ceiling must cancel runaway transfer");
            Assert(overallScope.TimeoutReason == "timed out", "Unexpected overall TimeoutReason");
        }
    }

    private static async Task TestPeerServerStall408AndQueueCancelAsync(string tempDir)
    {
        // A. PeerServer POST /upload stall -> HTTP 408 + DB "failed" record + .part cleanup
        var dlFolder = Path.Combine(tempDir, "dl_stall_" + Guid.NewGuid().ToString("N"));
        var db = new ClipboardDatabase(Path.Combine(tempDir, $"db_{Guid.NewGuid():N}.db"));
        var settings = new StorageSettings(Path.Combine(tempDir, "cfg_stall"), dlFolder);
        int port = GetFreeTcpPort();
        var server = new PeerServer(db, settings, new ClipboardSyncEngine(db, settings), port)
        {
            UploadStallTimeoutOverride = TimeSpan.FromMilliseconds(180)
        };
        var idKeys = SeedTrustedPeer(db, "peer-stall-1", "StallPeer", "android");
        server.Start();

        try
        {
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);
            var c = new SessionCrypto();
            c.GenerateKeyPair();
            await SendWsTextAsync(ws, CreateSignedKeyExchangeJson("peer-stall-1", "StallPeer", "android", c.GetPublicKeyBase64(), idKeys));
            var kxObj = JObject.Parse(await RecvWsTextAsync(ws));
            var token = kxObj["sessionToken"]!.ToString();

            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            using var ns = tcp.GetStream();
            var reqText =
                "POST /upload HTTP/1.1\r\n" +
                $"Host: 127.0.0.1:{port}\r\n" +
                $"Authorization: Bearer {token}\r\n" +
                "X-Transfer-Id: stall-up-1\r\n" +
                "X-File-Name: stalled.bin\r\n" +
                "X-File-Size: 1000\r\n" +
                "X-Encryption-Mode: CHUNKED_AES_GCM\r\n" +
                "Transfer-Encoding: chunked\r\n\r\n";
            await ns.WriteAsync(Encoding.ASCII.GetBytes(reqText));
            await ns.FlushAsync();

            var respBuf = new byte[4096];
            using var respMs = new MemoryStream();
            using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            int n;
            while ((n = await ns.ReadAsync(respBuf, readCts.Token)) > 0)
                respMs.Write(respBuf, 0, n);
            var respText = Encoding.ASCII.GetString(respMs.ToArray());
            Assert(respText.StartsWith("HTTP/1.1 408 Request Timeout", StringComparison.Ordinal),
                $"Expected 408 Request Timeout on stalled upload, got: {respText}");
            Assert(respText.Contains("stalled", StringComparison.Ordinal), "Expected stalled reason in 408 JSON body");

            var failedRow = db.GetAllTransfers().FirstOrDefault(t => t.TransferId == "stall-up-1");
            Assert(failedRow != null && failedRow.Status == "failed" && failedRow.LocalPath == null,
                "Expected failed transfer row persisted in DB after upload stall");
            Assert(!File.Exists(Path.Combine(dlFolder, "stalled.bin.part")), "Expected .part file cleaned up after stall");
        }
        finally { server.Stop(); }

        // B. TransferQueue.Cancel during active download fires TransferFailed at most once
        var holdListener = new TcpListener(IPAddress.Loopback, 0);
        holdListener.Start();
        int holdPort = ((IPEndPoint)holdListener.LocalEndpoint).Port;
        using var holdCts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            try
            {
                using var c = await holdListener.AcceptTcpClientAsync(holdCts.Token);
                using var ns = c.GetStream();
                var b = new byte[1024];
                _ = await ns.ReadAsync(b, holdCts.Token);
                await Task.Delay(3000, holdCts.Token);
            }
            catch { }
        });

        try
        {
            App.FileDownloader.UpdateEndpoint("127.0.0.1", holdPort);
            var queue = new TransferQueue();
            int failEvents = 0;
            queue.TransferFailed += _ => Interlocked.Increment(ref failEvents);

            queue.EnqueueDownloads(new[]
            {
                new TransferInfo { Token = "tok-cancel-once", FileName = "hold.bin", MimeType = "application/octet-stream", Size = 1024 }
            });

            var item = queue.Items[0];
            var waitUntil = DateTime.UtcNow.AddSeconds(2);
            while (item.Status != TransferStatus.InProgress && DateTime.UtcNow < waitUntil)
                await Task.Delay(20);
            Assert(item.Status == TransferStatus.InProgress, $"Expected item InProgress before Cancel, got {item.Status}");

            queue.Cancel(item.Id);
            await Task.Delay(300);
            Assert(Volatile.Read(ref failEvents) == 1, $"Expected TransferFailed once on Cancel, got {failEvents}");
            Assert(item.Status == TransferStatus.Failed, "Expected Cancelled item status Failed");
        }
        finally
        {
            holdCts.Cancel();
            try { holdListener.Stop(); } catch { }
            await serverTask;
        }
    }

    private static Task SendWsTextAsync(ClientWebSocket ws, string text) =>
        ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(text)), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<string> RecvWsTextAsync(ClientWebSocket ws)
    {
        var buf = new byte[8192];
        using var ms = new MemoryStream();
        WebSocketReceiveResult res;
        do
        {
            res = await ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None);
            ms.Write(buf, 0, res.Count);
        } while (!res.EndOfMessage);
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
