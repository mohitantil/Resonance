using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using E2EHarness.Context;
using E2EHarness.Crypto;
using E2EHarness.Mocks;
using E2EHarness.Models;
using E2EHarness.Reporting;

namespace E2EHarness.Suites;

public sealed class HarnessSanitySuite : ITestSuite
{
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public string TierName => "SelfTest";
    public int Order => 0;

    public async Task<IReadOnlyList<TestCheckResult>> RunAsync(
        HarnessOptions options,
        RepoVerificationContext repoContext,
        CancellationToken ct)
    {
        var results = new List<TestCheckResult>();

        results.Add(CheckRunner.Run("SANITY-01", TierName, "Harness",
            "ECDSA P-256 C2S/S2C transcript sign, verify, and tamper detection",
            TestScope.HarnessPure, options, () =>
            {
                using var idKey = new SyncWireCrypto.IdentityKeyPair();
                var nonce = SyncWireCrypto.GenerateNonceBase64();
                var transcript = SyncWireCrypto.BuildC2STranscript("dev-1", "ephem-pub", idKey.PublicKeySpkiBase64, nonce);
                var sig = idKey.SignData(transcript);

                CheckRunner.AssertTrue(SyncWireCrypto.VerifySignature(idKey.PublicKeySpkiBase64, transcript, sig),
                    "Valid C2S signature failed verification");
                CheckRunner.AssertTrue(!SyncWireCrypto.VerifySignature(idKey.PublicKeySpkiBase64, transcript + "|tamper", sig),
                    "Tampered transcript unexpectedly verified");

                var s2c = SyncWireCrypto.BuildS2CTranscript("srv-1", "srv-eph", "cli-eph", idKey.PublicKeySpkiBase64, nonce, "srvNonce", "SHARED_WIFI_LAN");
                var s2cSig = idKey.SignData(s2c);
                CheckRunner.AssertTrue(SyncWireCrypto.VerifySignature(idKey.PublicKeySpkiBase64, s2c, s2cSig),
                    "Valid S2C signature failed verification");

                return "C2S/S2C ECDSA P-256 signatures verified and tampered transcript rejected";
            }));

        results.Add(CheckRunner.Run("SANITY-02", TierName, "Harness",
            "ECDHE P-256 key derivation parity and 6-digit SAS determinism",
            TestScope.HarnessPure, options, () =>
            {
                using var aliceId = new SyncWireCrypto.IdentityKeyPair();
                using var bobId = new SyncWireCrypto.IdentityKeyPair();
                using var alice = new SyncWireCrypto.SyncWireSessionCrypto();
                using var bob = new SyncWireCrypto.SyncWireSessionCrypto();

                alice.GenerateKeyPair();
                bob.GenerateKeyPair();

                var secretA = alice.DeriveSharedSecret(bob.GetPublicKeyBase64());
                var secretB = bob.DeriveSharedSecret(alice.GetPublicKeyBase64());
                CheckRunner.AssertTrue(secretA.SequenceEqual(secretB), "ECDHE shared secrets did not match");

                var sasA = SyncWireCrypto.ComputeSasCode(
                    alice.GetPublicKeyBase64(), bob.GetPublicKeyBase64(),
                    aliceId.PublicKeySpkiBase64, bobId.PublicKeySpkiBase64);
                var sasB = SyncWireCrypto.ComputeSasCode(
                    alice.GetPublicKeyBase64(), bob.GetPublicKeyBase64(),
                    aliceId.PublicKeySpkiBase64, bobId.PublicKeySpkiBase64);
                CheckRunner.AssertEqual(6, sasA.Length, "SAS must be 6 digits");
                CheckRunner.AssertTrue(sasA.All(char.IsDigit), "SAS must be numeric");
                CheckRunner.AssertEqual(sasA, sasB, "SAS mismatch between peers");

                return $"Derived 32-byte shared secret and matched SAS={sasA}";
            }));

        results.Add(CheckRunner.Run("SANITY-03", TierName, "Harness",
            "AES-256-GCM string payload encrypt/decrypt and tag tamper detection",
            TestScope.HarnessPure, options, () =>
            {
                using var alice = new SyncWireCrypto.SyncWireSessionCrypto();
                using var bob = new SyncWireCrypto.SyncWireSessionCrypto();
                alice.GenerateKeyPair();
                bob.GenerateKeyPair();
                alice.DeriveSharedSecret(bob.GetPublicKeyBase64());
                bob.DeriveSharedSecret(alice.GetPublicKeyBase64());

                const string original = "DeviceSync UTF-8 payload: alpha-beta-gamma-12345";
                var encrypted = alice.EncryptString(original);
                var decrypted = bob.DecryptString(encrypted);
                CheckRunner.AssertEqual(original, decrypted, "AES-GCM decrypted string mismatch");

                var parts = encrypted.Split(':');
                var tamperedBytes = Convert.FromBase64String(parts[1]);
                tamperedBytes[0] ^= 0xFF;
                var tampered = $"{parts[0]}:{Convert.ToBase64String(tamperedBytes)}";
                bool threw = false;
                try { _ = bob.DecryptString(tampered); }
                catch (CryptographicException) { threw = true; }
                CheckRunner.AssertTrue(threw, "Tampered GCM ciphertext must throw CryptographicException");

                return "AES-256-GCM string round-trip passed and tampered tag rejected";
            }));

        results.Add(await CheckRunner.RunAsync("SANITY-04", TierName, "Harness",
            "64 KB chunked AES-256-GCM stream round-trip across multi-chunk boundary",
            TestScope.HarnessPure, options, async () =>
            {
                using var alice = new SyncWireCrypto.SyncWireSessionCrypto();
                using var bob = new SyncWireCrypto.SyncWireSessionCrypto();
                alice.GenerateKeyPair();
                bob.GenerateKeyPair();
                alice.DeriveSharedSecret(bob.GetPublicKeyBase64());
                bob.DeriveSharedSecret(alice.GetPublicKeyBase64());

                var plainData = RandomNumberGenerator.GetBytes(200 * 1024 + 317); // 3 full + 1 partial chunk
                using var plainIn = new MemoryStream(plainData);
                using var cipherStream = new MemoryStream();
                await alice.EncryptStreamChunkedAsync(plainIn, cipherStream, null, ct);

                cipherStream.Position = 0;
                using var plainOut = new MemoryStream();
                long decryptedLen = await bob.DecryptStreamChunkedAsync(cipherStream, plainOut, null, ct);
                CheckRunner.AssertEqual((long)plainData.Length, decryptedLen, "Decrypted stream byte count mismatch");
                CheckRunner.AssertTrue(plainData.SequenceEqual(plainOut.ToArray()), "Decrypted stream bytes differ from original");

                // Flip byte in encrypted payload and verify failure
                var corrupted = cipherStream.ToArray();
                corrupted[24] ^= 0x01;
                using var badIn = new MemoryStream(corrupted);
                using var badOut = new MemoryStream();
                bool threw = false;
                try { await bob.DecryptStreamChunkedAsync(badIn, badOut, null, ct); }
                catch (CryptographicException) { threw = true; }
                CheckRunner.AssertTrue(threw, "Corrupted chunked stream must fail GCM authentication");

                return $"Encrypted/decrypted {plainData.Length} bytes across 4 chunks + EOF tag; tamper rejected";
            }));

        results.Add(await CheckRunner.RunAsync("SANITY-05", TierName, "Harness",
            "LoopbackMockPeer WS v3.0 handshake, encrypted session_init, cleartext drop & 4403 spoof rejection",
            TestScope.HarnessPure, options, async () =>
            {
                await using var peer = new LoopbackMockPeer();
                await peer.StartAsync(ct);

                var clientDeviceId = Guid.NewGuid().ToString("D");
                using var clientIdKey = new SyncWireCrypto.IdentityKeyPair();
                using var clientCrypto = new SyncWireCrypto.SyncWireSessionCrypto();
                clientCrypto.GenerateKeyPair();
                var clientNonce = SyncWireCrypto.GenerateNonceBase64();
                var clientPub = clientCrypto.GetPublicKeyBase64();

                var c2s = new KeyExchangeC2S
                {
                    DeviceId = clientDeviceId,
                    DeviceName = "SanityWinClient",
                    PubKey = clientPub,
                    IdentityPubKey = clientIdKey.PublicKeySpkiBase64,
                    ClientNonce = clientNonce,
                    Signature = clientIdKey.SignData(SyncWireCrypto.BuildC2STranscript(
                        clientDeviceId, clientPub, clientIdKey.PublicKeySpkiBase64, clientNonce))
                };

                using var ws = new ClientWebSocket();
                await ws.ConnectAsync(new Uri(peer.WsUrl), ct);
                await SendTextAsync(ws, JsonSerializer.Serialize(c2s), ct);

                var s2cJson = await ReceiveTextAsync(ws, ct);
                CheckRunner.AssertTrue(s2cJson != null, "Expected S2C key_exchange frame");
                var s2c = JsonSerializer.Deserialize<KeyExchangeS2C>(s2cJson!, JsonOpts)!;
                CheckRunner.AssertTrue(string.IsNullOrEmpty(s2c.SessionToken), "S2C key_exchange must not contain plaintext sessionToken");

                var s2cTranscript = SyncWireCrypto.BuildS2CTranscript(
                    s2c.DeviceId, s2c.PubKey, clientPub, s2c.IdentityPubKey, clientNonce, s2c.ServerNonce, s2c.NetworkMode);
                CheckRunner.AssertTrue(SyncWireCrypto.VerifySignature(s2c.IdentityPubKey, s2cTranscript, s2c.Signature),
                    "Server S2C signature verification failed");

                clientCrypto.DeriveSharedSecret(s2c.PubKey);
                var clientSas = SyncWireCrypto.ComputeSasCode(
                    clientPub, s2c.PubKey, clientIdKey.PublicKeySpkiBase64, s2c.IdentityPubKey);
                CheckRunner.AssertEqual(peer.LastServerSas, clientSas, "Client/Server SAS mismatch");

                var initEnvelopeJson = await ReceiveTextAsync(ws, ct);
                var initEnv = JsonSerializer.Deserialize<EncryptedEnvelope>(initEnvelopeJson!, JsonOpts)!;
                var initJson = clientCrypto.DecryptString(initEnv.Payload);
                var initPayload = JsonSerializer.Deserialize<SessionInitPayload>(initJson, JsonOpts)!;
                CheckRunner.AssertTrue(!string.IsNullOrWhiteSpace(initPayload.SessionToken), "Missing sessionToken in encrypted session_init");

                // Send cleartext clipboard (must be rejected/dropped) then encrypted clipboard (must arrive)
                await SendTextAsync(ws, JsonSerializer.Serialize(new ClipboardPayload
                {
                    ClipboardId = Guid.NewGuid().ToString("D"),
                    Source = "windows",
                    Content = "UNENCRYPTED_ATTACK"
                }), ct);

                var encClip = new EncryptedEnvelope
                {
                    Payload = clientCrypto.EncryptString(JsonSerializer.Serialize(new ClipboardPayload
                    {
                        ClipboardId = Guid.NewGuid().ToString("D"),
                        Source = "windows",
                        Content = "ENCRYPTED_HELLO"
                    }))
                };
                await SendTextAsync(ws, JsonSerializer.Serialize(encClip), ct);

                // Poll briefly for encrypted clipboard delivery
                var deadline = DateTime.UtcNow.AddSeconds(2);
                while (peer.ReceivedClipboards.IsEmpty && DateTime.UtcNow < deadline)
                    await Task.Delay(20, ct);

                CheckRunner.AssertEqual(1, peer.RejectedUnencryptedFramesCount, "Expected unencrypted frame to be rejected");
                CheckRunner.AssertTrue(peer.ReceivedClipboards.TryDequeue(out var delivered) && delivered.Content == "ENCRYPTED_HELLO",
                    "Encrypted clipboard was not received");

                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", ct);

                // Now attempt spoofed identity key with the same deviceId -> must close with 4403
                using var spoofIdKey = new SyncWireCrypto.IdentityKeyPair();
                using var spoofCrypto = new SyncWireCrypto.SyncWireSessionCrypto();
                spoofCrypto.GenerateKeyPair();
                var spoofNonce = SyncWireCrypto.GenerateNonceBase64();
                var spoofPub = spoofCrypto.GetPublicKeyBase64();
                var spoofC2s = new KeyExchangeC2S
                {
                    DeviceId = clientDeviceId,
                    DeviceName = "Attacker",
                    PubKey = spoofPub,
                    IdentityPubKey = spoofIdKey.PublicKeySpkiBase64,
                    ClientNonce = spoofNonce,
                    Signature = spoofIdKey.SignData(SyncWireCrypto.BuildC2STranscript(
                        clientDeviceId, spoofPub, spoofIdKey.PublicKeySpkiBase64, spoofNonce))
                };

                using var spoofWs = new ClientWebSocket();
                await spoofWs.ConnectAsync(new Uri(peer.WsUrl), ct);
                await SendTextAsync(spoofWs, JsonSerializer.Serialize(spoofC2s), ct);
                var buf = new byte[1024];
                var closeRes = await spoofWs.ReceiveAsync(buf, ct);
                CheckRunner.AssertEqual(WebSocketMessageType.Close, closeRes.MessageType, "Spoofed key_exchange must close WebSocket");
                CheckRunner.AssertEqual((WebSocketCloseStatus)4403, closeRes.CloseStatus ?? 0, "Expected 4403 close status on identity mismatch");

                return $"SAS={clientSas} matched; cleartext rejected; 4403 enforced on deviceId spoof";
            }));

        results.Add(await CheckRunner.RunAsync("SANITY-06", TierName, "Harness",
            "LoopbackMockPeer HTTP /hello, CHUNKED_AES_GCM download, /upload X-File-Size<=0 & Hotspot NONE checks",
            TestScope.HarnessPure, options, async () =>
            {
                await using var peer = new LoopbackMockPeer();
                await peer.StartAsync(ct);

                var (ws, clientCrypto, sessionToken, _) = await PerformMockHandshakeAsync(peer, ct);
                using var _ws = ws;
                using var _crypto = clientCrypto;

                using var http = new HttpClient { BaseAddress = new Uri(peer.BaseHttpUrl) };
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", sessionToken);

                var hello = JsonSerializer.Deserialize<HelloResponse>(await http.GetStringAsync("/hello", ct), JsonOpts)!;
                CheckRunner.AssertEqual("SHARED_WIFI_LAN", hello.NetworkMode, "Expected SHARED_WIFI_LAN networkMode");

                // Download test
                var samplePayload = RandomNumberGenerator.GetBytes(70_000);
                peer.AddOutgoingTransfer("tok-1", "sample.bin", samplePayload);
                using (var dlResp = await http.GetAsync("/transfer/tok-1", ct))
                {
                    dlResp.EnsureSuccessStatusCode();
                    CheckRunner.AssertEqual("CHUNKED_AES_GCM", dlResp.Headers.GetValues("X-Encryption-Mode").First(), "Expected CHUNKED_AES_GCM");
                    using var dlOut = new MemoryStream();
                    await using var bodyStream = await dlResp.Content.ReadAsStreamAsync(ct);
                    await clientCrypto.DecryptStreamChunkedAsync(bodyStream, dlOut, null, ct);
                    CheckRunner.AssertTrue(samplePayload.SequenceEqual(dlOut.ToArray()), "Downloaded decrypted bytes mismatch");
                }

                // Upload rejected for X-File-Size: 0
                using (var badReq = new HttpRequestMessage(HttpMethod.Post, "/upload"))
                {
                    badReq.Headers.Add("X-File-Name", "empty.bin");
                    badReq.Headers.Add("X-File-Size", "0");
                    badReq.Headers.Add("X-Encryption-Mode", "CHUNKED_AES_GCM");
                    badReq.Content = new ByteArrayContent(Array.Empty<byte>());
                    using var badResp = await http.SendAsync(badReq, ct);
                    CheckRunner.AssertEqual(HttpStatusCode.BadRequest, badResp.StatusCode, "X-File-Size=0 must be rejected with 400");
                }

                // Upload NONE rejected on SHARED_WIFI_LAN
                using (var noneReq = new HttpRequestMessage(HttpMethod.Post, "/upload"))
                {
                    noneReq.Headers.Add("X-File-Name", "plain.bin");
                    noneReq.Headers.Add("X-File-Size", "4");
                    noneReq.Headers.Add("X-Encryption-Mode", "NONE");
                    noneReq.Content = new ByteArrayContent(new byte[] { 1, 2, 3, 4 });
                    using var noneResp = await http.SendAsync(noneReq, ct);
                    CheckRunner.AssertEqual(HttpStatusCode.Forbidden, noneResp.StatusCode, "NONE upload on SHARED_WIFI_LAN must be rejected 403");
                }

                // Encrypted upload with X-Transfer-Id deduplication
                var uploadBytes = Encoding.UTF8.GetBytes("Encrypted upload payload 12345");
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    using var encStream = new MemoryStream();
                    await using var plainMs = new MemoryStream(uploadBytes);
                    await clientCrypto.EncryptStreamChunkedAsync(plainMs, encStream, null, ct);
                    encStream.Position = 0;

                    using var upReq = new HttpRequestMessage(HttpMethod.Post, "/upload");
                    upReq.Headers.Add("X-Transfer-Id", "tx-dedup-1");
                    upReq.Headers.Add("X-File-Name", "note.txt");
                    upReq.Headers.Add("X-File-Size", uploadBytes.Length.ToString());
                    upReq.Headers.Add("X-Encryption-Mode", "CHUNKED_AES_GCM");
                    upReq.Content = new StreamContent(encStream);
                    using var upResp = await http.SendAsync(upReq, ct);
                    upResp.EnsureSuccessStatusCode();
                }

                CheckRunner.AssertEqual(1, peer.UploadedFiles.Count, "Retry with same X-Transfer-Id must not create duplicate records");
                CheckRunner.AssertEqual(2, peer.UploadedFiles["tx-dedup-1"].AttemptCount, "Expected AttemptCount=2 on retry");

                // Hotspot mode allows NONE
                peer.SimulatedNetworkMode = "HOTSPOT_DIRECT";
                using (var hsReq = new HttpRequestMessage(HttpMethod.Post, "/upload"))
                {
                    hsReq.Headers.Add("X-Transfer-Id", "tx-hotspot-1");
                    hsReq.Headers.Add("X-File-Name", "hotspot.bin");
                    hsReq.Headers.Add("X-File-Size", uploadBytes.Length.ToString());
                    hsReq.Headers.Add("X-Encryption-Mode", "NONE");
                    hsReq.Content = new ByteArrayContent(uploadBytes);
                    using var hsResp = await http.SendAsync(hsReq, ct);
                    hsResp.EnsureSuccessStatusCode();
                }

                return "HTTP /hello, CHUNKED_AES_GCM download/upload, X-File-Size<=0 (400), Wi-Fi NONE (403), Hotspot NONE (200) verified";
            }));

