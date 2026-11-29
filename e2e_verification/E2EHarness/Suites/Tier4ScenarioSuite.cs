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

public sealed class Tier4ScenarioSuite : ITestSuite
{
    public string TierName => "Tier4";
    public int Order => 4;

    private static readonly XNamespace AndroidNs = "http://schemas.android.com/apk/res/android";

    public async Task<IReadOnlyList<TestCheckResult>> RunAsync(
        HarnessOptions options,
        RepoVerificationContext repoContext,
        CancellationToken ct)
    {
        var results = new List<TestCheckResult>(10);

        results.Add(await CheckRunner.RunAsync("T4-01", TierName, "F1+F2+F11",
            "Clean portable build & unit test gate across Windows and Android (zero global SDK)",
            TestScope.RepoAssertion, options, async () =>
            {
                CheckRunner.AssertEqual("bug-fixes", await repoContext.GetCurrentBranchAsync(ct), "Must be on bug-fixes branch");
                var winBuild = await repoContext.BuildWindowsAgentAsync(ct);
                CheckRunner.AssertTrue(winBuild.Succeeded, $"Windows build failed: {winBuild.StdErr}");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                CheckRunner.AssertTrue(winTests.ProjectExists && winTests.Command?.Succeeded == true && winTests.Passed >= 1,
                    "WindowsAgent.Tests must exist and pass");
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                CheckRunner.AssertTrue(gradle.Command?.Succeeded == true && gradle.TotalTests >= 1 && gradle.Failures == 0,
                    "Android assembleDebug + testDebugUnitTest failed");
                return $"Portable gate passed: WinTests={winTests.Passed}, AndroidTests={gradle.TotalTests}";
            }));

        results.Add(await CheckRunner.RunAsync("T4-02", TierName, "F12+F13+F14+F5+F9",
            "First-time Shared Wi-Fi pairing + SAS + encrypted bidirectional clipboard & CHUNKED_AES_GCM file sync",
            TestScope.HarnessPure, options, async () =>
            {
                await using var peer = new LoopbackMockPeer
                {
                    SimulatedNetworkMode = "SHARED_WIFI_LAN",
                    DeviceName = "PixelLab",
                    WindowsPeerDeviceName = "DeskLab"
                };
                await peer.StartAsync(ct);

                // (1-3) Discovery + connect signal
                var here = await SuiteHelpers.DiscoverWindowsOverUdpAsync(peer.UdpPort, "and-lab", "PixelLab", ct);
                CheckRunner.AssertEqual("DeskLab", here.DeviceName, "Windows discovery name mismatch");
                await SuiteHelpers.SendUdpConnectSignalAsync(peer.UdpPort, new ConnectToAndroidMsg
                {
                    TargetDeviceId = here.DeviceId,
                    AndroidDeviceId = "and-lab",
                    AndroidDeviceName = "PixelLab",
                    AndroidPort = peer.HttpPort,
                    Protocol = "3.0"
                }, ct);

                // (4) v3.0 handshake + SAS + encrypted session_init
                using var hs = await SuiteHelpers.PerformClientHandshakeAsync(peer, "win-lab", "DeskLab", ct: ct);
                CheckRunner.AssertEqual(peer.LastServerSas, hs.SasCode, "6-digit SAS mismatch");

                // (5) Windows -> Android encrypted clipboard
                await SuiteHelpers.SendEncryptedClipboardAsync(hs.WebSocket, hs.Crypto, "WinToAndroid-E2E", ct: ct);
                var deadline = DateTime.UtcNow.AddSeconds(2);
                while (peer.ReceivedClipboards.IsEmpty && DateTime.UtcNow < deadline)
                    await Task.Delay(20, ct);
                CheckRunner.AssertTrue(peer.ReceivedClipboards.TryDequeue(out var w2a) && w2a.Content == "WinToAndroid-E2E",
                    "Windows->Android clipboard missing");

                // (6) Android -> Windows encrypted clipboard
                await peer.SendEncryptedClipboardAsync("win-lab", "AndroidToWin-E2E", ct: ct);
                var (_, clipFrame) = await SuiteHelpers.ReceiveFrameOrCloseAsync(hs.WebSocket, TimeSpan.FromSeconds(2), ct);
                CheckRunner.AssertTrue(clipFrame != null, "Expected encrypted clipboard frame from Android");
                var env = JsonSerializer.Deserialize<EncryptedEnvelope>(clipFrame!, SuiteHelpers.JsonOpts)!;
                var a2w = JsonSerializer.Deserialize<ClipboardPayload>(hs.Crypto.DecryptString(env.Payload), SuiteHelpers.JsonOpts)!;
                CheckRunner.AssertEqual("AndroidToWin-E2E", a2w.Content, "Android->Windows clipboard mismatch");

                // (7) Bidirectional CHUNKED_AES_GCM file transfer
                using var http = new HttpClient { BaseAddress = new Uri(peer.BaseHttpUrl) };
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hs.SessionToken);
                var upBytes = RandomNumberGenerator.GetBytes(150_000);
                using var upResp = await SuiteHelpers.UploadPayloadAsync(
                    http, hs.Crypto, "up_e2e.bin", upBytes, "CHUNKED_AES_GCM", upBytes.Length.ToString(), "t4-02-up", ct);
                CheckRunner.AssertEqual(HttpStatusCode.OK, upResp.StatusCode, "Bidirectional upload failed");
                CheckRunner.AssertEqual(SuiteHelpers.Sha256Hex(upBytes), peer.UploadedFiles["t4-02-up"].Sha256Hex, "Upload SHA-256 mismatch");

                var dlBytesOrig = RandomNumberGenerator.GetBytes(150_000);
                peer.AddOutgoingTransfer("t4-02-dl", "dl_e2e.bin", dlBytesOrig);
                var (dlStatus, dlActual, dlMode) = await SuiteHelpers.DownloadPayloadAsync(http, hs.Crypto, "t4-02-dl", ct);
                CheckRunner.AssertEqual(HttpStatusCode.OK, dlStatus, "Bidirectional download failed");
                CheckRunner.AssertEqual("CHUNKED_AES_GCM", dlMode, "Expected CHUNKED_AES_GCM");
                CheckRunner.AssertEqual(SuiteHelpers.Sha256Hex(dlBytesOrig), SuiteHelpers.Sha256Hex(dlActual), "Download SHA-256 mismatch");

                return $"Full Shared Wi-Fi E2E verified (SAS={hs.SasCode}, 2-way clipboard & 150KB CHUNKED_AES_GCM)";
            }));

