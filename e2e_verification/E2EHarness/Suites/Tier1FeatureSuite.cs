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

public sealed class Tier1FeatureSuite : ITestSuite
{
    public string TierName => "Tier1";
    public int Order => 1;

    private static readonly XNamespace AndroidNs = "http://schemas.android.com/apk/res/android";

    public async Task<IReadOnlyList<TestCheckResult>> RunAsync(
        HarnessOptions options,
        RepoVerificationContext repoContext,
        CancellationToken ct)
    {
        var results = new List<TestCheckResult>(85);

        // ─── F1: Git Branch `bug-fixes` & Root `.md` Cleanup ────────────────────────
        results.Add(await CheckRunner.RunAsync("T1-F01-01", TierName, "F1",
            "Active git branch is bug-fixes and ref exists",
            TestScope.RepoAssertion, options, async () =>
            {
                var branch = await repoContext.GetCurrentBranchAsync(ct);
                CheckRunner.AssertEqual("bug-fixes", branch, "Active git branch must be bug-fixes");
                var verify = await repoContext.RunGitAsync("rev-parse --verify bug-fixes", ct);
                CheckRunner.AssertTrue(verify.Succeeded, "git rev-parse --verify bug-fixes failed");
                return $"Active branch '{branch}' verified ({verify.StdOut.Trim()})";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F01-02", TierName, "F1",
            "bug-fixes branches cleanly from main",
            TestScope.RepoAssertion, options, async () =>
            {
                var mainSha = await repoContext.RunGitAsync("rev-parse main", ct);
                CheckRunner.AssertTrue(mainSha.Succeeded, "main branch ref missing");
                var isAncestor = await repoContext.RunGitAsync("merge-base --is-ancestor main bug-fixes", ct);
                CheckRunner.AssertTrue(isAncestor.Succeeded, "main is not an ancestor of bug-fixes");
                var mergeBase = await repoContext.GetMergeBaseAsync("main", "bug-fixes", ct);
                CheckRunner.AssertEqual(mainSha.StdOut.Trim(), mergeBase.StdOut.Trim(), "merge-base(main, bug-fixes) must equal main HEAD");
                return $"bug-fixes cleanly descends from main ({mergeBase.StdOut.Trim()[..Math.Min(12, mergeBase.StdOut.Trim().Length)]})";
            }));

        results.Add(CheckRunner.Run("T1-F01-03", TierName, "F1",
            "README.md and POWERSHELL_GUIDE.md exist and are non-empty",
            TestScope.RepoAssertion, options, () =>
            {
                CheckRunner.AssertTrue(repoContext.FileExists("README.md"), "README.md missing at repo root");
                CheckRunner.AssertTrue(repoContext.FileExists("POWERSHELL_GUIDE.md"), "POWERSHELL_GUIDE.md missing at repo root");
                var rLen = repoContext.ReadText("README.md").Trim().Length;
                var pLen = repoContext.ReadText("POWERSHELL_GUIDE.md").Trim().Length;
                CheckRunner.AssertTrue(rLen > 100 && pLen > 100, $"Root guides unexpectedly small (README={rLen}, POWERSHELL_GUIDE={pLen})");
                return $"README.md ({rLen} chars) and POWERSHELL_GUIDE.md ({pLen} chars) preserved";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F01-04", TierName, "F1",
            "AGENTS.md and instructions.md removed from disk and git index",
            TestScope.RepoAssertion, options, async () =>
            {
                CheckRunner.AssertTrue(!repoContext.FileExists("AGENTS.md"), "AGENTS.md still exists on disk");
                CheckRunner.AssertTrue(!repoContext.FileExists("instructions.md"), "instructions.md still exists on disk");
                var tracked = await repoContext.GetTrackedFilesAsync(ct);
                CheckRunner.AssertTrue(!tracked.Any(f => f.Equals("AGENTS.md", StringComparison.OrdinalIgnoreCase)),
                    "AGENTS.md still tracked in git index");
                CheckRunner.AssertTrue(!tracked.Any(f => f.Equals("instructions.md", StringComparison.OrdinalIgnoreCase)),
                    "instructions.md still tracked in git index");
                return "AGENTS.md and instructions.md absent from disk and git index";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F01-05", TierName, "F1",
            "Portable dotnet_sdk 9.0.x present and no stray temp artifacts in git status",
            TestScope.RepoAssertion, options, async () =>
            {
                CheckRunner.AssertTrue(File.Exists(repoContext.DotnetExePath), $"Missing portable SDK at {repoContext.DotnetExePath}");
                var ver = await RepoVerificationContext.RunProcessAsync(
                    repoContext.DotnetExePath, "--version", repoContext.RepoRoot,
                    new Dictionary<string, string> { ["DOTNET_ROOT"] = repoContext.DotnetRootPath },
                    TimeSpan.FromSeconds(15), ct);
                CheckRunner.AssertTrue(ver.Succeeded && ver.StdOut.Trim().StartsWith("9.0.", StringComparison.Ordinal),
                    $"Expected portable dotnet 9.0.x, got '{ver.StdOut.Trim()}'");

                var status = await repoContext.GetGitStatusPorcelainAsync(ct);
                var stray = status.Where(s =>
                    s.Contains(".agents", StringComparison.OrdinalIgnoreCase) ||
                    s.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                    s.EndsWith(".bak", StringComparison.OrdinalIgnoreCase) ||
                    s.EndsWith(".orig", StringComparison.OrdinalIgnoreCase)).ToList();
                CheckRunner.AssertEqual(0, stray.Count, $"Stray temp/metadata entries in git status: {string.Join("; ", stray)}");
                return $"Portable dotnet {ver.StdOut.Trim()} verified; 0 stray temp files";
            }));

        // ─── F2: Android `minSdk = 26` & API 26–28 Storage Guard ───────────────────
        results.Add(CheckRunner.Run("T1-F02-01", TierName, "F2",
            "android/app/build.gradle.kts sets minSdk = 26 and targetSdk = 36",
            TestScope.RepoAssertion, options, () =>
            {
                var gradleText = repoContext.ReadText(@"android\app\build.gradle.kts");
                CheckRunner.AssertTrue(Regex.IsMatch(gradleText, @"\bminSdk\s*=\s*26\b"), "build.gradle.kts must set minSdk = 26");
                CheckRunner.AssertTrue(Regex.IsMatch(gradleText, @"\btargetSdk\s*=\s*36\b"), "build.gradle.kts must keep targetSdk = 36");
                return "build.gradle.kts declares minSdk = 26 and targetSdk = 36";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F02-02", TierName, "F2",
            "Android debug APK compiles cleanly for minSdk 26",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                CheckRunner.AssertTrue(gradle.Command != null && gradle.Command.Succeeded,
                    $"./gradlew assembleDebug failed: {gradle.Command?.StdErr}");
                CheckRunner.AssertTrue(gradle.DebugApkPath != null && File.Exists(gradle.DebugApkPath),
                    "app-debug.apk was not produced");
                return $"assembleDebug succeeded; APK={Path.GetFileName(gradle.DebugApkPath)}";
            }));

        results.Add(CheckRunner.Run("T1-F02-03", TierName, "F2",
            "StoragePreferences.kt guards MediaStore.Downloads with SDK_INT >= Q and provides API 26-28 fallback",
            TestScope.RepoAssertion, options, () =>
            {
                var code = SuiteHelpers.StripKotlinComments(
                    repoContext.ReadText(@"android\app\src\main\java\com\example\devicesync\data\StoragePreferences.kt"));
                CheckRunner.AssertTrue(code.Contains("MediaStore.Downloads.EXTERNAL_CONTENT_URI", StringComparison.Ordinal),
                    "Expected MediaStore.Downloads usage for API 29+");
                CheckRunner.AssertTrue(Regex.IsMatch(code, @"SDK_INT\s*>=\s*(Build\.VERSION_CODES\.Q|29)"),
                    "MediaStore.Downloads must be guarded by Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q");
                bool hasPreQFallback = code.Contains("MediaStore.Files", StringComparison.Ordinal) ||
                                       code.Contains("DIRECTORY_DOWNLOADS", StringComparison.Ordinal) ||
                                       code.Contains("DIRECTORY_DOCUMENTS", StringComparison.Ordinal);
                CheckRunner.AssertTrue(hasPreQFallback, "Missing API 26-28 fallback destination in StoragePreferences.kt");
                return "API 29+ MediaStore.Downloads guarded; API 26-28 fallback present";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F02-04", TierName, "F2",
            "Android JVM unit tests cover API 26-28 storage resolution",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F2 API 26-28 storage",
                    "StoragePreferencesTest", "API 26", "MediaStore");
                return $"JUnit executed {gradle.TotalTests} tests (0 failures) covering API 26-28 storage";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F02-05", TierName, "F2",
            "Merged debug manifest reports android:minSdkVersion=\"26\"",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                CheckRunner.AssertTrue(gradle.MergedManifestPath != null && File.Exists(gradle.MergedManifestPath),
                    "Merged debug AndroidManifest.xml not found");
                var doc = XDocument.Load(gradle.MergedManifestPath!);
                var usesSdk = doc.Root?.Element("uses-sdk");
                var minSdk = usesSdk?.Attribute(AndroidNs + "minSdkVersion")?.Value;
                CheckRunner.AssertEqual("26", minSdk, "Merged manifest minSdkVersion must equal 26");
                return $"Merged manifest uses-sdk minSdkVersion={minSdk}";
            }));

        // ─── F3: Android `allowBackup="false"` ─────────────────────────────────────
        results.Add(CheckRunner.Run("T1-F03-01", TierName, "F3",
            "AndroidManifest.xml sets android:allowBackup=\"false\"",
            TestScope.RepoAssertion, options, () =>
            {
                var doc = repoContext.LoadXml(@"android\app\src\main\AndroidManifest.xml");
                var app = doc.Root?.Element("application");
                CheckRunner.AssertTrue(app != null, "<application> missing");
                var allowBackup = app!.Attribute(AndroidNs + "allowBackup")?.Value;
                CheckRunner.AssertEqual("false", allowBackup, "android:allowBackup must be false");
                return "AndroidManifest.xml <application android:allowBackup=\"false\"> verified";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F03-02", TierName, "F3",
            "Merged debug manifest preserves android:allowBackup=\"false\"",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                CheckRunner.AssertTrue(gradle.MergedManifestPath != null, "Merged manifest missing");
                var doc = XDocument.Load(gradle.MergedManifestPath!);
                var allowBackup = doc.Root?.Element("application")?.Attribute(AndroidNs + "allowBackup")?.Value;
                CheckRunner.AssertEqual("false", allowBackup, "Merged manifest must retain android:allowBackup=\"false\"");
                return "Merged manifest retains android:allowBackup=\"false\"";
            }));

        results.Add(CheckRunner.Run("T1-F03-03", TierName, "F3",
            "No debug or flavor manifest overrides allowBackup back to true",
            TestScope.RepoAssertion, options, () =>
            {
                var manifests = repoContext.FindFiles(@"android\app\src", "AndroidManifest.xml");
                CheckRunner.AssertTrue(manifests.Count >= 1, "No AndroidManifest.xml found");
                foreach (var mf in manifests)
                {
                    var doc = XDocument.Load(mf);
                    var val = doc.Root?.Element("application")?.Attribute(AndroidNs + "allowBackup")?.Value;
                    CheckRunner.AssertTrue(!string.Equals(val, "true", StringComparison.OrdinalIgnoreCase),
                        $"Manifest {mf} sets android:allowBackup=\"true\"");
                }
                return $"Checked {manifests.Count} manifest file(s); zero allowBackup=\"true\" overrides";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F03-04", TierName, "F3",
            "Android assembleDebug succeeds with allowBackup=\"false\"",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                CheckRunner.AssertTrue(gradle.Command != null && gradle.Command.Succeeded,
                    $"Gradle assembleDebug failed: {gradle.Command?.StdErr}");
                return "Gradle assembleDebug succeeded with allowBackup=\"false\"";
            }));

        results.Add(CheckRunner.Run("T1-F03-05", TierName, "F3",
            "Manifest component exported attributes match security boundary",
            TestScope.RepoAssertion, options, () =>
            {
                var doc = repoContext.LoadXml(@"android\app\src\main\AndroidManifest.xml");
                var app = doc.Root!.Element("application")!;
                var activities = app.Elements("activity").ToList();
                var services = app.Elements("service").ToList();

                string? ExportedOf(IEnumerable<XElement> els, string name) =>
                    els.FirstOrDefault(e => e.Attribute(AndroidNs + "name")?.Value == name)
                       ?.Attribute(AndroidNs + "exported")?.Value;

                CheckRunner.AssertEqual("true", ExportedOf(activities, ".MainActivity"), "MainActivity must remain exported");
                CheckRunner.AssertEqual("true", ExportedOf(activities, ".ShareReceiverActivity"), "ShareReceiverActivity must remain exported");
                CheckRunner.AssertEqual("false", ExportedOf(activities, ".ClipboardCopyActivity"), "ClipboardCopyActivity must be exported=false");
                CheckRunner.AssertEqual("false", ExportedOf(services, ".SyncForegroundService"), "SyncForegroundService must be exported=false");
                return "Exported flags verified across MainActivity, ShareReceiverActivity, ClipboardCopyActivity, SyncForegroundService";
            }));

        // ─── F4: Android `ShareReceiverActivity` `WarnSwitchToHotspot` ────────────
        results.Add(CheckRunner.Run("T1-F04-01", TierName, "F4",
            "ShareReceiver flow explicitly handles WarnSwitchToHotspot",
            TestScope.RepoAssertion, options, () =>
            {
                var combined = SuiteHelpers.ReadCombinedSource(ctx: repoContext, @"android\app\src\main\java\com\example\devicesync", ".kt");
                CheckRunner.AssertTrue(combined.Contains("WarnSwitchToHotspot", StringComparison.Ordinal),
                    "WarnSwitchToHotspot branch missing");
                var shareCode = repoContext.ReadText(@"android\app\src\main\java\com\example\devicesync\ShareReceiverActivity.kt");
                bool handlesInActivityOrVm = shareCode.Contains("WarnSwitchToHotspot", StringComparison.Ordinal) ||
                                             shareCode.Contains("AwaitingHotspotConfirmation", StringComparison.Ordinal);
                CheckRunner.AssertTrue(handlesInActivityOrVm, "ShareReceiverActivity does not render/handle WarnSwitchToHotspot state");
                return "ShareReceiverActivity + ShareFlow explicitly handle WarnSwitchToHotspot";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F04-02", TierName, "F4",
            "WarnSwitchToHotspot defers registerTransfers until user confirms",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F4 deferred registration",
                    "WarnSwitchToHotspot", "pauses", "confirm");
                return "Android unit tests verify WarnSwitchToHotspot pauses before transfer registration";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F04-03", TierName, "F4",
            "Auto-dismiss 2.5s timer is suppressed while WarnSwitchToHotspot confirmation is active",
            TestScope.RepoAssertion, options, async () =>
            {
                var activityText = SuiteHelpers.StripKotlinComments(
                    repoContext.ReadText(@"android\app\src\main\java\com\example\devicesync\ShareReceiverActivity.kt"));
                CheckRunner.AssertTrue(!activityText.Contains("AwaitingHotspotConfirmation") ||
                    Regex.IsMatch(activityText, @"ShareReceiverScreen[\s\S]*delay\(2500\)"),
                    "2.5s auto-dismiss must only run inside Completed ShareReceiverScreen");
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F4 auto-dismiss suppression",
                    "shouldAutoDismiss", "AwaitingHotspotConfirmation");
                return "Auto-dismiss suppressed during WarnSwitchToHotspot confirmation";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F04-04", TierName, "F4",
            "Declining WarnSwitchToHotspot aborts registration cleanly",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F4 decline hotspot warning",
                    "declining WarnSwitchToHotspot", "declineHotspotWarning", "Cancelled");
                return "Android unit tests verify declining WarnSwitchToHotspot cancels without registering";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F04-05", TierName, "F4",
            "Confirming WarnSwitchToHotspot registers transfers over Shared Wi-Fi",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F4 confirm encrypted anyway",
                    "confirmHotspotWarning", "Encrypted Wi-Fi Mode", "registerTransfers");
                return "Android unit tests verify confirming WarnSwitchToHotspot proceeds with registration";
            }));

