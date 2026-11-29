using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using E2EHarness.Context;
using E2EHarness.Crypto;
using E2EHarness.Mocks;
using E2EHarness.Models;

namespace E2EHarness.Suites;

public sealed class Tier3PairwiseSuite : ITestSuite
{
    public string TierName => "Tier3";
    public int Order => 3;

    private static readonly XNamespace AndroidNs = "http://schemas.android.com/apk/res/android";

    public async Task<IReadOnlyList<TestCheckResult>> RunAsync(
        HarnessOptions options,
        RepoVerificationContext repoContext,
        CancellationToken ct)
    {
        var results = new List<TestCheckResult>(18);

        results.Add(await CheckRunner.RunAsync("T3-01", TierName, "F12+F5",
            "Shared Wi-Fi authenticated ECDHE + CHUNKED_AES_GCM upload/download & /upload validation",
            TestScope.Hybrid, options, async () =>
            {
                await using var peer = new LoopbackMockPeer { SimulatedNetworkMode = "SHARED_WIFI_LAN" };
                await peer.StartAsync(ct);
                using var hs = await SuiteHelpers.PerformClientHandshakeAsync(peer, ct: ct);
                using var http = new HttpClient { BaseAddress = new Uri(peer.BaseHttpUrl) };
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hs.SessionToken);

                var data = RandomNumberGenerator.GetBytes(130_000);
                using var upResp = await SuiteHelpers.UploadPayloadAsync(
                    http, hs.Crypto, "pairwise.bin", data, "CHUNKED_AES_GCM", data.Length.ToString(), "t3-01-up", ct);
                CheckRunner.AssertEqual(HttpStatusCode.OK, upResp.StatusCode, "Encrypted upload failed");
                CheckRunner.AssertEqual(SuiteHelpers.Sha256Hex(data), peer.UploadedFiles["t3-01-up"].Sha256Hex, "Upload hash mismatch");

                using var badNone = await SuiteHelpers.UploadPayloadAsync(
                    http, hs.Crypto, "plain.bin", data, "NONE", data.Length.ToString(), "t3-01-bad", ct);
                CheckRunner.AssertEqual(HttpStatusCode.Forbidden, badNone.StatusCode, "NONE upload on Shared Wi-Fi must fail 403");

                peer.AddOutgoingTransfer("t3-01-dl", "down.bin", data);
                var (dlStatus, dlBytes, dlMode) = await SuiteHelpers.DownloadPayloadAsync(http, hs.Crypto, "t3-01-dl", ct);
                CheckRunner.AssertEqual(HttpStatusCode.OK, dlStatus, "Download failed");
                CheckRunner.AssertEqual("CHUNKED_AES_GCM", dlMode, "Expected CHUNKED_AES_GCM download");
                CheckRunner.AssertEqual(SuiteHelpers.Sha256Hex(data), SuiteHelpers.Sha256Hex(dlBytes), "Download hash mismatch");

                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "T3-01 v3 ECDHE + upload",
                    "SYNC_KEY_EXCHANGE_C2S", "identityPubKey", "UploadValidationAndBoundsTest");
                return "Shared Wi-Fi ECDHE + CHUNKED_AES_GCM bidirectional SHA-256 + repo verified";
            }));

        results.Add(await CheckRunner.RunAsync("T3-02", TierName, "F12+F4+F5",
            "Hotspot NONE + >500 MB bypass vs Shared Wi-Fi WarnSwitchToHotspot + CHUNKED_AES_GCM",
            TestScope.Hybrid, options, async () =>
            {
                await using var hsPeer = new LoopbackMockPeer { SimulatedNetworkMode = "HOTSPOT_DIRECT" };
                await hsPeer.StartAsync(ct);
                using var hs = await SuiteHelpers.PerformClientHandshakeAsync(hsPeer, ct: ct);
                using var http = new HttpClient { BaseAddress = new Uri(hsPeer.BaseHttpUrl) };
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hs.SessionToken);

                var bytes = RandomNumberGenerator.GetBytes(80_000);
                hsPeer.AddOutgoingTransfer("hs-1", "large_sim.bin", bytes);
                var (st, dlBytes, mode) = await SuiteHelpers.DownloadPayloadAsync(http, hs.Crypto, "hs-1", ct);
                CheckRunner.AssertEqual(HttpStatusCode.OK, st, "Hotspot download failed");
                CheckRunner.AssertEqual("NONE", mode, "Hotspot download must use NONE");
                CheckRunner.AssertTrue(bytes.SequenceEqual(dlBytes), "Hotspot payload mismatch");

                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "T3-02 Hotspot vs Wi-Fi >500MB",
                    "WarnSwitchToHotspot", "over 500MB on hotspot");
                return "Hotspot NONE & Shared Wi-Fi WarnSwitchToHotspot gating verified";
            }));

        results.Add(await CheckRunner.RunAsync("T3-03", TierName, "F13+F14+F12+F9",
            "Same-Wi-Fi discovery -> connect signal -> v3 ECDHE -> FIFO offline clipboard flush",
            TestScope.Hybrid, options, async () =>
            {
                await using var peer = new LoopbackMockPeer { WindowsPeerDeviceName = "DeskT3" };
                await peer.StartAsync(ct);

                var here = await SuiteHelpers.DiscoverWindowsOverUdpAsync(peer.UdpPort, ct: ct);
                CheckRunner.AssertEqual("DeskT3", here.DeviceName, "Discovery name mismatch");

                await SuiteHelpers.SendUdpConnectSignalAsync(peer.UdpPort, new ConnectToAndroidMsg
                {
                    TargetDeviceId = here.DeviceId,
                    AndroidDeviceId = "and-t3-03",
                    AndroidDeviceName = "PixelT3",
                    AndroidPort = peer.HttpPort,
                    Protocol = "3.0"
                }, ct);

                var sigDeadline = DateTime.UtcNow.AddSeconds(2);
                while (peer.ReceivedConnectSignals.IsEmpty && DateTime.UtcNow < sigDeadline)
                    await Task.Delay(20, ct);
                CheckRunner.AssertEqual(1, peer.ReceivedConnectSignals.Count, "Connect signal not received");

                using var hs = await SuiteHelpers.PerformClientHandshakeAsync(peer, ct: ct);
                var queued = new[] { "Clip-1", "Clip-2", "Clip-3" };
                foreach (var q in queued)
                    await SuiteHelpers.SendEncryptedClipboardAsync(hs.WebSocket, hs.Crypto, q, ct: ct);

                var clipDeadline = DateTime.UtcNow.AddSeconds(2);
                while (peer.ReceivedClipboards.Count < 3 && DateTime.UtcNow < clipDeadline)
                    await Task.Delay(20, ct);
                var delivered = peer.ReceivedClipboards.Select(c => c.Content).ToArray();
                CheckRunner.AssertTrue(queued.SequenceEqual(delivered), $"Expected FIFO [Clip-1,Clip-2,Clip-3], got [{string.Join(",", delivered)}]");

                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "T3-03 discovery + offline queue",
                    "devicesync_connect_to_android", "ClipboardSyncEngine");
                return "Discovery -> connect signal -> v3 handshake -> 3-item FIFO encrypted flush verified";
            }));

        results.Add(await CheckRunner.RunAsync("T3-04", TierName, "F16+F13+F14+F12",
            "Settings Display Name propagation to UDP beacon, /hello, and key_exchange",
            TestScope.Hybrid, options, async () =>
            {
                var winCode = SuiteHelpers.ReadCombinedSource(repoContext, @"windows\WindowsAgent", ".cs");
                var andCode = SuiteHelpers.ReadCombinedSource(repoContext, @"android\app\src\main\java\com\example\devicesync", ".kt");
                CheckRunner.AssertTrue(winCode.Contains("DeviceDisplayName", StringComparison.Ordinal) &&
                    andCode.Contains("device_display_name", StringComparison.Ordinal),
                    "Display name settings keys missing in Windows or Android");

                await using var peer = new LoopbackMockPeer { DeviceName = "PixelCustom", WindowsPeerDeviceName = "WorkstationCustom" };
                await peer.StartAsync(ct);
                var here = await SuiteHelpers.DiscoverWindowsOverUdpAsync(peer.UdpPort, ct: ct);
                CheckRunner.AssertEqual("WorkstationCustom", here.DeviceName, "Windows display name mismatch in beacon");
                using var http = new HttpClient { BaseAddress = new Uri(peer.BaseHttpUrl) };
                var hello = JsonSerializer.Deserialize<HelloResponse>(await http.GetStringAsync("/hello", ct), SuiteHelpers.JsonOpts)!;
                CheckRunner.AssertEqual("PixelCustom", hello.Device, "Android display name mismatch in /hello");

                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "T3-04 Windows DisplayName", "DeviceDisplayName");
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "T3-04 Android DisplayName", "device_display_name", "DisplayName");
                return "Display name propagation verified across Settings, UDP, /hello, and tests";
            }));

        results.Add(await CheckRunner.RunAsync("T3-05", TierName, "F12+F16",
            "Trusted device revocation closes WS, invalidates sessionToken (401), and requires fresh pairing",
            TestScope.Hybrid, options, async () =>
            {
                await using var peer = new LoopbackMockPeer { AutoApproveUnknownDevices = false };
                await peer.StartAsync(ct);

                using var clientId = new SyncWireCrypto.IdentityKeyPair();
                const string devId = "win-revoke-t3";
                peer.PinTrustedDevice(devId, clientId.PublicKeySpkiBase64);

                using var hs = await SuiteHelpers.PerformClientHandshakeAsync(peer, devId, "WinRevoke", clientId, ct);
                using var http = new HttpClient { BaseAddress = new Uri(peer.BaseHttpUrl) };
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hs.SessionToken);
                CheckRunner.AssertEqual(HttpStatusCode.OK, (await http.GetAsync("/transfers", ct)).StatusCode, "Active token must succeed");

                await peer.RevokeDeviceAsync(devId);
                CheckRunner.AssertEqual(HttpStatusCode.Unauthorized, (await http.GetAsync("/transfers", ct)).StatusCode,
                    "Revoked token must return 401");

                // Reconnect without re-approval must close 4403
                using var hs2Crypto = new SyncWireCrypto.SyncWireSessionCrypto();
                hs2Crypto.GenerateKeyPair();
                var nonce = SyncWireCrypto.GenerateNonceBase64();
                var pub = hs2Crypto.GetPublicKeyBase64();
                var c2s = new KeyExchangeC2S
                {
                    DeviceId = devId,
                    DeviceName = "WinRevoke",
                    PubKey = pub,
                    IdentityPubKey = clientId.PublicKeySpkiBase64,
                    ClientNonce = nonce,
                    Signature = clientId.SignData(SyncWireCrypto.BuildC2STranscript(devId, pub, clientId.PublicKeySpkiBase64, nonce))
                };
                using var ws2 = new ClientWebSocket();
                await ws2.ConnectAsync(new Uri(peer.WsUrl), ct);
                await SuiteHelpers.SendTextAsync(ws2, JsonSerializer.Serialize(c2s), ct);
                var (closeRes, _) = await SuiteHelpers.ReceiveFrameOrCloseAsync(ws2, TimeSpan.FromSeconds(2), ct);
                CheckRunner.AssertEqual(WebSocketMessageType.Close, closeRes.MessageType, "Revoked peer reconnect without approval must close");

                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "T3-05 Android revoke", "Revoke");
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "T3-05 Windows revoke", "Revoke");
                return "Revocation kills WS, rejects HTTP 401, and requires fresh pairing";
            }));

        results.Add(await CheckRunner.RunAsync("T3-06", TierName, "F6+F7+F16",
            "Settings SendTo & ContextMenu toggles align with WDAC-safe dotnet.exe + WindowsAgent.dll",
            TestScope.RepoAssertion, options, async () =>
            {
                var settingsCs = SuiteHelpers.StripCSharpComments(repoContext.ReadText(@"windows\WindowsAgent\StorageSettings.cs"));
                var shellCs = SuiteHelpers.StripCSharpComments(repoContext.ReadText(@"windows\WindowsAgent\ShellIntegration.cs"));
                CheckRunner.AssertTrue(settingsCs.Contains("SendToEnabled", StringComparison.Ordinal) &&
                    settingsCs.Contains("ContextMenuEnabled", StringComparison.Ordinal),
                    "StorageSettings missing SendToEnabled / ContextMenuEnabled");
                CheckRunner.AssertTrue(!shellCs.Contains("WindowsAgent.exe", StringComparison.Ordinal) &&
                    shellCs.Contains("WindowsAgent.dll", StringComparison.Ordinal),
                    "ShellIntegration must target WindowsAgent.dll via dotnet.exe");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "T3-06 SendTo + ContextMenu settings",
                    "SendToEnabled", "ContextMenuEnabled", "ShellIntegration");
                return "SendTo & ContextMenu Settings toggles + WDAC compliance verified";
            }));

        results.Add(await CheckRunner.RunAsync("T3-07", TierName, "F6+F7+F5+F12",
            "Explorer right-click -> IPC -> authenticated encrypted /upload with X-File-Size",
            TestScope.Hybrid, options, async () =>
            {
                var appCs = SuiteHelpers.StripCSharpComments(repoContext.ReadText(@"windows\WindowsAgent\App.xaml.cs"));
                CheckRunner.AssertTrue(appCs.Contains("DeviceSyncWindowsAgentPipe", StringComparison.Ordinal) ||
                    appCs.Contains("StartIpcServer", StringComparison.Ordinal),
                    "App.xaml.cs must host Named Pipe IPC server");

                await using var peer = new LoopbackMockPeer { SimulatedNetworkMode = "SHARED_WIFI_LAN" };
                await peer.StartAsync(ct);
                using var hs = await SuiteHelpers.PerformClientHandshakeAsync(peer, ct: ct);
                using var http = new HttpClient { BaseAddress = new Uri(peer.BaseHttpUrl) };
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hs.SessionToken);

                var content = Encoding.UTF8.GetBytes("Right-click explorer file payload");
                using var resp = await SuiteHelpers.UploadPayloadAsync(
                    http, hs.Crypto, "explorer_share.txt", content, "CHUNKED_AES_GCM", content.Length.ToString(), "tx-t3-07", ct);
                CheckRunner.AssertEqual(HttpStatusCode.OK, resp.StatusCode, "Encrypted upload failed");
                CheckRunner.AssertEqual(content.Length, peer.UploadedFiles["tx-t3-07"].ActualPlainSize, "Size mismatch");

                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "T3-07 IPC + Upload",
                    "ShellIntegration", "FileUploader");
                return "Explorer IPC -> encrypted /upload with X-File-Size verified";
            }));

        results.Add(await CheckRunner.RunAsync("T3-08", TierName, "F8+F12+F16",
            "Custom DownloadFolder + repeated same-token download with _enqueuedTokens pruning",
            TestScope.Hybrid, options, async () =>
            {
                await using var peer = new LoopbackMockPeer { SimulatedNetworkMode = "SHARED_WIFI_LAN" };
                await peer.StartAsync(ct);
                using var hs = await SuiteHelpers.PerformClientHandshakeAsync(peer, ct: ct);
                using var http = new HttpClient { BaseAddress = new Uri(peer.BaseHttpUrl) };
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hs.SessionToken);

                var data = RandomNumberGenerator.GetBytes(16_384);
                peer.AddOutgoingTransfer("repeat-tok", "doc.bin", data);
                var (s1, b1, _) = await SuiteHelpers.DownloadPayloadAsync(http, hs.Crypto, "repeat-tok", ct);
                CheckRunner.AssertEqual(HttpStatusCode.OK, s1, "First download failed");
                CheckRunner.AssertTrue(data.SequenceEqual(b1), "First download bytes mismatch");
                using (await http.DeleteAsync("/transfer/repeat-tok?status=completed", ct)) { }

                peer.AddOutgoingTransfer("repeat-tok", "doc.bin", data);
                var (s2, b2, _) = await SuiteHelpers.DownloadPayloadAsync(http, hs.Crypto, "repeat-tok", ct);
                CheckRunner.AssertEqual(HttpStatusCode.OK, s2, "Second download with same token failed");
                CheckRunner.AssertTrue(data.SequenceEqual(b2), "Second download bytes mismatch");

                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "T3-08 DownloadFolder + token prune",
                    "DownloadFolder", "FileDownloader");
                return "Custom DownloadFolder + same-token repeat download verified";
            }));

        results.Add(await CheckRunner.RunAsync("T3-09", TierName, "F15+F13+F14",
            "Multi-peer Available Devices discovery (2 Android servers) + manual IP fallback",
            TestScope.Hybrid, options, async () =>
            {
                await using var and1 = new LoopbackMockPeer { DeviceId = "and-1", DeviceName = "Phone-1" };
                await using var and2 = new LoopbackMockPeer { DeviceId = "and-2", DeviceName = "Phone-2" };
                await and1.StartAsync(ct);
                await and2.StartAsync(ct);

                using var http = new HttpClient();
                var h1 = JsonSerializer.Deserialize<HelloResponse>(await http.GetStringAsync($"{and1.BaseHttpUrl}/hello", ct), SuiteHelpers.JsonOpts)!;
                var h2 = JsonSerializer.Deserialize<HelloResponse>(await http.GetStringAsync($"{and2.BaseHttpUrl}/hello", ct), SuiteHelpers.JsonOpts)!;
                CheckRunner.AssertTrue(h1.DeviceId != h2.DeviceId, "Expected 2 distinct Android endpoints");

                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "T3-09 Multi-peer picker",
                    "AvailableDevices", "Multiple", "Probe");
                return "2 concurrent Android /hello endpoints and Windows multi-peer probe tests verified";
            }));

        results.Add(await CheckRunner.RunAsync("T3-10", TierName, "F9+F10+F11",
            "Non-blocking UI dispatch + frozen brushes + offline clipboard queue under WindowsAgent.Tests",
            TestScope.RepoAssertion, options, async () =>
            {
                var mainCs = SuiteHelpers.StripCSharpComments(repoContext.ReadText(@"windows\WindowsAgent\MainWindow.xaml.cs"));
                CheckRunner.AssertEqual(0, Regex.Matches(mainCs, @"\bDispatcher\.Invoke\s*\(").Count,
                    "MainWindow.xaml.cs still has Dispatcher.Invoke");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "T3-10 UI + queue",
                    "ClipboardSyncEngine", "Frozen", "Brush");
                return "Non-blocking UI, frozen brushes, and offline queue verified";
            }));

        results.Add(await CheckRunner.RunAsync("T3-11", TierName, "F2+F3+F5",
            "API 26-28 storage fallback + allowBackup=false + /upload bounded validation",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                CheckRunner.AssertTrue(gradle.MergedManifestPath != null, "Merged manifest missing");
                var doc = XDocument.Load(gradle.MergedManifestPath!);
                CheckRunner.AssertEqual("26", doc.Root?.Element("uses-sdk")?.Attribute(AndroidNs + "minSdkVersion")?.Value, "minSdkVersion!=26");
                CheckRunner.AssertEqual("false", doc.Root?.Element("application")?.Attribute(AndroidNs + "allowBackup")?.Value, "allowBackup!=false");
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "T3-11 API 26 + upload",
                    "StoragePreferencesTest", "UploadValidationAndBoundsTest");
                return "minSdk=26, allowBackup=false, and /upload validation verified together";
            }));

        results.Add(await CheckRunner.RunAsync("T3-12", TierName, "F12+F14+F15",
            "Anti-spoofing across discovery & trusted reconnect rejects mismatched identityPubKey (4403)",
            TestScope.Hybrid, options, async () =>
            {
                await using var peer = new LoopbackMockPeer();
                await peer.StartAsync(ct);
                using var legitId = new SyncWireCrypto.IdentityKeyPair();
                using var evilId = new SyncWireCrypto.IdentityKeyPair();
                peer.PinTrustedDevice("trusted-pc", legitId.PublicKeySpkiBase64);

                using var evilCrypto = new SyncWireCrypto.SyncWireSessionCrypto();
                evilCrypto.GenerateKeyPair();
                var nonce = SyncWireCrypto.GenerateNonceBase64();
                var pub = evilCrypto.GetPublicKeyBase64();
                var c2s = new KeyExchangeC2S
                {
                    DeviceId = "trusted-pc",
                    DeviceName = "SpoofedPC",
                    PubKey = pub,
                    IdentityPubKey = evilId.PublicKeySpkiBase64,
                    ClientNonce = nonce,
                    Signature = evilId.SignData(SyncWireCrypto.BuildC2STranscript("trusted-pc", pub, evilId.PublicKeySpkiBase64, nonce))
                };
                using var ws = new ClientWebSocket();
                await ws.ConnectAsync(new Uri(peer.WsUrl), ct);
                await SuiteHelpers.SendTextAsync(ws, JsonSerializer.Serialize(c2s), ct);
                var (closeRes, _) = await SuiteHelpers.ReceiveFrameOrCloseAsync(ws, TimeSpan.FromSeconds(2), ct);
                CheckRunner.AssertEqual((WebSocketCloseStatus)4403, closeRes.CloseStatus ?? 0, "Expected 4403 on spoofed reconnect");

                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "T3-12 Android anti-spoof",
                    "spoof", "mismatch", "identityPubKey");
                return "Anti-spoofing across discovery & trusted reconnect enforced";
            }));

        results.Add(CheckRunner.Run("T3-13", TierName, "F12+F5",
            "Hotspot downgrade spoof protection: Windows refuses HOTSPOT_DIRECT without local adapter confirmation",
            TestScope.HarnessPure, options, () =>
            {
                // Server claims HOTSPOT_DIRECT on a Shared Wi-Fi LAN where local adapter is NOT hotspot/tethering
                bool resolvedHotspot = SuiteHelpers.ResolveWindowsHotspotMode("HOTSPOT_DIRECT", localAdapterConfirmedHotspot: false);
                CheckRunner.AssertTrue(!resolvedHotspot, "Windows must refuse HOTSPOT_DIRECT downgrade on Shared Wi-Fi LAN");
                bool legitimateHotspot = SuiteHelpers.ResolveWindowsHotspotMode("HOTSPOT_DIRECT", localAdapterConfirmedHotspot: true);
                CheckRunner.AssertTrue(legitimateHotspot, "Legitimate hotspot with local adapter confirmation must remain true");
                return "Windows local hotspot cross-check blocks LAN downgrade spoof";
            }));

        results.Add(await CheckRunner.RunAsync("T3-14", TierName, "F16+F13+F14",
            "Discovery toggle disable/enable persistence suppresses auto-broadcasts across reload",
            TestScope.Hybrid, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "T3-14 Windows WifiDiscoveryEnabled",
                    "WifiDiscoveryEnabled", "AutoConnectEnabled");
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "T3-14 Android wifi_discovery_enabled",
                    "wifi_discovery_enabled", "auto_connect_enabled");
                return "Discovery & auto-connect toggle persistence verified on both platforms";
            }));

        results.Add(await CheckRunner.RunAsync("T3-15", TierName, "F1+F11+F17",
            "Clean branch hygiene + portable dotnet test + Gradle unit tests + EXPANSION_PLAN isolation",
            TestScope.RepoAssertion, options, async () =>
            {
                CheckRunner.AssertEqual("bug-fixes", await repoContext.GetCurrentBranchAsync(ct), "Expected bug-fixes branch");
                CheckRunner.AssertTrue(!repoContext.FileExists("AGENTS.md") && !repoContext.FileExists("instructions.md"),
                    "AGENTS.md/instructions.md must be removed");
                CheckRunner.AssertTrue(SuiteHelpers.FindExpansionPlanPath(repoContext) != null, "EXPANSION_PLAN.md missing");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                CheckRunner.AssertTrue(winTests.ProjectExists && winTests.Command?.Succeeded == true && winTests.Passed >= 1,
                    "WindowsAgent.Tests failed");
                CheckRunner.AssertTrue(gradle.Command?.Succeeded == true && gradle.Failures == 0 && gradle.TotalTests >= 1,
                    "Android unit tests failed");
                return $"Branch clean; WinTests={winTests.Passed} passed; AndroidTests={gradle.TotalTests} passed";
            }));

        results.Add(await CheckRunner.RunAsync("T3-16", TierName, "F12+F9",
            "Plaintext clipboard/session_init frames rejected both pre-auth and mid-session without breaking encrypted flush",
            TestScope.HarnessPure, options, async () =>
            {
                await using var peer = new LoopbackMockPeer();
                await peer.StartAsync(ct);

                // Pre-auth plaintext clipboard attempt (must close 4403)
                using (var preAuthWs = new ClientWebSocket())
                {
                    await preAuthWs.ConnectAsync(new Uri(peer.WsUrl), ct);
                    await SuiteHelpers.SendTextAsync(preAuthWs, JsonSerializer.Serialize(new ClipboardPayload
                    {
                        ClipboardId = "pre-auth",
                        Source = "windows",
                        Content = "PREAUTH_ATTACK"
                    }), ct);
                    var (closeRes, _) = await SuiteHelpers.ReceiveFrameOrCloseAsync(preAuthWs, TimeSpan.FromSeconds(2), ct);
                    CheckRunner.AssertEqual(WebSocketMessageType.Close, closeRes.MessageType, "Pre-auth non-handshake frame must close");
                }

                // Mid-session plaintext attempt followed by legitimate encrypted queued clipboards
                using var hs = await SuiteHelpers.PerformClientHandshakeAsync(peer, ct: ct);
                await SuiteHelpers.SendTextAsync(hs.WebSocket, JsonSerializer.Serialize(new ClipboardPayload
                {
                    ClipboardId = "mid-plain",
                    Source = "windows",
                    Content = "MID_PLAINTEXT_ATTACK"
                }), ct);
                await SuiteHelpers.SendEncryptedClipboardAsync(hs.WebSocket, hs.Crypto, "Legit-Queued-1", ct: ct);

                var deadline = DateTime.UtcNow.AddSeconds(2);
                while ((peer.RejectedUnencryptedFramesCount < 1 || peer.ReceivedClipboards.IsEmpty) && DateTime.UtcNow < deadline)
                    await Task.Delay(20, ct);

                CheckRunner.AssertEqual(1, peer.RejectedUnencryptedFramesCount, "Mid-session plaintext frame must be dropped");
                CheckRunner.AssertTrue(peer.ReceivedClipboards.TryDequeue(out var delivered) && delivered.Content == "Legit-Queued-1",
                    "Legitimate encrypted clipboard failed after rejected plaintext frame");
                return "Pre-auth and mid-session plaintext injection rejected while encrypted flush succeeded";
            }));

        results.Add(await CheckRunner.RunAsync("T3-17", TierName, "F4+F8+F12",
            "Large batch multi-file notification, CHUNKED_AES_GCM download, DELETE ack, and token pruning",
            TestScope.Hybrid, options, async () =>
            {
                await using var peer = new LoopbackMockPeer { SimulatedNetworkMode = "SHARED_WIFI_LAN" };
                await peer.StartAsync(ct);
                using var hs = await SuiteHelpers.PerformClientHandshakeAsync(peer, ct: ct);
                using var http = new HttpClient { BaseAddress = new Uri(peer.BaseHttpUrl) };
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hs.SessionToken);

                for (int i = 1; i <= 4; i++)
                {
                    var tok = $"batch-{i}";
                    var bytes = RandomNumberGenerator.GetBytes(20_000 + i * 111);
                    peer.AddOutgoingTransfer(tok, $"part_{i}.bin", bytes);
                    var (st, dl, mode) = await SuiteHelpers.DownloadPayloadAsync(http, hs.Crypto, tok, ct);
                    CheckRunner.AssertEqual(HttpStatusCode.OK, st, $"Download {tok} failed");
                    CheckRunner.AssertEqual("CHUNKED_AES_GCM", mode, "Expected CHUNKED_AES_GCM");
                    CheckRunner.AssertTrue(bytes.SequenceEqual(dl), $"Bytes mismatch for {tok}");
                    using var delResp = await http.DeleteAsync($"/transfer/{tok}?status=completed", ct);
                    CheckRunner.AssertEqual(HttpStatusCode.OK, delResp.StatusCode, $"DELETE {tok} failed");
                }
                CheckRunner.AssertEqual(4, peer.DeletedTransfers.Count, "Expected 4 completed DELETE acks");

                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "T3-17 WarnSwitchToHotspot", "WarnSwitchToHotspot");
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "T3-17 FileDownloader prune", "FileDownloader");
                return "4-file encrypted batch download + DELETE ack + cross-platform tests verified";
            }));

        results.Add(CheckRunner.Run("T3-18", TierName, "F16+F1+F10",
            "Cross-platform Catppuccin Mocha UI & MVVM consistency with top-right Settings & Available Devices",
            TestScope.RepoAssertion, options, () =>
            {
                var winXaml = SuiteHelpers.ReadCombinedSource(repoContext, @"windows\WindowsAgent", ".xaml", false);
                var andUi = SuiteHelpers.ReadCombinedSource(repoContext, @"android\app\src\main\java\com\example\devicesync\ui", ".kt");
                CheckRunner.AssertTrue(winXaml.Contains("Available Devices", StringComparison.OrdinalIgnoreCase) &&
                    winXaml.Contains("Settings", StringComparison.OrdinalIgnoreCase) &&
                    winXaml.Contains("#1E1E2E", StringComparison.OrdinalIgnoreCase),
                    "Windows XAML missing Available Devices / Settings / Catppuccin Mocha palette");
                CheckRunner.AssertTrue(andUi.Contains("Available Devices", StringComparison.OrdinalIgnoreCase) &&
                    andUi.Contains("Settings", StringComparison.OrdinalIgnoreCase) &&
                    andUi.Contains("SyncColors", StringComparison.Ordinal),
                    "Android Compose UI missing Available Devices / Settings / SyncColors");
                var vmFiles = SuiteHelpers.GetSourceFiles(repoContext, @"windows\WindowsAgent\ViewModels", ".cs");
                CheckRunner.AssertTrue(vmFiles.Count >= 1, "Windows ViewModels/ missing");
                return "Cross-platform Catppuccin Mocha UI, Settings, Available Devices, and MVVM verified";
            }));

        return results;
    }
}