        results.Add(await CheckRunner.RunAsync("SANITY-07", TierName, "Harness",
            "LoopbackMockPeer UDP discovery and devicesync_connect_to_android validation",
            TestScope.HarnessPure, options, async () =>
            {
                await using var peer = new LoopbackMockPeer();
                await peer.StartAsync(ct);

                using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                var targetEp = new IPEndPoint(IPAddress.Loopback, peer.UdpPort);

                var discover = new DiscoverWindowsMsg
                {
                    DeviceId = "android-test-1",
                    DeviceName = "PixelTest",
                    Port = 7777
                };
                var discoverBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(discover));
                await udp.SendAsync(discoverBytes, targetEp, ct);

                using var recvCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                recvCts.CancelAfter(TimeSpan.FromSeconds(2));
                var reply = await udp.ReceiveAsync(recvCts.Token);
                var hereMsg = JsonSerializer.Deserialize<WindowsHereMsg>(Encoding.UTF8.GetString(reply.Buffer), JsonOpts)!;
                CheckRunner.AssertEqual("devicesync_windows_here", hereMsg.Type, "Unexpected UDP discovery reply type");
                CheckRunner.AssertEqual(peer.WindowsPeerDeviceId, hereMsg.DeviceId, "WindowsPeerDeviceId mismatch");

                // Valid connect signal + invalid port connect signal
                var validConnect = new ConnectToAndroidMsg
                {
                    TargetDeviceId = peer.WindowsPeerDeviceId,
                    AndroidDeviceId = "android-test-1",
                    AndroidDeviceName = "PixelTest",
                    AndroidPort = 7777
                };
                var badPortConnect = new ConnectToAndroidMsg
                {
                    TargetDeviceId = peer.WindowsPeerDeviceId,
                    AndroidDeviceId = "android-test-1",
                    AndroidDeviceName = "PixelTest",
                    AndroidPort = 70000
                };

                await udp.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(validConnect)), targetEp, ct);
                await udp.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(badPortConnect)), targetEp, ct);

                var deadline = DateTime.UtcNow.AddSeconds(2);
                while ((peer.ReceivedConnectSignals.IsEmpty || peer.RejectedConnectSignalsCount == 0) && DateTime.UtcNow < deadline)
                    await Task.Delay(20, ct);

                CheckRunner.AssertEqual(1, peer.ReceivedConnectSignals.Count, "Expected exactly 1 valid connect signal");
                CheckRunner.AssertEqual(1, peer.RejectedConnectSignalsCount, "Expected out-of-range port 70000 to be rejected");

                return $"UDP ephemeral port {peer.UdpPort} answered discovery and validated connect signal ports";
            }));

        results.Add(CheckRunner.Run("SANITY-08", TierName, "Harness",
            "ReportWriter JSON and ASCII summary round-trip serialization",
            TestScope.HarnessPure, options, () =>
            {
                var tmpDir = Path.Combine(Path.GetTempPath(), "syncdevice_e2e_report_test_" + Guid.NewGuid().ToString("N"));
                try
                {
                    var sampleReport = new E2EReport
                    {
                        TimestampUtc = DateTime.UtcNow.ToString("O"),
                        Mode = "self-test",
                        RequestedTier = "SelfTest",
                        GitBranch = "main",
                        GitCommit = "test123",
                        Summary = new ReportSummary { Total = 1, Passed = 1, Failed = 0, Skipped = 0, DurationMs = 5 },
                        Checks = new[]
                        {
                            new TestCheckResult
                            {
                                Id = "R-01",
                                Tier = "SelfTest",
                                Feature = "Reporting",
                                Name = "Sample",
                                Scope = TestScope.HarnessPure,
                                Status = TestStatus.Pass,
                                DurationMs = 5,
                                Details = "ok"
                            }
                        }
                    };

                    var (jsonPath, summaryPath) = ReportWriter.WriteReports(sampleReport, tmpDir);
                    CheckRunner.AssertTrue(File.Exists(jsonPath), "e2e_report.json missing");
                    CheckRunner.AssertTrue(File.Exists(summaryPath), "e2e_summary.txt missing");

                    var parsed = JsonSerializer.Deserialize<E2EReport>(File.ReadAllText(jsonPath), ReportWriter.JsonOptions);
                    CheckRunner.AssertTrue(parsed != null && parsed.Summary.Passed == 1 && parsed.Checks[0].Status == TestStatus.Pass,
                        "Deserialized report did not preserve check status");
                    CheckRunner.AssertTrue(File.ReadAllText(summaryPath).Contains("[PASS] R-01", StringComparison.Ordinal),
                        "Summary text missing PASS row");

                    return "ReportWriter JSON + ASCII summary round-trip verified";
                }
                finally
                {
                    if (Directory.Exists(tmpDir))
                        Directory.Delete(tmpDir, recursive: true);
                }
            }));

        return results;
    }

    private static async Task<(ClientWebSocket Ws, SyncWireCrypto.SyncWireSessionCrypto Crypto, string SessionToken, string Sas)>
        PerformMockHandshakeAsync(LoopbackMockPeer peer, CancellationToken ct)
    {
        var clientDeviceId = Guid.NewGuid().ToString("D");
        using var clientId = new SyncWireCrypto.IdentityKeyPair();
        var crypto = new SyncWireCrypto.SyncWireSessionCrypto();
        crypto.GenerateKeyPair();
        var nonce = SyncWireCrypto.GenerateNonceBase64();
        var pub = crypto.GetPublicKeyBase64();

        var c2s = new KeyExchangeC2S
        {
            DeviceId = clientDeviceId,
            DeviceName = "SanityHttpClient",
            PubKey = pub,
            IdentityPubKey = clientId.PublicKeySpkiBase64,
            ClientNonce = nonce,
            Signature = clientId.SignData(SyncWireCrypto.BuildC2STranscript(
                clientDeviceId, pub, clientId.PublicKeySpkiBase64, nonce))
        };

        var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(peer.WsUrl), ct);
        await SendTextAsync(ws, JsonSerializer.Serialize(c2s), ct);

        var s2c = JsonSerializer.Deserialize<KeyExchangeS2C>((await ReceiveTextAsync(ws, ct))!, JsonOpts)!;
        crypto.DeriveSharedSecret(s2c.PubKey);
        var sas = SyncWireCrypto.ComputeSasCode(pub, s2c.PubKey, clientId.PublicKeySpkiBase64, s2c.IdentityPubKey);

        var env = JsonSerializer.Deserialize<EncryptedEnvelope>((await ReceiveTextAsync(ws, ct))!, JsonOpts)!;
        var init = JsonSerializer.Deserialize<SessionInitPayload>(crypto.DecryptString(env.Payload), JsonOpts)!;
        return (ws, crypto, init.SessionToken, sas);
    }

    private static async Task SendTextAsync(WebSocket ws, string text, CancellationToken ct)
    {
        await ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct);
    }

    private static async Task<string?> ReceiveTextAsync(WebSocket ws, CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var res = await ws.ReceiveAsync(buf, ct);
            if (res.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buf, 0, res.Count);
            if (res.EndOfMessage) return Encoding.UTF8.GetString(ms.ToArray());
        }
    }
}