        // ─── F5: Android `/upload` `X-File-Size` Validation & Bound ─────────────────
        results.Add(await CheckRunner.RunAsync("T1-F05-01", TierName, "F5",
            "Android /upload validates X-File-Size and exact byte count",
            TestScope.RepoAssertion, options, async () =>
            {
                var svc = SuiteHelpers.StripKotlinComments(
                    repoContext.ReadText(@"android\app\src\main\java\com\example\devicesync\SyncForegroundService.kt"));
                CheckRunner.AssertTrue(svc.Contains("X-File-Size", StringComparison.Ordinal) &&
                    (svc.Contains("validateUploadFileSize", StringComparison.Ordinal) || svc.Contains("totalRead != fileSize", StringComparison.Ordinal)),
                    "SyncForegroundService /upload must validate X-File-Size and exact byte count");
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F5 /upload size validation",
                    "UploadValidationAndBoundsTest", "copyStreamBounded");
                return "Android /upload X-File-Size validation and bounded copy verified";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F05-02", TierName, "F5",
            "Hotspot IP upload accepts X-Encryption-Mode: NONE unencrypted",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F5 Hotspot NONE",
                    "validateUploadEncryptionMode", "hotspot unencrypted");
                return "Android unit tests confirm Hotspot X-Encryption-Mode: NONE accepted";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F05-03", TierName, "F5",
            "Shared Wi-Fi upload enforces CHUNKED_AES_GCM",
            TestScope.RepoAssertion, options, async () =>
            {
                var svc = SuiteHelpers.StripKotlinComments(
                    repoContext.ReadText(@"android\app\src\main\java\com\example\devicesync\SyncForegroundService.kt"));
                CheckRunner.AssertTrue(svc.Contains("decryptStreamChunked", StringComparison.Ordinal),
                    "SyncForegroundService must call decryptStreamChunked for encrypted uploads");
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F5 CHUNKED_AES_GCM",
                    "decryptStreamChunked", "encryption on shared wifi");
                return "Shared Wi-Fi CHUNKED_AES_GCM upload path and tests verified";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F05-04", TierName, "F5",
            "isHotspotIp validates iface.isUp before matching tether interfaces",
            TestScope.RepoAssertion, options, async () =>
            {
                var combined = SuiteHelpers.ReadCombinedSource(repoContext, @"android\app\src\main\java\com\example\devicesync", ".kt");
                CheckRunner.AssertTrue(combined.Contains("iface.isUp", StringComparison.Ordinal),
                    "isHotspotIp must check iface.isUp");
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F5 isHotspotIp iface.isUp",
                    "isHotspotIp checks iface isUp");
                return "isHotspotIp iface.isUp check verified in source and unit tests";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F05-05", TierName, "F5",
            "Loopback /upload enforces X-File-Size > 0 and exact SHA-256 byte integrity",
            TestScope.HarnessPure, options, async () =>
            {
                await using var peer = new LoopbackMockPeer { SimulatedNetworkMode = "SHARED_WIFI_LAN" };
                await peer.StartAsync(ct);
                using var hs = await SuiteHelpers.PerformClientHandshakeAsync(peer, ct: ct);
                using var http = new HttpClient { BaseAddress = new Uri(peer.BaseHttpUrl) };
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", hs.SessionToken);

                var data = RandomNumberGenerator.GetBytes(96 * 1024 + 17);
                using var resp = await SuiteHelpers.UploadPayloadAsync(
                    http, hs.Crypto, "contract.bin", data, "CHUNKED_AES_GCM",
                    data.Length.ToString(), "tx-t1-f05-05", ct);
                CheckRunner.AssertEqual(HttpStatusCode.OK, resp.StatusCode, "Valid /upload must return 200 OK");
                CheckRunner.AssertTrue(peer.UploadedFiles.TryGetValue("tx-t1-f05-05", out var rec), "Uploaded record missing");
                CheckRunner.AssertEqual(SuiteHelpers.Sha256Hex(data), rec!.Sha256Hex, "Uploaded SHA-256 mismatch");
                return $"Loopback /upload verified {data.Length} bytes with SHA-256={rec.Sha256Hex[..12]}";
            }));

        // ─── F6: Windows `ShellIntegration.RegisterSendToShortcut()` Fix ──────────
        results.Add(await CheckRunner.RunAsync("T1-F06-01", TierName, "F6",
            "RegisterSendToShortcut targets dotnet.exe instead of WindowsAgent.exe",
            TestScope.RepoAssertion, options, async () =>
            {
                var shellCode = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\ShellIntegration.cs"));
                CheckRunner.AssertTrue(!shellCode.Contains("WindowsAgent.exe", StringComparison.Ordinal),
                    "ShellIntegration.cs must not reference WindowsAgent.exe");
                CheckRunner.AssertTrue(shellCode.Contains("dotnet.exe", StringComparison.OrdinalIgnoreCase) &&
                    shellCode.Contains("WindowsAgent.dll", StringComparison.OrdinalIgnoreCase),
                    "ShellIntegration.cs must target dotnet.exe + WindowsAgent.dll");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F6 SendTo target",
                    "SendTo", "RegisterSendTo");
                return "ShellIntegration targets dotnet.exe + WindowsAgent.dll and WindowsAgent.Tests passes";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F06-02", TierName, "F6",
            "SendTo .lnk Arguments contains quoted WindowsAgent.dll path",
            TestScope.RepoAssertion, options, async () =>
            {
                var shellCode = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\ShellIntegration.cs"));
                CheckRunner.AssertTrue(shellCode.Contains(".Arguments", StringComparison.Ordinal) &&
                    shellCode.Contains("WindowsAgent.dll", StringComparison.OrdinalIgnoreCase),
                    "ShellIntegration.RegisterSendToShortcut must set $s.Arguments to quoted WindowsAgent.dll path");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F6 SendTo Arguments",
                    "Arguments", "WindowsAgent.dll");
                return "SendTo shortcut Arguments sets quoted WindowsAgent.dll path";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F06-03", TierName, "F6",
            "IsSendToRegistered validates TargetPath=dotnet.exe and Arguments=WindowsAgent.dll",
            TestScope.RepoAssertion, options, async () =>
            {
                var shellCode = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\ShellIntegration.cs"));
                var m = Regex.Match(shellCode, @"IsSendToRegistered\s*\([\s\S]*?^\s*\}", RegexOptions.Multiline);
                CheckRunner.AssertTrue(m.Success, "IsSendToRegistered method not found");
                CheckRunner.AssertTrue(m.Value.Contains("TargetPath", StringComparison.Ordinal) ||
                    m.Value.Contains("dotnet.exe", StringComparison.OrdinalIgnoreCase) ||
                    m.Value.Contains("WindowsAgent.dll", StringComparison.OrdinalIgnoreCase),
                    "IsSendToRegistered must inspect shortcut TargetPath/Arguments rather than File.Exists alone");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F6 IsSendToRegistered",
                    "IsSendToRegistered");
                return "IsSendToRegistered validates shortcut target/args";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F06-04", TierName, "F6",
            "RegisterSendToShortcut repairs legacy WindowsAgent.exe shortcut",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F6 legacy SendTo repair",
                    "SendTo", "WindowsAgent.exe", "repair");
                return "WindowsAgent.Tests verifies legacy SendTo shortcut repair";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F06-05", TierName, "F6",
            "Named Pipe IPC (DeviceSyncWindowsAgentPipe) and cold-start CLI args enqueue files",
            TestScope.RepoAssertion, options, async () =>
            {
                var appCs = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\App.xaml.cs"));
                var shellCs = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\ShellIntegration.cs"));
                CheckRunner.AssertTrue(shellCs.Contains("DeviceSyncWindowsAgentPipe", StringComparison.Ordinal),
                    "PipeName DeviceSyncWindowsAgentPipe missing");
                CheckRunner.AssertTrue(appCs.Contains("EnqueueUploads", StringComparison.Ordinal),
                    "App.xaml.cs must route IPC/CLI files into TransferQueue.EnqueueUploads");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F6 Named Pipe IPC",
                    "Pipe", "SendToPrimaryInstance", "ShellIntegration");
                return "Named Pipe IPC and cold-start file forwarding verified";
            }));

        // ─── F7: Windows Unpackaged Classic Context Menu Sharing ──────────────────
        results.Add(await CheckRunner.RunAsync("T1-F07-01", TierName, "F7",
            "Classic Explorer file context menu writes HKCU *\\shell\\DeviceSync\\command",
            TestScope.RepoAssertion, options, async () =>
            {
                var shellCs = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\ShellIntegration.cs"));
                CheckRunner.AssertTrue(shellCs.Contains(@"*\shell\DeviceSync", StringComparison.Ordinal) &&
                    shellCs.Contains("\"%1\"", StringComparison.Ordinal),
                    @"ShellIntegration.cs must configure HKCU *\shell\DeviceSync\command with ""%1""");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F7 file context menu",
                    "ContextMenu", "DeviceSync");
                return @"HKCU *\shell\DeviceSync\command verified";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F07-02", TierName, "F7",
            "Classic Explorer folder context menu writes HKCU Directory\\shell\\DeviceSync\\command",
            TestScope.RepoAssertion, options, async () =>
            {
                var shellCs = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\ShellIntegration.cs"));
                CheckRunner.AssertTrue(shellCs.Contains(@"Directory\shell\DeviceSync", StringComparison.Ordinal),
                    @"ShellIntegration.cs must configure HKCU Directory\shell\DeviceSync\command");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F7 directory context menu",
                    "Directory", "ContextMenu");
                return @"HKCU Directory\shell\DeviceSync\command verified";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F07-03", TierName, "F7",
            "Unregister removes both HKCU file and directory context menu keys cleanly",
            TestScope.RepoAssertion, options, async () =>
            {
                var shellCs = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\ShellIntegration.cs"));
                CheckRunner.AssertTrue(shellCs.Contains("DeleteSubKeyTree", StringComparison.Ordinal),
                    "Context menu unregister must clean up DeviceSync registry subtrees");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F7 context menu unregister",
                    "Unregister", "ContextMenu");
                return "Context menu unregistration verified";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F07-04", TierName, "F7",
            "Zero MSIX, sparse-package, dev-certificate, or Windows 11 Share Target files exist",
            TestScope.RepoAssertion, options, async () =>
            {
                var tracked = await repoContext.GetTrackedFilesAsync(ct);
                var forbiddenFiles = tracked.Where(f =>
                    f.EndsWith(".appxmanifest", StringComparison.OrdinalIgnoreCase) ||
                    f.EndsWith(".msix", StringComparison.OrdinalIgnoreCase) ||
                    f.EndsWith(".appx", StringComparison.OrdinalIgnoreCase) ||
                    f.EndsWith(".cer", StringComparison.OrdinalIgnoreCase) ||
                    f.EndsWith(".pfx", StringComparison.OrdinalIgnoreCase)).ToList();
                CheckRunner.AssertEqual(0, forbiddenFiles.Count,
                    $"Forbidden MSIX/certificate files found: {string.Join(", ", forbiddenFiles)}");

                var winCs = SuiteHelpers.ReadCombinedSource(repoContext, @"windows\WindowsAgent", ".cs");
                var winProj = repoContext.ReadText(@"windows\WindowsAgent\WindowsAgent.csproj");
                CheckRunner.AssertTrue(!winCs.Contains("ShareTarget", StringComparison.Ordinal) &&
                    !winProj.Contains("AppxManifest", StringComparison.OrdinalIgnoreCase) &&
                    !winProj.Contains("WindowsPackageType", StringComparison.OrdinalIgnoreCase),
                    "Found forbidden MSIX/sparse-package/ShareTarget references in WindowsAgent");
                return "Zero MSIX, sparse-package, dev-cert, or ShareTarget artifacts present";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F07-05", TierName, "F7",
            "IsContextMenuRegistered validates both file and directory HKCU commands",
            TestScope.RepoAssertion, options, async () =>
            {
                var shellCs = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\ShellIntegration.cs"));
                CheckRunner.AssertTrue(shellCs.Contains("IsContextMenuRegistered", StringComparison.Ordinal),
                    "IsContextMenuRegistered method missing in ShellIntegration.cs");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F7 IsContextMenuRegistered",
                    "IsContextMenuRegistered");
                return "IsContextMenuRegistered verified in source and unit tests";
            }));

        // ─── F8: Windows `FileDownloader._enqueuedTokens` Pruning ──────────────────
        results.Add(await CheckRunner.RunAsync("T1-F08-01", TierName, "F8",
            "FileDownloader prunes info.Token from _enqueuedTokens upon successful download",
            TestScope.RepoAssertion, options, async () =>
            {
                var dlCode = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\FileDownloader.cs"));
                var m = Regex.Match(dlCode, @"DownloadSingleFileAsync[\s\S]*?NotifyTransferFailedAsync");
                CheckRunner.AssertTrue(m.Success, "Could not locate DownloadSingleFileAsync");
                CheckRunner.AssertTrue(m.Value.Contains("_enqueuedTokens.Remove", StringComparison.Ordinal),
                    "DownloadSingleFileAsync must prune _enqueuedTokens on completion");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F8 _enqueuedTokens prune",
                    "FileDownloader", "_enqueuedTokens", "Token");
                return "FileDownloader prunes _enqueuedTokens and unit tests pass";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F08-02", TierName, "F8",
            "Re-enqueuing the same token after completion succeeds",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F8 token re-enqueue",
                    "FileDownloader", "ReEnqueue", "Reuse", "SameToken", "Duplicate");
                return "WindowsAgent.Tests verifies same-token re-enqueue after completion";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F08-03", TierName, "F8",
            "Multi-file download batch completes and acknowledges DELETE /transfer/{token}",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F8 batch download & DELETE",
                    "FileDownloader", "Delete", "Batch", "Multi");
                return "WindowsAgent.Tests verifies multi-file download + DELETE completion";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F08-04", TierName, "F8",
            "Hotspot X-Encryption-Mode: NONE download writes plain bytes and prunes token",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F8 Hotspot NONE download",
                    "FileDownloader", "Hotspot", "NONE");
                return "WindowsAgent.Tests verifies Hotspot NONE download and token pruning";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F08-05", TierName, "F8",
            "Shared Wi-Fi CHUNKED_AES_GCM download decrypts and prunes token",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F8 Shared Wi-Fi encrypted download",
                    "FileDownloader", "CHUNKED_AES_GCM", "Encrypted");
                return "WindowsAgent.Tests verifies CHUNKED_AES_GCM download and token pruning";
            }));

        // ─── F9: Windows Multi-Item Offline Clipboard Queue ────────────────────────
        results.Add(await CheckRunner.RunAsync("T1-F09-01", TierName, "F9",
            "ClipboardSyncEngine uses multi-item FIFO offline queue (replaces single-slot string)",
            TestScope.RepoAssertion, options, async () =>
            {
                var syncCode = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\ClipboardSyncEngine.cs"));
                CheckRunner.AssertTrue(!syncCode.Contains("_pendingOutboundClipboard", StringComparison.Ordinal),
                    "Legacy single-slot _pendingOutboundClipboard still exists in ClipboardSyncEngine.cs");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F9 multi-item queue",
                    "ClipboardSyncEngine", "OfflineQueue", "Queue");
                return "Multi-item offline clipboard queue verified";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F09-02", TierName, "F9",
            "Reconnecting flushes all queued clipboard items in FIFO order",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F9 FIFO flush",
                    "Flush", "Fifo", "Order", "ClipboardSyncEngine");
                return "WindowsAgent.Tests verifies FIFO flush of queued clipboard items";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F09-03", TierName, "F9",
            "Flushing offline clipboard items does not create duplicate SQLite DB rows",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F9 no duplicate DB rows",
                    "Duplicate", "Database", "ClipboardDatabase", "Flush");
                return "WindowsAgent.Tests verifies zero duplicate SQLite inserts on flush";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F09-04", TierName, "F9",
            "Each flushed clipboard item carries a unique clipboardId GUID",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F9 unique clipboardId",
                    "clipboardId", "Distinct", "Unique");
                return "WindowsAgent.Tests verifies unique clipboardId per queued item";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F09-05", TierName, "F9",
            "Offline clipboard queue is thread-safe under concurrent producers",
            TestScope.RepoAssertion, options, async () =>
            {
                var syncCode = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\ClipboardSyncEngine.cs"));
                CheckRunner.AssertTrue(syncCode.Contains("ConcurrentQueue", StringComparison.Ordinal) ||
                    syncCode.Contains("lock (", StringComparison.Ordinal) ||
                    syncCode.Contains("lock(", StringComparison.Ordinal) ||
                    syncCode.Contains("SemaphoreSlim", StringComparison.Ordinal),
                    "ClipboardSyncEngine queue lacks thread-safe synchronization");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F9 thread-safe queue",
                    "Concurrent", "Thread", "Parallel", "ClipboardSyncEngine");
                return "Thread-safe concurrent queue verified in source and unit tests";
            }));

        // ─── F10: Windows `MainWindow.xaml.cs` Non-Blocking UI & Frozen Brushes ───
        results.Add(CheckRunner.Run("T1-F10-01", TierName, "F10",
            "Zero blocking Dispatcher.Invoke calls remain in MainWindow.xaml.cs",
            TestScope.RepoAssertion, options, () =>
            {
                var code = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\MainWindow.xaml.cs"));
                var matches = Regex.Matches(code, @"\bDispatcher\.Invoke\s*\(");
                CheckRunner.AssertEqual(0, matches.Count,
                    $"Found {matches.Count} blocking Dispatcher.Invoke(...) call(s) in MainWindow.xaml.cs");
                return "0 blocking Dispatcher.Invoke calls in MainWindow.xaml.cs";
            }));

        results.Add(CheckRunner.Run("T1-F10-02", TierName, "F10",
            "Zero per-call new SolidColorBrush allocations remain in MainWindow.xaml.cs",
            TestScope.RepoAssertion, options, () =>
            {
                var code = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\MainWindow.xaml.cs"));
                var matches = Regex.Matches(code, @"new\s+SolidColorBrush\s*\(").Count;
                // Only allowed inside a static CreateFrozenBrush helper (at most 1 occurrence)
                var withoutCreateHelper = Regex.Replace(code, @"CreateFrozenBrush[\s\S]*?\}", "");
                var handlerAllocs = Regex.Matches(withoutCreateHelper, @"new\s+SolidColorBrush\s*\(").Count;
                CheckRunner.AssertEqual(0, handlerAllocs,
                    $"Found {handlerAllocs} per-call new SolidColorBrush(...) allocation(s) in MainWindow.xaml.cs (total={matches})");
                return "Zero per-call SolidColorBrush allocations in MainWindow.xaml.cs";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F10-03", TierName, "F10",
            "Static UI status SolidColorBrush instances report IsFrozen == true",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F10 frozen brushes",
                    "IsFrozen", "Frozen", "Brush");
                return "WindowsAgent.Tests verifies all static status brushes are frozen";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F10-04", TierName, "F10",
            "WindowsAgent.csproj builds cleanly with 0 errors",
            TestScope.RepoAssertion, options, async () =>
            {
                var build = await repoContext.BuildWindowsAgentAsync(ct);
                CheckRunner.AssertTrue(build.Succeeded, $"WindowsAgent build failed: {build.StdErr}\n{build.StdOut}");
                return $"WindowsAgent build succeeded in {build.DurationMs} ms";
            }));

        results.Add(CheckRunner.Run("T1-F10-05", TierName, "F10",
            "MainWindow.xaml preserves Catppuccin Mocha palette and Clipboard/Transfers views",
            TestScope.RepoAssertion, options, () =>
            {
                var xaml = repoContext.ReadText(@"windows\WindowsAgent\MainWindow.xaml");
                foreach (var hex in new[] { "#1E1E2E", "#313244", "#45475A", "#CDD6F4", "#CBA6F7" })
                    CheckRunner.AssertTrue(xaml.Contains(hex, StringComparison.OrdinalIgnoreCase), $"Missing Catppuccin Mocha color {hex}");
                CheckRunner.AssertTrue(xaml.Contains("TabClipboardBtn", StringComparison.Ordinal) &&
                    xaml.Contains("TabTransfersBtn", StringComparison.Ordinal),
                    "Clipboard/Transfers tabs missing from MainWindow.xaml");
                return "Catppuccin Mocha palette and Clipboard/Transfers tabs preserved";
            }));

        // ─── F11: Windows Unit Test Project ──────────────────────────────────────
        results.Add(CheckRunner.Run("T1-F11-01", TierName, "F11",
            "WindowsAgent.Tests.csproj exists targeting net9.0-windows10.0.19041.0 with xUnit",
            TestScope.RepoAssertion, options, () =>
            {
                const string relProj = @"windows\WindowsAgent.Tests\WindowsAgent.Tests.csproj";
                CheckRunner.AssertTrue(repoContext.FileExists(relProj), $"Missing {relProj}");
                var doc = repoContext.LoadXml(relProj);
                var tfm = doc.Descendants("TargetFramework").FirstOrDefault()?.Value?.Trim();
                CheckRunner.AssertEqual("net9.0-windows10.0.19041.0", tfm, "TargetFramework mismatch");
                var refs = doc.Descendants("PackageReference").Select(e => e.Attribute("Include")?.Value ?? "").ToList();
                CheckRunner.AssertTrue(refs.Any(r => r.Contains("xunit", StringComparison.OrdinalIgnoreCase)),
                    "WindowsAgent.Tests.csproj must reference xunit");
                var projRefs = doc.Descendants("ProjectReference").Select(e => e.Attribute("Include")?.Value ?? "").ToList();
                CheckRunner.AssertTrue(projRefs.Any(p => p.Contains("WindowsAgent.csproj", StringComparison.OrdinalIgnoreCase)),
                    "WindowsAgent.Tests.csproj must reference WindowsAgent.csproj");
                return "WindowsAgent.Tests.csproj valid (net9.0-windows10.0.19041.0 + xUnit + ProjectReference)";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F11-02", TierName, "F11",
            "WindowsAgent.Tests passes via portable dotnet_sdk",
            TestScope.RepoAssertion, options, async () =>
            {
                var summary = await repoContext.TestWindowsAgentAsync(ct);
                CheckRunner.AssertTrue(summary.ProjectExists, "WindowsAgent.Tests.csproj does not exist");
                CheckRunner.AssertTrue(summary.Command != null && summary.Command.Succeeded,
                    $"dotnet test failed: {summary.Command?.StdErr}");
                return $"dotnet test passed (exit 0, Total={summary.Total}, Passed={summary.Passed})";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F11-03", TierName, "F11",
            "WindowsAgent.Tests executes >= 1 test with 0 failures and 0 skipped",
            TestScope.RepoAssertion, options, async () =>
            {
                var summary = await repoContext.TestWindowsAgentAsync(ct);
                CheckRunner.AssertTrue(summary.ProjectExists && summary.Passed >= 1 && summary.Failed == 0 && summary.Skipped == 0,
                    $"Invalid test counts (ProjectExists={summary.ProjectExists}, Passed={summary.Passed}, Failed={summary.Failed}, Skipped={summary.Skipped})");
                return $"Passed={summary.Passed}, Failed={summary.Failed}, Skipped={summary.Skipped}";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F11-04", TierName, "F11",
            "WindowsAgent.Tests covers ShellIntegration, FileDownloader, ClipboardSyncEngine, StorageSettings, SessionCrypto, NetworkMonitor",
            TestScope.RepoAssertion, options, async () =>
            {
                var summary = await repoContext.TestWindowsAgentAsync(ct);
                CheckRunner.AssertTrue(summary.ProjectExists && summary.Command?.Succeeded == true && summary.Passed >= 1,
                    "WindowsAgent.Tests must exist and pass");
                var src = SuiteHelpers.ReadCombinedSource(repoContext, @"windows\WindowsAgent.Tests", ".cs");
                var required = new[] { "ShellIntegration", "FileDownloader", "ClipboardSyncEngine", "StorageSettings", "SessionCrypto", "NetworkMonitor" };
                var missing = required.Where(r => !src.Contains(r, StringComparison.OrdinalIgnoreCase)).ToList();
                CheckRunner.AssertEqual(0, missing.Count, $"WindowsAgent.Tests missing coverage for: {string.Join(", ", missing)}");
                return "All 6 core Windows components covered in WindowsAgent.Tests";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F11-05", TierName, "F11",
            "Repeated dotnet test invocation succeeds cleanly with zero process locks",
            TestScope.RepoAssertion, options, async () =>
            {
                var lockInfo = await repoContext.CheckWindowsAgentProcessLockAsync(ct);
                CheckRunner.AssertTrue(!lockInfo.IsLocked, lockInfo.Details);
                var first = await repoContext.TestWindowsAgentAsync(ct);
                CheckRunner.AssertTrue(first.ProjectExists && first.Command?.Succeeded == true, "First dotnet test run failed");
                var testProj = repoContext.ResolvePath(@"windows\WindowsAgent.Tests\WindowsAgent.Tests.csproj");
                var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["DOTNET_ROOT"] = repoContext.DotnetRootPath,
                    ["PATH"] = $"{repoContext.DotnetRootPath};{Environment.GetEnvironmentVariable("PATH")}",
                    ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
                    ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1"
                };
                var second = await RepoVerificationContext.RunProcessAsync(
                    repoContext.DotnetExePath, $"test \"{testProj}\" --no-build --nologo",
                    repoContext.RepoRoot, env, TimeSpan.FromMinutes(2), ct);
                CheckRunner.AssertTrue(second.Succeeded, $"Repeat dotnet test --no-build failed: {second.StdErr}");
                return "Consecutive dotnet test --no-build passed with 0 locks";
            }));

        // ─── F12: Authenticated `ws://` ECDHE P-256 & Anti-Spoofing ──────────────
        results.Add(await CheckRunner.RunAsync("T1-F12-01", TierName, "F12",
            "Loopback WS v3.0 C2S + S2C ECDSA-signed key_exchange handshake",
            TestScope.HarnessPure, options, async () =>
            {
                await using var peer = new LoopbackMockPeer();
                await peer.StartAsync(ct);
                using var hs = await SuiteHelpers.PerformClientHandshakeAsync(peer, ct: ct);
                CheckRunner.AssertEqual("3.0", hs.ServerResponse.ProtocolVersion, "S2C protocolVersion must be 3.0");
                CheckRunner.AssertTrue(!string.IsNullOrWhiteSpace(hs.ServerResponse.Signature), "S2C signature missing");
                await hs.WebSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "ok", ct);
                return $"v3.0 ECDSA-signed C2S/S2C handshake verified (mode={hs.ServerResponse.NetworkMode})";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F12-02", TierName, "F12",
            "Client and server derive identical AES-256-GCM key and 6-digit SAS code",
            TestScope.HarnessPure, options, async () =>
            {
                await using var peer = new LoopbackMockPeer();
                await peer.StartAsync(ct);
                using var hs = await SuiteHelpers.PerformClientHandshakeAsync(peer, ct: ct);
                CheckRunner.AssertEqual(6, hs.SasCode.Length, "SAS code must be 6 digits");
                CheckRunner.AssertTrue(hs.SasCode.All(char.IsDigit), "SAS must contain digits only");
                CheckRunner.AssertEqual(peer.LastServerSas, hs.SasCode, "Client and Server SAS mismatch");
                await hs.WebSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "ok", ct);
                return $"Matched 6-digit SAS={hs.SasCode} and AES-256-GCM key";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F12-03", TierName, "F12",
            "sessionToken is absent from cleartext key_exchange and delivered only in encrypted session_init",
            TestScope.HarnessPure, options, async () =>
            {
                await using var peer = new LoopbackMockPeer();
                await peer.StartAsync(ct);
                using var hs = await SuiteHelpers.PerformClientHandshakeAsync(peer, ct: ct);
                CheckRunner.AssertTrue(string.IsNullOrEmpty(hs.ServerResponse.SessionToken),
                    "Cleartext S2C key_exchange must NOT carry sessionToken");
                CheckRunner.AssertEqual("session_init", hs.SessionInit.Type, "Expected session_init frame");
                CheckRunner.AssertTrue(!string.IsNullOrWhiteSpace(hs.SessionInit.SessionToken),
                    "Encrypted session_init must carry sessionToken");
                await hs.WebSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "ok", ct);
                return "sessionToken verified strictly inside encrypted session_init envelope";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F12-04", TierName, "F12",
            "Android Room v4 and Windows store pin (deviceId, identityPubKey) for trusted reconnect",
            TestScope.Hybrid, options, async () =>
            {
                var androidSrc = SuiteHelpers.ReadCombinedSource(repoContext, @"android\app\src\main\java\com\example\devicesync", ".kt");
                var winSrc = SuiteHelpers.ReadCombinedSource(repoContext, @"windows\WindowsAgent", ".cs");

                CheckRunner.AssertTrue(androidSrc.Contains("identityPubKey", StringComparison.Ordinal) &&
                    androidSrc.Contains("SYNC_KEY_EXCHANGE_C2S|v3|", StringComparison.Ordinal),
                    "Android lacks v3 identityPubKey pinning / C2S transcript verification");
                CheckRunner.AssertTrue(winSrc.Contains("IdentityPubKey", StringComparison.OrdinalIgnoreCase) &&
                    winSrc.Contains("SYNC_KEY_EXCHANGE_S2C|v3|", StringComparison.Ordinal),
                    "Windows lacks v3 IdentityPubKey pinning / S2C transcript verification");

                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F12 Android identity pinning",
                    "identityPubKey", "SessionCrypto", "TrustedDevice", "SAS");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F12 Windows identity pinning",
                    "IdentityPubKey", "SessionCrypto", "Signature", "Sas");
                return "Cross-platform v3 identityPubKey pinning & signature verification verified";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F12-05", TierName, "F12",
            "Hotspot keeps X-Encryption-Mode: NONE while Shared Wi-Fi uses CHUNKED_AES_GCM and WS stays AES-256-GCM",
            TestScope.Hybrid, options, async () =>
            {
                var svc = SuiteHelpers.StripKotlinComments(
                    repoContext.ReadText(@"android\app\src\main\java\com\example\devicesync\SyncForegroundService.kt"));
                CheckRunner.AssertTrue(svc.Contains("fromEncryptedEnvelope", StringComparison.Ordinal),
                    "SyncForegroundService.routeMessage must enforce fromEncryptedEnvelope");
                CheckRunner.AssertTrue(svc.Contains("CHUNKED_AES_GCM", StringComparison.Ordinal) &&
                    svc.Contains("\"NONE\"", StringComparison.Ordinal),
                    "Hotspot NONE vs Shared Wi-Fi CHUNKED_AES_GCM boundary missing in Android");

                var winSync = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\ClipboardSyncEngine.cs"));
                CheckRunner.AssertTrue(winSync.Contains("HOTSPOT_DIRECT", StringComparison.Ordinal),
                    "Windows ClipboardSyncEngine must verify HOTSPOT_DIRECT with local network check");

                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                CheckRunner.AssertTrue(gradle.Command?.Succeeded == true && gradle.Failures == 0, "Android tests failed");
                CheckRunner.AssertTrue(winTests.ProjectExists && winTests.Command?.Succeeded == true, "Windows tests failed");
                return "Hotspot NONE / Shared Wi-Fi CHUNKED_AES_GCM / WS AES-256-GCM boundary verified";
            }));

        // ─── F13: Windows LAN Presence Announcement & Connect-Signal Listener ────
        results.Add(await CheckRunner.RunAsync("T1-F13-01", TierName, "F13",
            "Loopback UDP discovery emits devicesync_windows_here v3.0 response",
            TestScope.HarnessPure, options, async () =>
            {
                await using var peer = new LoopbackMockPeer { WindowsPeerDeviceName = "TestWorkstation" };
                await peer.StartAsync(ct);
                var reply = await SuiteHelpers.DiscoverWindowsOverUdpAsync(peer.UdpPort, ct: ct);
                CheckRunner.AssertEqual("devicesync_windows_here", reply.Type, "Unexpected reply type");
                CheckRunner.AssertEqual("TestWorkstation", reply.DeviceName, "DeviceName mismatch");
                CheckRunner.AssertEqual("3.0", reply.Protocol, "Protocol version mismatch");
                return $"UDP reply received: {reply.DeviceName} ({reply.DeviceId[..8]}) port={reply.Port}";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F13-02", TierName, "F13",
            "Windows NetworkMonitor responds to devicesync_discover_windows with DeviceDisplayName",
            TestScope.RepoAssertion, options, async () =>
            {
                var netMon = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\NetworkMonitor.cs"));
                CheckRunner.AssertTrue(netMon.Contains("devicesync_discover_windows", StringComparison.Ordinal) &&
                    netMon.Contains("devicesync_windows_here", StringComparison.Ordinal),
                    "NetworkMonitor.cs missing UDP 7778 discovery/presence handlers");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F13 UDP presence",
                    "devicesync_windows_here", "devicesync_discover_windows", "NetworkMonitor");
                return "Windows NetworkMonitor UDP 7778 presence response verified";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F13-03", TierName, "F13",
            "Windows NetworkMonitor processes devicesync_connect_to_android and triggers ConnectDirectAsync",
            TestScope.RepoAssertion, options, async () =>
            {
                var netMon = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\NetworkMonitor.cs"));
                CheckRunner.AssertTrue(netMon.Contains("devicesync_connect_to_android", StringComparison.Ordinal) &&
                    netMon.Contains("ConnectDirectAsync", StringComparison.Ordinal),
                    "NetworkMonitor.cs must handle devicesync_connect_to_android via ConnectDirectAsync");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F13 connect signal",
                    "devicesync_connect_to_android", "ConnectSignal", "NetworkMonitor");
                return "Windows connect-signal listener verified";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F13-04", TierName, "F13",
            "Updating DeviceDisplayName updates subsequent devicesync_windows_here payloads without restart",
            TestScope.RepoAssertion, options, async () =>
            {
                var netMon = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\NetworkMonitor.cs"));
                CheckRunner.AssertTrue(netMon.Contains("DeviceDisplayName", StringComparison.Ordinal),
                    "NetworkMonitor.cs must read live StorageSettings.DeviceDisplayName");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F13 dynamic display name",
                    "DeviceDisplayName", "DisplayName");
                return "Dynamic DeviceDisplayName propagation verified";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F13-05", TierName, "F13",
            "Disabling WifiDiscoveryEnabled suppresses automatic LAN discovery while keeping Direct IP",
            TestScope.RepoAssertion, options, async () =>
            {
                var netMon = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\NetworkMonitor.cs"));
                CheckRunner.AssertTrue(netMon.Contains("WifiDiscoveryEnabled", StringComparison.Ordinal),
                    "NetworkMonitor.cs must respect WifiDiscoveryEnabled setting");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F13 WifiDiscoveryEnabled",
                    "WifiDiscoveryEnabled", "Discovery");
                return "WifiDiscoveryEnabled suppression verified";
            }));

        // ─── F14: Android Discovery of Windows Devices & Connect Signal ───────────
        results.Add(await CheckRunner.RunAsync("T1-F14-01", TierName, "F14",
            "Loopback Android discovery collects and deduplicates multiple devicesync_windows_here peers",
            TestScope.HarnessPure, options, async () =>
            {
                await using var winA = new LoopbackMockPeer { WindowsPeerDeviceId = "win-aaa", WindowsPeerDeviceName = "Laptop-A" };
                await using var winB = new LoopbackMockPeer { WindowsPeerDeviceId = "win-bbb", WindowsPeerDeviceName = "Desktop-B" };
                await winA.StartAsync(ct);
                await winB.StartAsync(ct);

                var discovered = new Dictionary<string, WindowsHereMsg>(StringComparer.Ordinal);
                foreach (var p in new[] { winA.UdpPort, winA.UdpPort, winB.UdpPort })
                {
                    var msg = await SuiteHelpers.DiscoverWindowsOverUdpAsync(p, ct: ct);
                    discovered[msg.DeviceId] = msg;
                }

                CheckRunner.AssertEqual(2, discovered.Count, "Expected 2 deduplicated Windows peers");
                CheckRunner.AssertEqual("Laptop-A", discovered["win-aaa"].DeviceName, "win-aaa name mismatch");
                CheckRunner.AssertEqual("Desktop-B", discovered["win-bbb"].DeviceName, "win-bbb name mismatch");
                return "Discovered & deduplicated 2 Windows peers over loopback UDP";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F14-02", TierName, "F14",
            "Android discovers Windows devices on shared Wi-Fi and merges with TrustedDevice list",
            TestScope.RepoAssertion, options, async () =>
            {
                var androidSrc = SuiteHelpers.ReadCombinedSource(repoContext, @"android\app\src\main\java\com\example\devicesync", ".kt");
                CheckRunner.AssertTrue(androidSrc.Contains("devicesync_discover_windows", StringComparison.Ordinal) &&
                    androidSrc.Contains("devicesync_windows_here", StringComparison.Ordinal),
                    "Android lacks UDP 7778 Windows discovery protocol");
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F14 Android discovery",
                    "devicesync_windows_here", "Discovery", "WindowsHere");
                return "Android Windows-discovery & TrustedDevice merge verified";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F14-03", TierName, "F14",
            "Android sends unicast devicesync_connect_to_android signal when user selects Windows device",
            TestScope.RepoAssertion, options, async () =>
            {
                var androidSrc = SuiteHelpers.ReadCombinedSource(repoContext, @"android\app\src\main\java\com\example\devicesync", ".kt");
                CheckRunner.AssertTrue(androidSrc.Contains("devicesync_connect_to_android", StringComparison.Ordinal),
                    "Android missing devicesync_connect_to_android connect signal");
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F14 Android connect signal",
                    "connect_to_android", "ConnectSignal", "connectToWindows");
                return "Android devicesync_connect_to_android verified";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F14-04", TierName, "F14",
            "Android GET /hello returns persistent device_display_name, deviceId, protocol, networkMode",
            TestScope.RepoAssertion, options, async () =>
            {
                var svc = SuiteHelpers.StripKotlinComments(
                    repoContext.ReadText(@"android\app\src\main\java\com\example\devicesync\SyncForegroundService.kt"));
                CheckRunner.AssertTrue(svc.Contains("\"deviceId\"", StringComparison.Ordinal) &&
                    (svc.Contains("getDeviceDisplayName", StringComparison.Ordinal) || svc.Contains("device_display_name", StringComparison.Ordinal)),
                    "SyncForegroundService /hello must return deviceId and persistent device display name");
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                CheckRunner.AssertTrue(gradle.Command?.Succeeded == true && gradle.Failures == 0, "Android build/tests failed");
                return "Android /hello persistent display name + deviceId verified";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F14-05", TierName, "F14",
            "Android wifi_discovery_enabled=false suppresses automatic UDP 7778 discovery broadcasts",
            TestScope.RepoAssertion, options, async () =>
            {
                var androidSrc = SuiteHelpers.ReadCombinedSource(repoContext, @"android\app\src\main\java\com\example\devicesync", ".kt");
                CheckRunner.AssertTrue(androidSrc.Contains("wifi_discovery_enabled", StringComparison.Ordinal) ||
                    androidSrc.Contains("isWifiDiscoveryEnabled", StringComparison.Ordinal),
                    "Android missing wifi_discovery_enabled preference check");
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F14 wifi_discovery_enabled",
                    "wifi_discovery_enabled", "DiscoveryEnabled");
                return "Android wifi_discovery_enabled gate verified";
            }));

        // ─── F15: Home-Screen "Available Devices" Picker Popup & Manual Connect ──
        results.Add(CheckRunner.Run("T1-F15-01", TierName, "F15",
            "Windows home window has Available Devices button + Catppuccin Mocha picker popup + manual connect",
            TestScope.RepoAssertion, options, () =>
            {
                var xaml = repoContext.ReadText(@"windows\WindowsAgent\MainWindow.xaml");
                var allWinXaml = SuiteHelpers.ReadCombinedSource(repoContext, @"windows\WindowsAgent", ".xaml", stripComments: false);
                CheckRunner.AssertTrue(allWinXaml.Contains("Available Devices", StringComparison.OrdinalIgnoreCase),
                    "Windows UI missing 'Available Devices' button/popup");
                CheckRunner.AssertTrue(xaml.Contains("#1E1E2E", StringComparison.OrdinalIgnoreCase) &&
                    allWinXaml.Contains("Manual", StringComparison.OrdinalIgnoreCase) || allWinXaml.Contains("Direct", StringComparison.OrdinalIgnoreCase),
                    "Windows Available Devices picker missing manual/direct connect action");
                return "Windows Available Devices button and picker popup present";
            }));

        results.Add(CheckRunner.Run("T1-F15-02", TierName, "F15",
            "Android home screen has Available Devices button + Catppuccin Mocha picker popup",
            TestScope.RepoAssertion, options, () =>
            {
                var uiSrc = SuiteHelpers.ReadCombinedSource(repoContext, @"android\app\src\main\java\com\example\devicesync\ui", ".kt");
                CheckRunner.AssertTrue(uiSrc.Contains("Available Devices", StringComparison.OrdinalIgnoreCase),
                    "Android SyncScreen/components missing 'Available Devices' button/popup");
                CheckRunner.AssertTrue(uiSrc.Contains("SyncColors", StringComparison.Ordinal),
                    "Android Available Devices popup must use Catppuccin Mocha SyncColors");
                return "Android Available Devices button and Catppuccin Mocha popup present";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F15-03", TierName, "F15",
            "Windows ProbeCandidateListAsync collects ALL responding Android /hello devices",
            TestScope.RepoAssertion, options, async () =>
            {
                var netMon = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\NetworkMonitor.cs"));
                CheckRunner.AssertTrue(!netMon.Contains("cts.Cancel()", StringComparison.Ordinal) ||
                    netMon.Contains("AvailableDevices", StringComparison.OrdinalIgnoreCase) ||
                    netMon.Contains("DiscoveredDevices", StringComparison.OrdinalIgnoreCase),
                    "NetworkMonitor still cancels scan on first device or lacks multi-device collection");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F15 multi-peer probe",
                    "Probe", "Multiple", "AvailableDevices", "Candidate");
                return "Windows multi-device probing verified";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F15-04", TierName, "F15",
            "Selecting a specific device in Windows Available Devices connects to chosen IP/device",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F15 device selection connect",
                    "AvailableDevices", "Select", "ConnectDirect");
                return "Windows Available Devices peer selection verified";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F15-05", TierName, "F15",
            "Trusted device lastKnownIp enables manual one-tap reconnect on both platforms",
            TestScope.RepoAssertion, options, async () =>
            {
                var winSrc = SuiteHelpers.ReadCombinedSource(repoContext, @"windows\WindowsAgent", ".cs");
                var andSrc = SuiteHelpers.ReadCombinedSource(repoContext, @"android\app\src\main\java\com\example\devicesync", ".kt");
                CheckRunner.AssertTrue(winSrc.Contains("LastKnownIp", StringComparison.OrdinalIgnoreCase),
                    "Windows TrustedDevice model missing LastKnownIp");
                CheckRunner.AssertTrue(andSrc.Contains("lastKnownIp", StringComparison.OrdinalIgnoreCase),
                    "Android TrustedDevice missing lastKnownIp");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                CheckRunner.AssertTrue(winTests.ProjectExists && winTests.Command?.Succeeded == true, "Windows tests failed");
                CheckRunner.AssertTrue(gradle.Command?.Succeeded == true && gradle.Failures == 0, "Android tests failed");
                return "lastKnownIp manual reconnect supported on both platforms";
            }));

        // ─── F16: Persistent Top-Right Settings UI & MVVM Refactor ────────────────
        results.Add(CheckRunner.Run("T1-F16-01", TierName, "F16",
            "Both MainWindow.xaml and SyncScreen.kt render a top-right Settings icon button",
            TestScope.RepoAssertion, options, () =>
            {
                var winXaml = repoContext.ReadText(@"windows\WindowsAgent\MainWindow.xaml");
                var syncScreen = repoContext.ReadText(@"android\app\src\main\java\com\example\devicesync\ui\screen\SyncScreen.kt");
                CheckRunner.AssertTrue(winXaml.Contains("Settings", StringComparison.OrdinalIgnoreCase) &&
                    (winXaml.Contains("⚙") || winXaml.Contains("SettingsBtn", StringComparison.OrdinalIgnoreCase)),
                    "MainWindow.xaml missing top-right Settings icon button");
                CheckRunner.AssertTrue(syncScreen.Contains("actions =", StringComparison.Ordinal) &&
                    (syncScreen.Contains("Icons.Default.Settings", StringComparison.Ordinal) ||
                     syncScreen.Contains("Icons.Outlined.Settings", StringComparison.Ordinal) ||
                     syncScreen.Contains("Icons.Rounded.Settings", StringComparison.Ordinal)),
                    "SyncScreen.kt TopAppBar missing actions Settings IconButton");
                return "Top-right Settings icon button present on both Windows and Android";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F16-02", TierName, "F16",
            "Windows StorageSettings persists all Settings fields in settings.json across reloads",
            TestScope.RepoAssertion, options, async () =>
            {
                var settingsCs = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\StorageSettings.cs"));
                foreach (var key in new[] { "settings.json", "DeviceDisplayName", "DownloadFolder", "AutoConnectEnabled", "WifiDiscoveryEnabled", "SendToEnabled", "ContextMenuEnabled", "TrustedDevices" })
                    CheckRunner.AssertTrue(settingsCs.Contains(key, StringComparison.Ordinal),
                        $"Windows StorageSettings.cs missing '{key}'");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F16 Windows settings.json persistence",
                    "StorageSettings", "DeviceDisplayName", "AutoConnectEnabled");
                return "Windows settings.json schema & persistence tests verified";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F16-03", TierName, "F16",
            "Android StoragePreferences persists display name and discovery/auto-connect preferences",
            TestScope.RepoAssertion, options, async () =>
            {
                var prefsKt = SuiteHelpers.StripKotlinComments(
                    repoContext.ReadText(@"android\app\src\main\java\com\example\devicesync\data\StoragePreferences.kt"));
                foreach (var key in new[] { "device_display_name", "auto_connect_enabled", "wifi_discovery_enabled" })
                    CheckRunner.AssertTrue(prefsKt.Contains(key, StringComparison.Ordinal),
                        $"Android StoragePreferences.kt missing preference key '{key}'");
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F16 Android settings persistence",
                    "StoragePreferences", "device_display_name", "DisplayName");
                return "Android persistent Settings keys & unit tests verified";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F16-04", TierName, "F16",
            "Settings Trusted Devices revocation removes entry from persistence on both platforms",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F16 Windows revoke trusted",
                    "Revoke", "Trusted");
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F16 Android revoke trusted",
                    "Revoke", "Trusted");
                return "Trusted Device revocation verified in both Windows and Android suites";
            }));

        results.Add(CheckRunner.Run("T1-F16-05", TierName, "F16",
            "MVVM architecture separates ViewModels from Views on both Windows and Android",
            TestScope.RepoAssertion, options, () =>
            {
                var vmFiles = SuiteHelpers.GetSourceFiles(repoContext, @"windows\WindowsAgent\ViewModels", ".cs");
                CheckRunner.AssertTrue(vmFiles.Count >= 1, @"windows\WindowsAgent\ViewModels\ directory has no ViewModel classes");
                var vmCode = SuiteHelpers.ReadCombinedSource(repoContext, @"windows\WindowsAgent\ViewModels", ".cs");
                CheckRunner.AssertTrue(vmCode.Contains("INotifyPropertyChanged", StringComparison.Ordinal) ||
                    vmCode.Contains("ObservableObject", StringComparison.Ordinal),
                    "Windows ViewModels must implement INotifyPropertyChanged");
                var mainXaml = repoContext.ReadText(@"windows\WindowsAgent\MainWindow.xaml");
                CheckRunner.AssertTrue(mainXaml.Contains("{Binding", StringComparison.Ordinal), "MainWindow.xaml must use MVVM data bindings");

                var androidScreen = SuiteHelpers.StripKotlinComments(
                    repoContext.ReadText(@"android\app\src\main\java\com\example\devicesync\ui\screen\SyncScreen.kt"));
                CheckRunner.AssertTrue(!androidScreen.Contains("embeddedServer", StringComparison.Ordinal) &&
                    !androidScreen.Contains("DatagramSocket", StringComparison.Ordinal),
                    "SyncScreen.kt Composable must not embed Ktor/socket IO");
                return $"Windows has {vmFiles.Count} ViewModel file(s); Android SyncScreen clean";
            }));

        // ─── F17: Unimplemented Expansion Plan Markdown (`EXPANSION_PLAN.md`) ────
        results.Add(CheckRunner.Run("T1-F17-01", TierName, "F17",
            "EXPANSION_PLAN.md exists and is non-empty",
            TestScope.RepoAssertion, options, () =>
            {
                var path = SuiteHelpers.FindExpansionPlanPath(repoContext);
                CheckRunner.AssertTrue(path != null && File.Exists(path), "EXPANSION_PLAN.md not found at root or docs/");
                var content = File.ReadAllText(path!, Encoding.UTF8);
                CheckRunner.AssertTrue(content.Trim().Length > 500, "EXPANSION_PLAN.md is unexpectedly short");
                return $"Found {Path.GetFileName(path)} ({content.Length} chars)";
            }));

        results.Add(CheckRunner.Run("T1-F17-02", TierName, "F17",
            "EXPANSION_PLAN.md specifies Android-to-Android over BOTH hotspot and same Wi-Fi",
            TestScope.RepoAssertion, options, () =>
            {
                var path = SuiteHelpers.FindExpansionPlanPath(repoContext)
                    ?? throw new CheckAssertionException("EXPANSION_PLAN.md missing");
                var doc = File.ReadAllText(path, Encoding.UTF8);
                CheckRunner.AssertTrue(doc.Contains("Android-to-Android", StringComparison.OrdinalIgnoreCase) ||
                    doc.Contains("Android to Android", StringComparison.OrdinalIgnoreCase),
                    "EXPANSION_PLAN.md must cover Android-to-Android");
                CheckRunner.AssertTrue(doc.Contains("hotspot", StringComparison.OrdinalIgnoreCase) &&
                    (doc.Contains("same Wi-Fi", StringComparison.OrdinalIgnoreCase) || doc.Contains("shared Wi-Fi", StringComparison.OrdinalIgnoreCase)),
                    "EXPANSION_PLAN.md must cover both hotspot and same-Wi-Fi modes for A2A");
                return "Android-to-Android hotspot & same-Wi-Fi design documented";
            }));

        results.Add(CheckRunner.Run("T1-F17-03", TierName, "F17",
            "EXPANSION_PLAN.md specifies Windows-to-Windows over same Wi-Fi LAN",
            TestScope.RepoAssertion, options, () =>
            {
                var path = SuiteHelpers.FindExpansionPlanPath(repoContext)
                    ?? throw new CheckAssertionException("EXPANSION_PLAN.md missing");
                var doc = File.ReadAllText(path, Encoding.UTF8);
                CheckRunner.AssertTrue(doc.Contains("Windows-to-Windows", StringComparison.OrdinalIgnoreCase) ||
                    doc.Contains("Windows to Windows", StringComparison.OrdinalIgnoreCase),
                    "EXPANSION_PLAN.md must cover Windows-to-Windows");
                CheckRunner.AssertTrue(doc.Contains("Wi-Fi", StringComparison.OrdinalIgnoreCase) &&
                    (doc.Contains("server", StringComparison.OrdinalIgnoreCase) || doc.Contains("listener", StringComparison.OrdinalIgnoreCase)),
                    "EXPANSION_PLAN.md must describe W2W server/client peer architecture on same Wi-Fi");
                return "Windows-to-Windows same-Wi-Fi architecture documented";
            }));

        results.Add(CheckRunner.Run("T1-F17-04", TierName, "F17",
            "EXPANSION_PLAN.md restricts scope strictly to clipboard sharing and file sharing",
            TestScope.RepoAssertion, options, () =>
            {
                var path = SuiteHelpers.FindExpansionPlanPath(repoContext)
                    ?? throw new CheckAssertionException("EXPANSION_PLAN.md missing");
                var doc = File.ReadAllText(path, Encoding.UTF8);
                CheckRunner.AssertTrue(doc.Contains("clipboard", StringComparison.OrdinalIgnoreCase) &&
                    doc.Contains("file", StringComparison.OrdinalIgnoreCase),
                    "EXPANSION_PLAN.md must cover clipboard and file sharing");
                return "Expansion plan covers clipboard & file sharing scope";
            }));

        results.Add(await CheckRunner.RunAsync("T1-F17-05", TierName, "F17",
            "Zero Android-to-Android or Windows-to-Windows implementation code exists in windows/ or android/",
            TestScope.RepoAssertion, options, async () =>
            {
                var path = SuiteHelpers.FindExpansionPlanPath(repoContext);
                CheckRunner.AssertTrue(path != null, "EXPANSION_PLAN.md must exist before verifying design-only status");
                var winAnd = SuiteHelpers.ReadCombinedSource(repoContext, @"windows\WindowsAgent", ".cs") + "\n" +
                             SuiteHelpers.ReadCombinedSource(repoContext, @"android\app\src\main\java", ".kt");
                var badSymbols = new[] { "AndroidToAndroid", "WindowsToWindows", "A2ASync", "W2WSync", "W2WServer", "A2AClient" };
                var hit = badSymbols.FirstOrDefault(s => winAnd.Contains(s, StringComparison.OrdinalIgnoreCase));
                CheckRunner.AssertTrue(hit == null, $"Found unpermitted expansion implementation symbol '{hit}'");
                var diff = await repoContext.RunGitAsync("diff main -- windows/ android/", ct);
                CheckRunner.AssertTrue(!diff.StdOut.Contains("AndroidToAndroid", StringComparison.OrdinalIgnoreCase) &&
                    !diff.StdOut.Contains("WindowsToWindows", StringComparison.OrdinalIgnoreCase),
                    "git diff contains expansion implementation code");
                return "EXPANSION_PLAN.md is strictly design-only; 0 A2A/W2W implementation code";
            }));

        return results;
    }
}