        results.Add(await CheckRunner.RunAsync("T4-03", TierName, "F12+F4+F5",
            "Mobile Hotspot unencrypted (X-Encryption-Mode: NONE) transfer + encrypted WS control plane",
            TestScope.HarnessPure, options, async () =>
            {
                await using var peer = new LoopbackMockPeer { SimulatedNetworkMode = "HOTSPOT_DIRECT" };
                await peer.StartAsync(ct);
                using var hs = await SuiteHelpers.PerformClientHandshakeAsync(peer, "win-hs", "HotspotWin", ct: ct);
                CheckRunner.AssertEqual("HOTSPOT_DIRECT", hs.SessionInit.NetworkMode, "Expected HOTSPOT_DIRECT");
                CheckRunner.AssertTrue(SuiteHelpers.ResolveWindowsHotspotMode(hs.SessionInit.NetworkMode, localAdapterConfirmedHotspot: true),
                    "Hotspot confirmation failed");

                // Encrypted clipboard over WS even in hotspot mode
                await SuiteHelpers.SendEncryptedClipboardAsync(hs.WebSocket, hs.Crypto, "HotspotSecretClip", ct: ct);
                var deadline = DateTime.UtcNow.AddSeconds(2);
                while (peer.ReceivedClipboards.IsEmpty && DateTime.UtcNow < deadline)
                    await Task.Delay(20, ct);
                CheckRunner.AssertTrue(peer.ReceivedClipboards.TryDequeue(out var c) && c.Content == "HotspotSecretClip",
                    "Hotspot WS clipboard must still use AES-256-GCM");

                // Unencrypted file transfer (X-Encryption-Mode: NONE)
                using var http = new HttpClient { BaseAddress = new Uri(peer.BaseHttpUrl) };
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hs.SessionToken);
                var payload = RandomNumberGenerator.GetBytes(200_000);
                peer.AddOutgoingTransfer("hs-dl", "video.mp4", payload);
                var (dlSt, dlOut, dlMode) = await SuiteHelpers.DownloadPayloadAsync(http, hs.Crypto, "hs-dl", ct);
                CheckRunner.AssertEqual(HttpStatusCode.OK, dlSt, "Hotspot download failed");
                CheckRunner.AssertEqual("NONE", dlMode, "Hotspot download must use X-Encryption-Mode: NONE");
                CheckRunner.AssertEqual(SuiteHelpers.Sha256Hex(payload), SuiteHelpers.Sha256Hex(dlOut), "Hotspot download SHA mismatch");

                using var upResp = await SuiteHelpers.UploadPayloadAsync(
                    http, null, "hs_up.bin", payload, "NONE", payload.Length.ToString(), "hs-up", ct);
                CheckRunner.AssertEqual(HttpStatusCode.OK, upResp.StatusCode, "Hotspot NONE upload failed");
                CheckRunner.AssertEqual(SuiteHelpers.Sha256Hex(payload), peer.UploadedFiles["hs-up"].Sha256Hex, "Hotspot upload SHA mismatch");

                return "Hotspot NONE file transfer + encrypted WS control plane verified";
            }));

        results.Add(await CheckRunner.RunAsync("T4-04", TierName, "F12+F5",
            "6-probe active MITM, replay, legacy empty key, plaintext injection, hotspot spoof, and /upload overflow suite",
            TestScope.HarnessPure, options, async () =>
            {
                // (a) MITM swapping server ephemeral pubKey
                await using (var mitmPeer = new LoopbackMockPeer { SimulateMitmTamperServerPubKey = true })
                {
                    await mitmPeer.StartAsync(ct);
                    bool mitmRejected = false;
                    try { using var _ = await SuiteHelpers.PerformClientHandshakeAsync(mitmPeer, ct: ct); }
                    catch (CheckAssertionException) { mitmRejected = true; }
                    CheckRunner.AssertTrue(mitmRejected, "(a) MITM pubKey swap was not rejected");
                }

                await using var peer = new LoopbackMockPeer { SimulatedNetworkMode = "SHARED_WIFI_LAN", MaxTransferBytes = 4096 };
                await peer.StartAsync(ct);
                using var legitId = new SyncWireCrypto.IdentityKeyPair();
                using var attackerId = new SyncWireCrypto.IdentityKeyPair();
                peer.PinTrustedDevice("victim-win", legitId.PublicKeySpkiBase64);
                peer.PinTrustedDevice("legacy-v3-row", "");

                // (b) deviceId replay with mismatched identityPubKey & (c) legacy empty identityPubKey
                foreach (var devId in new[] { "victim-win", "legacy-v3-row" })
                {
                    using var c = new SyncWireCrypto.SyncWireSessionCrypto();
                    c.GenerateKeyPair();
                    var nonce = SyncWireCrypto.GenerateNonceBase64();
                    var pub = c.GetPublicKeyBase64();
                    var c2s = new KeyExchangeC2S
                    {
                        DeviceId = devId,
                        DeviceName = "Attacker",
                        PubKey = pub,
                        IdentityPubKey = attackerId.PublicKeySpkiBase64,
                        ClientNonce = nonce,
                        Signature = attackerId.SignData(SyncWireCrypto.BuildC2STranscript(devId, pub, attackerId.PublicKeySpkiBase64, nonce))
                    };
                    using var ws = new ClientWebSocket();
                    await ws.ConnectAsync(new Uri(peer.WsUrl), ct);
                    await SuiteHelpers.SendTextAsync(ws, JsonSerializer.Serialize(c2s), ct);
                    var (closeRes, _) = await SuiteHelpers.ReceiveFrameOrCloseAsync(ws, TimeSpan.FromSeconds(2), ct);
                    CheckRunner.AssertEqual((WebSocketCloseStatus)4403, closeRes.CloseStatus ?? 0, $"(b/c) Expected 4403 for {devId}");
                }

                // (d) Plaintext WS clipboard injection
                using var hs = await SuiteHelpers.PerformClientHandshakeAsync(peer, "legit-client", "Legit", legitId, ct);
                await SuiteHelpers.SendTextAsync(hs.WebSocket, JsonSerializer.Serialize(new ClipboardPayload
                {
                    ClipboardId = "atk-clip",
                    Source = "windows",
                    Content = "PWNED"
                }), ct);
                var dl = DateTime.UtcNow.AddSeconds(2);
                while (peer.RejectedUnencryptedFramesCount == 0 && DateTime.UtcNow < dl)
                    await Task.Delay(20, ct);
                CheckRunner.AssertEqual(1, peer.RejectedUnencryptedFramesCount, "(d) Plaintext WS clipboard not rejected");

                // (e) Malicious server claiming HOTSPOT_DIRECT on shared Wi-Fi
                CheckRunner.AssertTrue(!SuiteHelpers.ResolveWindowsHotspotMode("HOTSPOT_DIRECT", localAdapterConfirmedHotspot: false),
                    "(e) Hotspot downgrade spoof was not blocked");

                // (f) /upload X-File-Size=0, missing, and >MaxTransferBytes overflow
                using var http = new HttpClient { BaseAddress = new Uri(peer.BaseHttpUrl) };
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hs.SessionToken);
                using (var r0 = await SuiteHelpers.UploadPayloadAsync(http, hs.Crypto, "a.bin", Array.Empty<byte>(), "CHUNKED_AES_GCM", "0", ct: ct))
                    CheckRunner.AssertEqual(HttpStatusCode.BadRequest, r0.StatusCode, "(f1) X-File-Size=0 must return 400");
                using (var rMissing = await SuiteHelpers.UploadPayloadAsync(http, hs.Crypto, "b.bin", new byte[] { 1 }, "CHUNKED_AES_GCM", null, ct: ct))
                    CheckRunner.AssertEqual(HttpStatusCode.BadRequest, rMissing.StatusCode, "(f2) Missing X-File-Size must return 400");
                using (var rBig = await SuiteHelpers.UploadPayloadAsync(http, hs.Crypto, "big.bin", new byte[] { 1 }, "CHUNKED_AES_GCM", "8192", ct: ct))
                    CheckRunner.AssertEqual(HttpStatusCode.RequestEntityTooLarge, rBig.StatusCode, "(f3) >MaxTransferBytes must return 413");

                return "All 6 active MITM, replay, plaintext, downgrade, and /upload overflow probes failed closed";
            }));

        results.Add(await CheckRunner.RunAsync("T4-05", TierName, "F6+F7+F5+F16",
            "Unpackaged File Explorer right-click sharing lifecycle under WDAC constraints",
            TestScope.Hybrid, options, async () =>
            {
                var runCmd = repoContext.ReadText("Run-WindowsAgent.cmd");
                var runPs1 = repoContext.ReadText("Run-WindowsAgent.ps1");
                CheckRunner.AssertTrue(runCmd.Contains("WindowsAgent.dll", StringComparison.Ordinal) &&
                    runPs1.Contains("WindowsAgent.dll", StringComparison.Ordinal),
                    "Launcher scripts must target WindowsAgent.dll via dotnet_sdk");

                var shellCs = SuiteHelpers.StripCSharpComments(repoContext.ReadText(@"windows\WindowsAgent\ShellIntegration.cs"));
                CheckRunner.AssertTrue(!shellCs.Contains("WindowsAgent.exe", StringComparison.Ordinal) &&
                    shellCs.Contains(@"*\shell\DeviceSync", StringComparison.Ordinal) &&
                    shellCs.Contains(@"Directory\shell\DeviceSync", StringComparison.Ordinal),
                    "ShellIntegration must implement WDAC-safe SendTo + HKCU context menu");

                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "T4-05 ShellIntegration + IPC",
                    "ShellIntegration", "ContextMenu", "SendTo");

                await using var peer = new LoopbackMockPeer { SimulatedNetworkMode = "SHARED_WIFI_LAN" };
                await peer.StartAsync(ct);
                using var hs = await SuiteHelpers.PerformClientHandshakeAsync(peer, ct: ct);
                using var http = new HttpClient { BaseAddress = new Uri(peer.BaseHttpUrl) };
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hs.SessionToken);
                var data = Encoding.UTF8.GetBytes("Right-click file batch content");
                using var up = await SuiteHelpers.UploadPayloadAsync(
                    http, hs.Crypto, "right_click.txt", data, "CHUNKED_AES_GCM", data.Length.ToString(), "t4-05", ct);
                CheckRunner.AssertEqual(HttpStatusCode.OK, up.StatusCode, "Simulated Explorer upload failed");
                return "Unpackaged WDAC right-click sharing lifecycle verified";
            }));

        results.Add(await CheckRunner.RunAsync("T4-06", TierName, "F9+F12+F16",
            "Offline multi-item clipboard queue -> trusted reconnect -> revocation",
            TestScope.Hybrid, options, async () =>
            {
                await using var peer = new LoopbackMockPeer { AutoApproveUnknownDevices = false };
                await peer.StartAsync(ct);
                using var idKey = new SyncWireCrypto.IdentityKeyPair();
                const string devId = "win-offline-t4";
                peer.PinTrustedDevice(devId, idKey.PublicKeySpkiBase64);

                using var hs = await SuiteHelpers.PerformClientHandshakeAsync(peer, devId, "OfflineWin", idKey, ct);
                var items = new[] { "Item-1", "Item-2", "Item-3", "Item-4" };
                foreach (var item in items)
                    await SuiteHelpers.SendEncryptedClipboardAsync(hs.WebSocket, hs.Crypto, item, ct: ct);

                var dl = DateTime.UtcNow.AddSeconds(2);
                while (peer.ReceivedClipboards.Count < items.Length && DateTime.UtcNow < dl)
                    await Task.Delay(20, ct);
                CheckRunner.AssertTrue(items.SequenceEqual(peer.ReceivedClipboards.Select(c => c.Content)),
                    "Trusted reconnect FIFO flush mismatch");

                await peer.RevokeDeviceAsync(devId);
                using var http = new HttpClient { BaseAddress = new Uri(peer.BaseHttpUrl) };
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hs.SessionToken);
                CheckRunner.AssertEqual(HttpStatusCode.Unauthorized, (await http.GetAsync("/transfers", ct)).StatusCode,
                    "Revoked token must be rejected 401");

                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "T4-06 offline queue + revoke",
                    "ClipboardSyncEngine", "Revoke");
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "T4-06 Android trusted + revoke",
                    "TrustedDevice", "Revoke");
                return "Offline queue -> trusted reconnect -> revocation workflow verified";
            }));

        results.Add(await CheckRunner.RunAsync("T4-07", TierName, "F13+F14+F15+F16+F8",
            "Multi-device Shared Wi-Fi picker & display name customization E2E",
            TestScope.Hybrid, options, async () =>
            {
                await using var peer1 = new LoopbackMockPeer { DeviceId = "pix-1", DeviceName = "Pixel-Lab", WindowsPeerDeviceName = "Desk-Alpha" };
                await using var peer2 = new LoopbackMockPeer { DeviceId = "pix-2", DeviceName = "Pixel-Two", WindowsPeerDeviceName = "Desk-Alpha" };
                await peer1.StartAsync(ct);
                await peer2.StartAsync(ct);

                var here = await SuiteHelpers.DiscoverWindowsOverUdpAsync(peer1.UdpPort, "pix-1", "Pixel-Lab", ct);
                CheckRunner.AssertEqual("Desk-Alpha", here.DeviceName, "Custom Windows display name mismatch");

                using var http = new HttpClient();
                var h1 = JsonSerializer.Deserialize<HelloResponse>(await http.GetStringAsync($"{peer1.BaseHttpUrl}/hello", ct), SuiteHelpers.JsonOpts)!;
                var h2 = JsonSerializer.Deserialize<HelloResponse>(await http.GetStringAsync($"{peer2.BaseHttpUrl}/hello", ct), SuiteHelpers.JsonOpts)!;
                CheckRunner.AssertEqual("Pixel-Lab", h1.Device, "Peer 1 display name mismatch");
                CheckRunner.AssertEqual("Pixel-Two", h2.Device, "Peer 2 display name mismatch");

                await SuiteHelpers.SendUdpConnectSignalAsync(peer1.UdpPort, new ConnectToAndroidMsg
                {
                    TargetDeviceId = here.DeviceId,
                    AndroidDeviceId = "pix-1",
                    AndroidDeviceName = "Pixel-Lab",
                    AndroidPort = peer1.HttpPort,
                    Protocol = "3.0"
                }, ct);
                var dl = DateTime.UtcNow.AddSeconds(2);
                while (peer1.ReceivedConnectSignals.IsEmpty && DateTime.UtcNow < dl)
                    await Task.Delay(20, ct);
                CheckRunner.AssertEqual(peer1.HttpPort, peer1.ReceivedConnectSignals.First().AndroidPort, "Target port mismatch");

                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "T4-07 Win picker + settings + downloader",
                    "AvailableDevices", "DeviceDisplayName", "FileDownloader");
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "T4-07 Android discovery + display name",
                    "WindowsHere", "DisplayName");
                return "Multi-device picker, custom display names, UDP connect signal, and downloader verified";
            }));

        results.Add(await CheckRunner.RunAsync("T4-08", TierName, "F2+F3+F4+F5",
            "Android API 26 compatibility, manifest hardening, WarnSwitchToHotspot & /upload bounds audit",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradleText = repoContext.ReadText(@"android\app\build.gradle.kts");
                CheckRunner.AssertTrue(Regex.IsMatch(gradleText, @"\bminSdk\s*=\s*26\b"), "minSdk must be 26");
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                CheckRunner.AssertTrue(gradle.Command?.Succeeded == true && gradle.Failures == 0 && gradle.Errors == 0,
                    "Android assembleDebug + testDebugUnitTest failed");
                var lintCmd = await SuiteHelpers.RunAndroidLintAsync(repoContext, options.GradleOffline, ct);
                CheckRunner.AssertTrue(lintCmd.Succeeded, $"Android lintDebug failed: {lintCmd.StdErr}");
                CheckRunner.AssertTrue(gradle.MergedManifestPath != null, "Merged manifest missing");
                var mDoc = XDocument.Load(gradle.MergedManifestPath!);
                CheckRunner.AssertEqual("26", mDoc.Root?.Element("uses-sdk")?.Attribute(AndroidNs + "minSdkVersion")?.Value, "minSdkVersion!=26");
                CheckRunner.AssertEqual("false", mDoc.Root?.Element("application")?.Attribute(AndroidNs + "allowBackup")?.Value, "allowBackup!=false");
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "T4-08 Storage + Share + Upload",
                    "StoragePreferencesTest", "FileTransferPreFlightAndShareFlowTest", "UploadValidationAndBoundsTest");
                return $"Android API 26, allowBackup=false, lintDebug, and {gradle.TotalTests} JUnit tests passed";
            }));

        results.Add(await CheckRunner.RunAsync("T4-09", TierName, "F7+F10+F15+F16",
            "Windows UI responsiveness, frozen brush safety, Settings/Available Devices UI & zero-MSIX audit",
            TestScope.RepoAssertion, options, async () =>
            {
                var mainCs = SuiteHelpers.StripCSharpComments(repoContext.ReadText(@"windows\WindowsAgent\MainWindow.xaml.cs"));
                CheckRunner.AssertEqual(0, Regex.Matches(mainCs, @"\bDispatcher\.Invoke\s*\(").Count,
                    "Blocking Dispatcher.Invoke remains in MainWindow.xaml.cs");
                var withoutCreate = Regex.Replace(mainCs, @"CreateFrozenBrush[\s\S]*?\}", "");
                CheckRunner.AssertEqual(0, Regex.Matches(withoutCreate, @"new\s+SolidColorBrush\s*\(").Count,
                    "Unfrozen SolidColorBrush allocation remains in MainWindow.xaml.cs");

                var winXaml = SuiteHelpers.ReadCombinedSource(repoContext, @"windows\WindowsAgent", ".xaml", false);
                var andUi = SuiteHelpers.ReadCombinedSource(repoContext, @"android\app\src\main\java\com\example\devicesync\ui", ".kt");
                CheckRunner.AssertTrue(winXaml.Contains("Settings", StringComparison.OrdinalIgnoreCase) &&
                    winXaml.Contains("Available Devices", StringComparison.OrdinalIgnoreCase),
                    "Windows UI missing Settings or Available Devices");
                CheckRunner.AssertTrue(andUi.Contains("Settings", StringComparison.OrdinalIgnoreCase) &&
                    andUi.Contains("Available Devices", StringComparison.OrdinalIgnoreCase),
                    "Android UI missing Settings or Available Devices");

                var tracked = await repoContext.GetTrackedFilesAsync(ct);
                CheckRunner.AssertTrue(!tracked.Any(f => f.EndsWith(".appxmanifest", StringComparison.OrdinalIgnoreCase) ||
                    f.EndsWith(".msix", StringComparison.OrdinalIgnoreCase)),
                    "MSIX packaging files are forbidden");
                return "UI responsiveness, frozen brushes, Settings/Picker UI, and zero-MSIX verified";
            }));

        results.Add(await CheckRunner.RunAsync("T4-10", TierName, "F1+F17",
            "Final repository hygiene, EXPANSION_PLAN.md completeness & zero A2A/W2W implementation diff audit",
            TestScope.RepoAssertion, options, async () =>
            {
                CheckRunner.AssertEqual("bug-fixes", await repoContext.GetCurrentBranchAsync(ct), "Active branch must be bug-fixes");
                CheckRunner.AssertTrue(repoContext.FileExists("README.md") && repoContext.FileExists("POWERSHELL_GUIDE.md"),
                    "README.md and POWERSHELL_GUIDE.md must remain");
                CheckRunner.AssertTrue(!repoContext.FileExists("AGENTS.md") && !repoContext.FileExists("instructions.md"),
                    "AGENTS.md and instructions.md must be removed");
                CheckRunner.AssertTrue(!repoContext.DirectoryExists(@".agents\teamwork"),
                    ".agents/teamwork must not exist inside repo");

                var planPath = SuiteHelpers.FindExpansionPlanPath(repoContext)
                    ?? throw new CheckAssertionException("EXPANSION_PLAN.md missing");
                var plan = File.ReadAllText(planPath, Encoding.UTF8);
                CheckRunner.AssertTrue(
                    (plan.Contains("Android-to-Android", StringComparison.OrdinalIgnoreCase) || plan.Contains("Android to Android", StringComparison.OrdinalIgnoreCase)) &&
                    (plan.Contains("Windows-to-Windows", StringComparison.OrdinalIgnoreCase) || plan.Contains("Windows to Windows", StringComparison.OrdinalIgnoreCase)) &&
                    plan.Contains("clipboard", StringComparison.OrdinalIgnoreCase) &&
                    plan.Contains("file", StringComparison.OrdinalIgnoreCase),
                    "EXPANSION_PLAN.md incomplete");

                var diff = await repoContext.RunGitAsync("diff main -- windows/ android/", ct);
                CheckRunner.AssertTrue(!diff.StdOut.Contains("AndroidToAndroid", StringComparison.OrdinalIgnoreCase) &&
                    !diff.StdOut.Contains("WindowsToWindows", StringComparison.OrdinalIgnoreCase),
                    "git diff contains forbidden A2A/W2W implementation code");
                return "Final repo hygiene, EXPANSION_PLAN.md, and zero A2A/W2W diff verified";
            }));

        return results;
    }
}
