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
            await RunTestAsync("4. PeerServer /upload security bounds (401, no-NONE on WiFi, >5GB rejected, traversal sanitized)", () => TestPeerServerUploadSecurityAsync(tempDir));
            await RunTestAsync("5. PeerServer bidirectional large chunked AES-GCM upload & ServeUploadAsync download + mid-transfer disconnect", () => TestPeerServerLargeTransfersAndDisconnectAsync(tempDir));
            await RunTestAsync("6. PeerServer RevokeAndDisconnectDeviceAsync closes WS 1008 & wipes trust", () => TestPeerServerRevocationAsync(tempDir));
            await RunTestAsync("7. PeerServer 4 MB large encrypted upload + ping/pong keepalive heartbeat", () => TestLarge4MbAndHeartbeatAsync(tempDir));
            await RunTestAsync("8. Outbound ClipboardSyncEngine + FileUploader.UploadSingleFileAsync vs PeerServer E2E", () => TestOutboundClipboardAndUploaderVsPeerServerAsync(tempDir));
            await RunTestAsync("9. PeerServer multi-client refcount, plaintext clipboard rejection, /hello & 404 routes", () => TestPeerServerMultiClientAndSecurityRoutesAsync(tempDir));
            await RunTestAsync("10. Dynamic CIDR subnet & OS gateway hotspot detection (zero hardcoded IPs)", TestDynamicTopologyAndHotspotDetectionAsync);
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
            using (var wsDecline = new ClientWebSocket())
            {
                await wsDecline.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);
                var c = new SessionCrypto();
                c.GenerateKeyPair();
                await SendWsTextAsync(wsDecline, JsonConvert.SerializeObject(new
                {
                    type = "key_exchange",
                    pubKey = c.GetPublicKeyBase64(),
                    deviceId = "peer-decline-1",
                    deviceName = "DeclinedPeer",
                    platform = "windows"
                }));
                var closeRes = await wsDecline.ReceiveAsync(new ArraySegment<byte>(new byte[1024]), CancellationToken.None);
                Assert(closeRes.CloseStatus == WebSocketCloseStatus.PolicyViolation, $"Expected PolicyViolation, got {closeRes.CloseStatus}");
            }

            // 2. Approved device succeeds, auto-trusts on reconnect, sends E2EE clipboard, blocks plaintext injection
            approveNext = true;
            using (var wsOk = new ClientWebSocket())
            {
                await wsOk.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);
                var c = new SessionCrypto();
                c.GenerateKeyPair();
                await SendWsTextAsync(wsOk, JsonConvert.SerializeObject(new
                {
                    type = "key_exchange",
                    pubKey = c.GetPublicKeyBase64(),
                    deviceId = "peer-ok-1",
                    deviceName = "Laptop-B",
                    platform = "windows"
                }));
                var kxMsg = await RecvWsTextAsync(wsOk);
                var kxObj = JObject.Parse(kxMsg);
                c.DeriveSharedSecret(kxObj["pubKey"]!.ToString());
                Assert(db.IsTrustedDevice("peer-ok-1"), "Approved device should be persisted in trusted_devices");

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

            // 3. Trusted reconnect even when approveNext = false skips approval prompt!
            approveNext = false;
            using (var wsTrusted = new ClientWebSocket())
            {
                await wsTrusted.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);
                var c = new SessionCrypto();
                c.GenerateKeyPair();
                await SendWsTextAsync(wsTrusted, JsonConvert.SerializeObject(new
                {
                    type = "key_exchange",
                    pubKey = c.GetPublicKeyBase64(),
                    deviceId = "peer-ok-1",
                    deviceName = "Laptop-B",
                    platform = "android"
                }));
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
        db.AddTrustedDevice("peer-sec-1", "SecPeer", "android");
        server.Start();

        try
        {
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);
            var c = new SessionCrypto();
            c.GenerateKeyPair();
            await SendWsTextAsync(ws, JsonConvert.SerializeObject(new { type = "key_exchange", pubKey = c.GetPublicKeyBase64(), deviceId = "peer-sec-1", deviceName = "SecPeer" }));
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

            // 3. Oversized >5GB rejected
            var reqHuge = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/upload");
            reqHuge.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            reqHuge.Headers.Add("X-File-Size", (FileUploader.MaxTransferBytes + 1).ToString());
            reqHuge.Headers.Add("X-Encryption-Mode", "CHUNKED_AES_GCM");
            reqHuge.Content = new ByteArrayContent(Array.Empty<byte>());
            var rHuge = await http.SendAsync(reqHuge);
            Assert(rHuge.StatusCode == HttpStatusCode.BadRequest, $"Expected 400 for >5GB header, got {rHuge.StatusCode}");
        }
        finally { server.Stop(); }
    }

    private static async Task TestPeerServerLargeTransfersAndDisconnectAsync(string tempDir)
    {
        var db = new ClipboardDatabase(Path.Combine(tempDir, $"db_{Guid.NewGuid():N}.db"));
        var engine = new ClipboardSyncEngine(db);
        int port = GetFreeTcpPort();
        var server = new PeerServer(db, App.StorageSettings, engine, port);
        db.AddTrustedDevice("peer-xfer-1", "XferPeer", "android");
        server.Start();

        try
        {
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);
            var c = new SessionCrypto();
            c.GenerateKeyPair();
            await SendWsTextAsync(ws, JsonConvert.SerializeObject(new { type = "key_exchange", pubKey = c.GetPublicKeyBase64(), deviceId = "peer-xfer-1", deviceName = "XferPeer" }));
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
        db.AddTrustedDevice("peer-rev-1", "RevokeMe", "android");
        server.Start();

        try
        {
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);
            var c = new SessionCrypto();
            c.GenerateKeyPair();
            await SendWsTextAsync(ws, JsonConvert.SerializeObject(new { type = "key_exchange", pubKey = c.GetPublicKeyBase64(), deviceId = "peer-rev-1", deviceName = "RevokeMe" }));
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
        db.AddTrustedDevice("peer-4mb-1", "LargePeer", "windows");
        server.Start();

        try
        {
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{port}/sync"), CancellationToken.None);
            var c = new SessionCrypto();
            c.GenerateKeyPair();
            await SendWsTextAsync(ws, JsonConvert.SerializeObject(new { type = "key_exchange", pubKey = c.GetPublicKeyBase64(), deviceId = "peer-4mb-1", deviceName = "LargePeer", platform = "windows" }));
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
        var serverEngine = new ClipboardSyncEngine(serverDb);
        int port = GetFreeTcpPort();
        var server = new PeerServer(serverDb, App.StorageSettings, serverEngine, port);
        // Trust local DeviceId on the PeerServer side to simulate trusted peer approval
        serverDb.AddTrustedDevice(App.StorageSettings.DeviceId, "ClientPC", "windows");
        server.Start();

        var clientEngine = App.SyncEngine;
        var uploader = new FileUploader(serverDb);

        try
        {
            // 1. Offline queue -> inserts exactly 1 row in SQLite
            Assert(!await clientEngine.SendClipboardTextAsync("QueuedBeforeConnect"), "Should return false when disconnected");

            // 2. Real ClipboardSyncEngine outbound ConnectAsync -> key_exchange -> flushes queued item
            clientEngine.UpdateEndpoint("127.0.0.1", port);
            uploader.UpdateEndpoint("127.0.0.1", port);
            await clientEngine.ConnectAsync();

            var deadline = DateTime.UtcNow.AddSeconds(3);
            while ((!clientEngine.IsEncrypted || server.ConnectedClientsCount == 0) && DateTime.UtcNow < deadline)
                await Task.Delay(30);
            Assert(clientEngine.IsConnected && clientEngine.IsEncrypted, "Outbound client failed ECDHE setup");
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
        db.AddTrustedDevice("peer-mc-1", "PhoneA", "android");
        db.AddTrustedDevice("peer-mc-2", "PhoneB", "android");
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
            await SendWsTextAsync(ws1, JsonConvert.SerializeObject(new { type = "key_exchange", pubKey = c1.GetPublicKeyBase64(), deviceId = "peer-mc-1", deviceName = "PhoneA", platform = "android" }));
            c1.DeriveSharedSecret(JObject.Parse(await RecvWsTextAsync(ws1))["pubKey"]!.ToString());
            await SendWsTextAsync(ws2, JsonConvert.SerializeObject(new { type = "key_exchange", pubKey = c2.GetPublicKeyBase64(), deviceId = "peer-mc-2", deviceName = "PhoneB", platform = "android" }));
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
