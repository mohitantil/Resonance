using System.Net;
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

public sealed class Tier2BoundarySuite : ITestSuite
{
    public string TierName => "Tier2";
    public int Order => 2;

    private static readonly XNamespace AndroidNs = "http://schemas.android.com/apk/res/android";

    public async Task<IReadOnlyList<TestCheckResult>> RunAsync(
        HarnessOptions options,
        RepoVerificationContext repoContext,
        CancellationToken ct)
    {
        var results = new List<TestCheckResult>(85);

        // ─── F1 Boundaries ────────────────────────────────────────────────────────
        results.Add(await CheckRunner.RunAsync("T2-F01-01", TierName, "F1",
            "Branch name has no whitespace and no duplicate fix/bug-fixes branch holds work",
            TestScope.RepoAssertion, options, async () =>
            {
                var branch = await repoContext.GetCurrentBranchAsync(ct);
                CheckRunner.AssertEqual("bug-fixes", branch, "Current branch must be exact 'bug-fixes'");
                CheckRunner.AssertTrue(!branch.Contains(' '), "Branch name must not contain spaces");
                var branches = await repoContext.RunGitAsync("branch --list *bug-fixes*", ct);
                var list = branches.StdOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(b => b.Trim().TrimStart('*').Trim()).ToList();
                CheckRunner.AssertTrue(list.Count == 1 && list[0] == "bug-fixes",
                    $"Unexpected duplicate bug-fixes branches: {string.Join(", ", list)}");
                return "Single exact 'bug-fixes' branch verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F01-02", TierName, "F1",
            "No replacement AGENTS.md or instructions.md exists anywhere in repo index",
            TestScope.RepoAssertion, options, async () =>
            {
                var tracked = await repoContext.GetTrackedFilesAsync(ct);
                var hits = tracked.Where(f =>
                    Path.GetFileName(f).Equals("AGENTS.md", StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFileName(f).Equals("instructions.md", StringComparison.OrdinalIgnoreCase)).ToList();
                CheckRunner.AssertEqual(0, hits.Count, $"Tracked forbidden doc(s): {string.Join(", ", hits)}");
                return "Zero AGENTS.md or instructions.md files tracked in repo";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F01-03", TierName, "F1",
            "Zero .agents/teamwork/ metadata files exist inside d:\\softwares\\SyncDevice",
            TestScope.RepoAssertion, options, async () =>
            {
                CheckRunner.AssertTrue(!repoContext.DirectoryExists(@".agents\teamwork"),
                    "Repo working directory must NOT contain .agents\\teamwork");
                var tracked = await repoContext.GetTrackedFilesAsync(ct);
                var status = await repoContext.GetGitStatusPorcelainAsync(ct);
                CheckRunner.AssertTrue(!tracked.Any(f => f.Contains(".agents/teamwork", StringComparison.OrdinalIgnoreCase)),
                    ".agents/teamwork found in git index");
                CheckRunner.AssertTrue(!status.Any(s => s.Contains(".agents", StringComparison.OrdinalIgnoreCase)),
                    ".agents found in git status");
                return "Zero .agents/teamwork metadata inside repository";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F01-04", TierName, "F1",
            "No binary/build outputs (.apk, .exe, bin/, obj/, build/) tracked or added in git diff",
            TestScope.RepoAssertion, options, async () =>
            {
                var diffFiles = await repoContext.GetDiffFilesAsync("main", ct);
                var bad = diffFiles.Where(f =>
                    f.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) ||
                    f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                    f.Contains("/bin/", StringComparison.OrdinalIgnoreCase) ||
                    f.Contains("/obj/", StringComparison.OrdinalIgnoreCase) ||
                    f.Contains("/build/", StringComparison.OrdinalIgnoreCase)).ToList();
                CheckRunner.AssertEqual(0, bad.Count, $"Build artifacts in git diff: {string.Join(", ", bad)}");
                return "Zero build outputs committed/staged against main";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F01-05", TierName, "F1",
            "Portable dotnet_sdk works with system PATH stripped of global dotnet",
            TestScope.RepoAssertion, options, async () =>
            {
                var isolatedEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["DOTNET_ROOT"] = repoContext.DotnetRootPath,
                    ["PATH"] = repoContext.DotnetRootPath,
                    ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
                    ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1"
                };
                var res = await RepoVerificationContext.RunProcessAsync(
                    repoContext.DotnetExePath, "--info", repoContext.RepoRoot, isolatedEnv, TimeSpan.FromSeconds(15), ct);
                CheckRunner.AssertTrue(res.Succeeded && res.StdOut.Contains("9.0.", StringComparison.Ordinal),
                    $"Isolated portable SDK failed: {res.StdErr}");
                return "Portable dotnet_sdk executes cleanly with isolated PATH";
            }));

        // ─── F2 Boundaries ────────────────────────────────────────────────────────
        results.Add(await CheckRunner.RunAsync("T2-F02-01", TierName, "F2",
            "SDK_INT = 26 boundary avoids MediaStore.Downloads.EXTERNAL_CONTENT_URI",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F2 SDK_INT=26",
                    "StoragePreferencesTest", "26", "MediaStore.Downloads");
                return "Verified API 26 boundary avoids MediaStore.Downloads";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F02-02", TierName, "F2",
            "SDK_INT = 28 boundary (highest pre-Q) uses legacy fallback without crash",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F2 SDK_INT=28",
                    "StoragePreferencesTest", "28");
                return "Verified API 28 boundary uses pre-Q fallback";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F02-03", TierName, "F2",
            "SDK_INT = 29 boundary (lowest Q) enables MediaStore.Downloads",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F2 SDK_INT=29",
                    "StoragePreferencesTest", "29");
                return "Verified API 29 boundary enables MediaStore.Downloads";
            }));

        results.Add(CheckRunner.Run("T2-F02-04", TierName, "F2",
            "Revoked/invalid SAF tree URI falls back gracefully to default storage",
            TestScope.RepoAssertion, options, () =>
            {
                var code = SuiteHelpers.StripKotlinComments(
                    repoContext.ReadText(@"android\app\src\main\java\com\example\devicesync\data\StoragePreferences.kt"));
                CheckRunner.AssertTrue(code.Contains("canWrite()", StringComparison.Ordinal) &&
                    code.Contains("createMediaStoreDestination", StringComparison.Ordinal) &&
                    Regex.IsMatch(code, @"catch\s*\([^)]*Exception[\s\S]*?createMediaStoreDestination"),
                    "StoragePreferences.openDestinationStream must check canWrite() and fall back on SAF error");
                return "Revoked/unwritable SAF fallback to default MediaStore verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F02-05", TierName, "F2",
            "Android lintDebug reports zero unguarded NewApi errors for minSdk 26",
            TestScope.RepoAssertion, options, async () =>
            {
                var lintCmd = await SuiteHelpers.RunAndroidLintAsync(repoContext, options.GradleOffline, ct);
                CheckRunner.AssertTrue(lintCmd.Succeeded,
                    $"lintDebug failed: {lintCmd.StdErr}");
                var lintXml = Path.Combine(repoContext.RepoRoot, "android", "app", "build", "reports", "lint-results-debug.xml");
                if (File.Exists(lintXml))
                {
                    var doc = XDocument.Load(lintXml);
                    var newApiErrors = doc.Descendants("issue")
                        .Where(i => string.Equals(i.Attribute("id")?.Value, "NewApi", StringComparison.Ordinal) &&
                                    string.Equals(i.Attribute("severity")?.Value, "Error", StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    CheckRunner.AssertEqual(0, newApiErrors.Count,
                        $"Found {newApiErrors.Count} NewApi lint Error(s) in lint-results-debug.xml");
                }
                return "lintDebug succeeded with 0 NewApi errors";
            }));

        // ─── F3 Boundaries ────────────────────────────────────────────────────────
        results.Add(CheckRunner.Run("T2-F03-01", TierName, "F3",
            "allowBackup=\"false\" unambiguously disables ADB/cloud backup of keys and DB",
            TestScope.RepoAssertion, options, () =>
            {
                var doc = repoContext.LoadXml(@"android\app\src\main\AndroidManifest.xml");
                var app = doc.Root!.Element("application")!;
                CheckRunner.AssertEqual("false", app.Attribute(AndroidNs + "allowBackup")?.Value,
                    "android:allowBackup must be false");
                CheckRunner.AssertTrue(app.Attribute(AndroidNs + "fullBackupOnly")?.Value != "true",
                    "fullBackupOnly must not be true");
                return "allowBackup=\"false\" blocks full ADB/cloud backup";
            }));

        results.Add(CheckRunner.Run("T2-F03-02", TierName, "F3",
            "AndroidManifest.xml has exact uncommented allowBackup=\"false\" without tools:ignore",
            TestScope.RepoAssertion, options, () =>
            {
                var raw = repoContext.ReadText(@"android\app\src\main\AndroidManifest.xml");
                var noComments = Regex.Replace(raw, @"<!--[\s\S]*?-->", "");
                CheckRunner.AssertTrue(noComments.Contains("android:allowBackup=\"false\"", StringComparison.Ordinal),
                    "Exact android:allowBackup=\"false\" missing");
                CheckRunner.AssertTrue(!noComments.Contains("AllowBackup", StringComparison.Ordinal) ||
                    !noComments.Contains("tools:ignore", StringComparison.Ordinal),
                    "Manifest must not suppress AllowBackup lint via tools:ignore");
                return "Exact uncommented android:allowBackup=\"false\" verified";
            }));

        results.Add(CheckRunner.Run("T2-F03-03", TierName, "F3",
            "No src/debug or src/release AndroidManifest.xml re-enables allowBackup=\"true\"",
            TestScope.RepoAssertion, options, () =>
            {
                var manifests = repoContext.FindFiles(@"android\app\src", "AndroidManifest.xml");
                foreach (var mf in manifests)
                {
                    var text = File.ReadAllText(mf);
                    CheckRunner.AssertTrue(!text.Contains("allowBackup=\"true\"", StringComparison.OrdinalIgnoreCase),
                        $"Manifest {mf} contains allowBackup=\"true\"");
                }
                return $"Verified {manifests.Count} manifest(s) contain no allowBackup=\"true\"";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F03-04", TierName, "F3",
            "Merged manifest keeps allowBackup=\"false\" without debuggable=\"true\" override",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                CheckRunner.AssertTrue(gradle.MergedManifestPath != null, "Merged manifest missing");
                var raw = File.ReadAllText(gradle.MergedManifestPath!);
                CheckRunner.AssertTrue(raw.Contains("android:allowBackup=\"false\"", StringComparison.Ordinal),
                    "Merged manifest lost android:allowBackup=\"false\"");
                var mainRaw = repoContext.ReadText(@"android\app\src\main\AndroidManifest.xml");
                CheckRunner.AssertTrue(!mainRaw.Contains("android:debuggable=\"true\"", StringComparison.Ordinal),
                    "Main AndroidManifest must not hardcode android:debuggable=\"true\"");
                return "Merged manifest security attributes verified";
            }));

        results.Add(CheckRunner.Run("T2-F03-05", TierName, "F3",
            "No unrelated sensitive Android permissions added alongside backup fix",
            TestScope.RepoAssertion, options, () =>
            {
                var doc = repoContext.LoadXml(@"android\app\src\main\AndroidManifest.xml");
                var perms = doc.Root!.Elements("uses-permission")
                    .Select(e => e.Attribute(AndroidNs + "name")?.Value ?? "")
                    .ToList();
                var forbidden = new[] { "READ_SMS", "READ_CALL_LOG", "READ_CONTACTS", "ACCESS_FINE_LOCATION", "CAMERA", "RECORD_AUDIO" };
                var found = perms.Where(p => forbidden.Any(f => p.Contains(f, StringComparison.OrdinalIgnoreCase))).ToList();
                CheckRunner.AssertEqual(0, found.Count, $"Unnecessary sensitive permissions found: {string.Join(", ", found)}");
                return $"Verified {perms.Count} manifest permission(s); zero sensitive extras";
            }));

        // ─── F4 Boundaries ────────────────────────────────────────────────────────
        results.Add(await CheckRunner.RunAsync("T2-F04-01", TierName, "F4",
            "Exact 500 MB boundary on Shared Wi-Fi proceeds while 500 MB + 1 byte triggers WarnSwitchToHotspot",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F4 500MB boundary",
                    "at or below 500MB", "threshold + 1");
                return "500 MB vs 500 MB + 1 byte boundary verified in JUnit";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F04-02", TierName, "F4",
            "Batch > 500 MB (2 GB) over Hotspot returns Ready without WarnSwitchToHotspot",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F4 Hotspot >500MB",
                    "over 500MB on hotspot", "isHotspotMode = true");
                return "Hotspot >500 MB bypass verified in JUnit";
            }));

        results.Add(CheckRunner.Run("T2-F04-03", TierName, "F4",
            "Empty or unreadable EXTRA_STREAM URI in ShareReceiver handles error gracefully",
            TestScope.RepoAssertion, options, () =>
            {
                var vm = SuiteHelpers.StripKotlinComments(
                    repoContext.ReadText(@"android\app\src\main\java\com\example\devicesync\ui\viewmodel\ShareReceiverViewModel.kt"));
                CheckRunner.AssertTrue(vm.Contains("uris.isEmpty()", StringComparison.Ordinal) ||
                    vm.Contains("No files found", StringComparison.Ordinal),
                    "ShareReceiverViewModel must gracefully handle empty/unreadable URI intents");
                return "Empty/unreadable EXTRA_STREAM URI fallback verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F04-04", TierName, "F4",
            "Multi-file sum > 500 MB (each file < 500 MB) on Shared Wi-Fi triggers WarnSwitchToHotspot",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F4 multi-file sum",
                    "multi-file sum");
                return "Multi-file >500 MB sum warning verified in JUnit";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F04-05", TierName, "F4",
            "2.5s auto-dismiss timer does not fire while WarnSwitchToHotspot confirmation is open",
            TestScope.RepoAssertion, options, async () =>
            {
                var act = SuiteHelpers.StripKotlinComments(
                    repoContext.ReadText(@"android\app\src\main\java\com\example\devicesync\ShareReceiverActivity.kt"));
                // Ensure delay(2500) only sits in ShareReceiverScreen (Completed), not AwaitingHotspotConfirmation
                var awaitingBlock = Regex.Match(act, @"AwaitingHotspotConfirmation[\s\S]*?is\s+ShareUiState\.Completed");
                CheckRunner.AssertTrue(awaitingBlock.Success && !awaitingBlock.Value.Contains("delay("),
                    "AwaitingHotspotConfirmation branch must not contain auto-finish delay");
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F4 auto-dismiss suppression",
                    "pauses before service start", "shouldAutoDismiss");
                return "2.5s auto-dismiss race safely suppressed during confirmation";
            }));

        // ─── F5 Boundaries ────────────────────────────────────────────────────────
        results.Add(await CheckRunner.RunAsync("T2-F05-01", TierName, "F5",
            "Android /upload rejects missing X-File-Size with 400/411 and writes 0 bytes",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F5 missing X-File-Size",
                    "validateUploadFileSize", "411");
                return "Missing X-File-Size rejection (411) verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F05-02", TierName, "F5",
            "Android /upload rejects X-File-Size 0, negative, or non-numeric with 400",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F5 invalid X-File-Size",
                    "non-positive", "\"0\"", "\"-42\"");
                return "X-File-Size 0/negative/non-numeric rejection (400) verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F05-03", TierName, "F5",
            "Android /upload rejects X-File-Size > MAX_TRANSFER_BYTES (5 GB) with 413",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F5 >5GB rejection",
                    "413", "oversized");
                return "X-File-Size > 5 GB rejection (413) verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F05-04", TierName, "F5",
            "Stream exceeding declared X-File-Size aborts write and deletes partial destination",
            TestScope.RepoAssertion, options, async () =>
            {
                var svc = SuiteHelpers.StripKotlinComments(
                    repoContext.ReadText(@"android\app\src\main\java\com\example\devicesync\SyncForegroundService.kt"));
                CheckRunner.AssertTrue(svc.Contains("deleteDestination", StringComparison.Ordinal),
                    "SyncForegroundService /upload must delete partial destination on error");
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F5 oversized stream abort",
                    "oversized stream", "maxPlainBytes");
                return "Oversized stream abort & partial file cleanup verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F05-05", TierName, "F5",
            "Truncated upload (< declared X-File-Size) rejects incomplete transfer and deletes partial destination",
            TestScope.RepoAssertion, options, async () =>
            {
                var svc = SuiteHelpers.StripKotlinComments(
                    repoContext.ReadText(@"android\app\src\main\java\com\example\devicesync\SyncForegroundService.kt"));
                CheckRunner.AssertTrue(svc.Contains("totalRead != fileSize", StringComparison.Ordinal) &&
                    svc.Contains("deleteDestination", StringComparison.Ordinal),
                    "/upload must reject totalRead != fileSize and clean up destination");
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F5 truncated stream",
                    "truncated", "EOF");
                return "Truncated stream rejection & destination cleanup verified";
            }));

        // ─── F6 Boundaries ────────────────────────────────────────────────────────
        results.Add(await CheckRunner.RunAsync("T2-F06-01", TierName, "F6",
            "Corrupt/0-byte SendTo .lnk causes IsSendToRegistered()=false without throwing",
            TestScope.RepoAssertion, options, async () =>
            {
                var shellCs = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\ShellIntegration.cs"));
                CheckRunner.AssertTrue(shellCs.Contains("IsSendToRegistered", StringComparison.Ordinal),
                    "IsSendToRegistered missing");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F6 corrupt .lnk handling",
                    "Corrupt", "Empty", "IsSendToRegistered");
                return "Corrupt/empty .lnk safe handling verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F06-02", TierName, "F6",
            "Legacy .lnk targeting WindowsAgent.exe causes IsSendToRegistered()=false",
            TestScope.RepoAssertion, options, async () =>
            {
                var shellCs = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\ShellIntegration.cs"));
                CheckRunner.AssertTrue(!shellCs.Contains("WindowsAgent.exe", StringComparison.Ordinal),
                    "ShellIntegration.cs must not create WindowsAgent.exe shortcuts");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F6 reject .exe shortcut",
                    "WindowsAgent.exe", "IsSendToRegistered");
                return "WDAC .exe shortcut rejection verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F06-03", TierName, "F6",
            "SendTo .lnk quotes WindowsAgent.dll path even when directory path contains spaces",
            TestScope.RepoAssertion, options, async () =>
            {
                var tmpDir = Path.Combine(Path.GetTempPath(), "syncdev_lnk_" + Guid.NewGuid().ToString("N"));
                try
                {
                    var spacedDll = Path.Combine(tmpDir, "Folder With Spaces", "WindowsAgent.dll");
                    var (target, args) = await SuiteHelpers.CreateAndInspectTempLnkAsync(
                        tmpDir, "test.lnk", repoContext.DotnetExePath, $"\"{spacedDll}\"", ct);
                    CheckRunner.AssertTrue(target.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase),
                        $"Temp .lnk target mismatch: {target}");
                    CheckRunner.AssertTrue(args.Contains($"\"{spacedDll}\"", StringComparison.Ordinal),
                        $"Temp .lnk args did not preserve quoted spaced path: {args}");
                }
                finally
                {
                    if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
                }

                var shellCs = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\ShellIntegration.cs"));
                CheckRunner.AssertTrue(shellCs.Contains("WindowsAgent.dll", StringComparison.Ordinal) &&
                    shellCs.Contains("\\\"", StringComparison.Ordinal) || shellCs.Contains("\"\"", StringComparison.Ordinal) ||
                    shellCs.Contains("Arguments", StringComparison.Ordinal),
                    "ShellIntegration.cs must quote WindowsAgent.dll in .lnk Arguments");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F6 quoted spaces path",
                    "SendTo", "Space", "Quotes", "Arguments");
                return "Quoted spaced path .lnk round-trip and WindowsAgent.Tests verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F06-04", TierName, "F6",
            "UnregisterSendToShortcut is idempotent when shortcut is absent",
            TestScope.RepoAssertion, options, async () =>
            {
                var shellCs = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\ShellIntegration.cs"));
                CheckRunner.AssertTrue(shellCs.Contains("UnregisterSendTo", StringComparison.Ordinal),
                    "UnregisterSendToShortcut missing in ShellIntegration.cs");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F6 idempotent unregister",
                    "UnregisterSendTo");
                return "Idempotent SendTo unregistration verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F06-05", TierName, "F6",
            "Mixed valid + nonexistent SendTo/CLI paths handle invalid paths without crashing IPC",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F6 mixed valid/invalid CLI args",
                    "NonExistent", "Missing", "Invalid", "SendToPrimaryInstance", "ShellIntegration");
                return "Graceful handling of nonexistent SendTo paths verified";
            }));

        // ─── F7 Boundaries ────────────────────────────────────────────────────────
        results.Add(await CheckRunner.RunAsync("T2-F07-01", TierName, "F7",
            "HKCU context menu command quotes \"%1\" for paths with spaces and Unicode",
            TestScope.RepoAssertion, options, async () =>
            {
                var shellCs = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\ShellIntegration.cs"));
                CheckRunner.AssertTrue(shellCs.Contains("\"%1\"", StringComparison.Ordinal),
                    "Context menu command must quote \"%1\"");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F7 quoted %1 command",
                    "ContextMenu", "%1", "Command");
                return "Context menu \"%1\" quoting verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F07-02", TierName, "F7",
            "Folder right-click expands directory contents without blocking UI thread",
            TestScope.RepoAssertion, options, async () =>
            {
                var tq = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\TransferQueue.cs"));
                CheckRunner.AssertTrue(tq.Contains("Directory.Exists", StringComparison.Ordinal) &&
                    tq.Contains("GetFiles", StringComparison.Ordinal),
                    "TransferQueue must enumerate directory contents");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F7 directory expansion",
                    "Directory", "Folder", "ContextMenu");
                return "Folder right-click expansion verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F07-03", TierName, "F7",
            "Stale HKCU command pointing to WindowsAgent.exe is detected and repaired",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F7 stale HKCU repair",
                    "IsContextMenuRegistered", "Stale", "WindowsAgent.exe", "Repair");
                return "Stale HKCU WindowsAgent.exe detection & repair verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F07-04", TierName, "F7",
            "Empty directory right-click handles 0 files gracefully",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F7 empty folder",
                    "Empty", "Directory", "TransferQueue", "ContextMenu");
                return "Empty directory handling verified";
            }));

        results.Add(CheckRunner.Run("T2-F07-05", TierName, "F7",
            "Zero registry writes target HKLM (all keys strictly under HKCU)",
            TestScope.RepoAssertion, options, () =>
            {
                var winCode = SuiteHelpers.ReadCombinedSource(repoContext, @"windows\WindowsAgent", ".cs");
                CheckRunner.AssertTrue(!winCode.Contains("Registry.LocalMachine", StringComparison.Ordinal) &&
                    !winCode.Contains("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase),
                    "Found forbidden HKLM registry access in WindowsAgent");
                return "Zero HKLM writes; strictly HKCU per-user shell keys";
            }));

        // ─── F8 Boundaries ────────────────────────────────────────────────────────
        results.Add(await CheckRunner.RunAsync("T2-F08-01", TierName, "F8",
            "404 / failed download cleans up .part file and allows retry",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F8 failed download cleanup",
                    "FileDownloader", "Fail", "404", "Retry");
                return "Failed download .part cleanup and retry verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F08-02", TierName, "F8",
            "Cancelled download deletes .part and prunes token from _enqueuedTokens",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F8 cancelled download",
                    "FileDownloader", "Cancel");
                return "Cancelled download cleanup & token pruning verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F08-03", TierName, "F8",
            "Concurrent duplicate EnqueueDownloads for active in-flight token deduplicates",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F8 active token dedup",
                    "FileDownloader", "Duplicate", "Concurrent", "InFlight", "Dedup");
                return "In-flight active token deduplication verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F08-04", TierName, "F8",
            "Path traversal FileName (../../evil.exe) is sanitized inside DownloadFolder",
            TestScope.RepoAssertion, options, async () =>
            {
                var dl = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\FileDownloader.cs"));
                CheckRunner.AssertTrue(dl.Contains("GetInvalidFileNameChars", StringComparison.Ordinal) ||
                    dl.Contains("Path.GetFileName", StringComparison.Ordinal),
                    "FileDownloader must sanitize incoming FileName against path traversal");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F8 path traversal",
                    "FileDownloader", "Traversal", "Sanitize");
                return "Path traversal filename sanitization verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F08-05", TierName, "F8",
            "0-byte file download completes cleanly and prunes token",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F8 0-byte download",
                    "FileDownloader", "Empty", "ZeroByte", "Zero");
                return "0-byte download & token pruning verified";
            }));

        // ─── F9 Boundaries ────────────────────────────────────────────────────────
        results.Add(await CheckRunner.RunAsync("T2-F09-01", TierName, "F9",
            "Offline clipboard queue enforces bounded max capacity without unbounded memory growth",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F9 bounded capacity",
                    "ClipboardSyncEngine", "Capacity", "Bound", "Max", "Evict", "Overflow");
                return "Bounded offline clipboard queue capacity verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F09-02", TierName, "F9",
            "Consecutive identical clipboard strings while offline are deduplicated",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F9 consecutive dedup",
                    "ClipboardSyncEngine", "Duplicate", "Dedup");
                return "Consecutive duplicate offline clipboard deduplication verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F09-03", TierName, "F9",
            "Empty or null clipboard string is ignored and not queued",
            TestScope.RepoAssertion, options, async () =>
            {
                var sync = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\ClipboardSyncEngine.cs"));
                CheckRunner.AssertTrue(sync.Contains("string.IsNullOrEmpty(text)", StringComparison.Ordinal) ||
                    sync.Contains("string.IsNullOrWhiteSpace(text)", StringComparison.Ordinal),
                    "SendClipboardTextAsync must ignore null/empty strings");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F9 empty clipboard ignore",
                    "ClipboardSyncEngine", "Empty", "Null", "Whitespace");
                return "Empty/null clipboard ignore verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F09-04", TierName, "F9",
            "WebSocket disconnect mid-flush preserves remaining un-sent items in queue",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F9 mid-flush disconnect",
                    "ClipboardSyncEngine", "Disconnect", "MidFlush", "Retry", "Preserve");
                return "Mid-flush disconnect queue preservation verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F09-05", TierName, "F9",
            "Large clipboard text (256 KB) queues, encrypts, and flushes intact",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F9 large clipboard",
                    "ClipboardSyncEngine", "Large", "256", "Encrypt");
                return "Large clipboard offline queue & encrypted flush verified";
            }));

        // ─── F10 Boundaries ───────────────────────────────────────────────────────
        results.Add(CheckRunner.Run("T2-F10-01", TierName, "F10",
            "No Dispatcher.Invoke(, .Result, or .Wait( blocking calls in MainWindow.xaml.cs or ViewModels",
            TestScope.RepoAssertion, options, () =>
            {
                var mainCs = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\MainWindow.xaml.cs"));
                var vmCs = SuiteHelpers.ReadCombinedSource(repoContext, @"windows\WindowsAgent\ViewModels", ".cs");
                var combined = mainCs + "\n" + vmCs;
                CheckRunner.AssertEqual(0, Regex.Matches(combined, @"\bDispatcher\.Invoke\s*\(").Count,
                    "Blocking Dispatcher.Invoke( found in MainWindow/ViewModels");
                CheckRunner.AssertEqual(0, Regex.Matches(combined, @"\.(Result|Wait\s*\()").Count,
                    "Blocking .Result / .Wait() found in MainWindow/ViewModels");
                return "Zero blocking UI thread calls in MainWindow.xaml.cs and ViewModels";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F10-02", TierName, "F10",
            "Cross-thread access to frozen UI brushes throws no InvalidOperationException",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F10 cross-thread frozen brush",
                    "Brush", "Thread", "Frozen");
                return "Cross-thread frozen brush safety verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F10-03", TierName, "F10",
            "Attempting to mutate static status brush throws InvalidOperationException",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F10 immutable frozen brush",
                    "InvalidOperationException", "IsFrozen", "Freeze");
                return "Frozen brush immutability verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F10-04", TierName, "F10",
            "Rapid 1,000 status updates execute cleanly with frozen brushes",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F10 rapid status updates",
                    "Status", "Brush", "MainWindow", "ViewModel");
                return "Rapid UI status update handling verified";
            }));

        results.Add(CheckRunner.Run("T2-F10-05", TierName, "F10",
            "Empty/null/unknown status falls back cleanly to frozen BrushMuted",
            TestScope.RepoAssertion, options, () =>
            {
                var mainCs = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\MainWindow.xaml.cs"));
                var vmCs = SuiteHelpers.ReadCombinedSource(repoContext, @"windows\WindowsAgent\ViewModels", ".cs");
                var combined = mainCs + "\n" + vmCs;
                CheckRunner.AssertTrue(combined.Contains("BrushMuted", StringComparison.Ordinal) ||
                    combined.Contains("CreateFrozenBrush", StringComparison.Ordinal),
                    "Frozen muted fallback brush missing");
                return "Frozen fallback brush path verified";
            }));

        // ─── F11 Boundaries ───────────────────────────────────────────────────────
        results.Add(await CheckRunner.RunAsync("T2-F11-01", TierName, "F11",
            "WindowsAgent.Tests builds/runs cleanly via portable dotnet_sdk without global SDK",
            TestScope.RepoAssertion, options, async () =>
            {
                var summary = await repoContext.TestWindowsAgentAsync(ct);
                CheckRunner.AssertTrue(summary.ProjectExists && summary.Command?.Succeeded == true,
                    $"WindowsAgent.Tests failed under portable SDK: {summary.Command?.StdErr}");
                return "WindowsAgent.Tests built and passed using portable dotnet_sdk";
            }));

        results.Add(CheckRunner.Run("T2-F11-02", TierName, "F11",
            "WindowsAgent.Tests uses isolated temp directories without mutating user Downloads",
            TestScope.RepoAssertion, options, () =>
            {
                var src = SuiteHelpers.ReadCombinedSource(repoContext, @"windows\WindowsAgent.Tests", ".cs");
                CheckRunner.AssertTrue(src.Length > 0, "No test files in WindowsAgent.Tests");
                CheckRunner.AssertTrue(src.Contains("GetTempPath", StringComparison.Ordinal) ||
                    src.Contains("TempPath", StringComparison.OrdinalIgnoreCase),
                    "WindowsAgent.Tests must use isolated temp directories");
                return "WindowsAgent.Tests temp directory isolation verified";
            }));

        results.Add(CheckRunner.Run("T2-F11-03", TierName, "F11",
            "WindowsAgent.Tests includes negative assertions (Assert.False / Assert.Throws)",
            TestScope.RepoAssertion, options, () =>
            {
                var src = SuiteHelpers.ReadCombinedSource(repoContext, @"windows\WindowsAgent.Tests", ".cs");
                CheckRunner.AssertTrue(src.Length > 0, "WindowsAgent.Tests missing");
                CheckRunner.AssertTrue(src.Contains("Assert.False", StringComparison.Ordinal) &&
                    (src.Contains("Assert.Throws", StringComparison.Ordinal) || src.Contains("Assert.ThrowsAsync", StringComparison.Ordinal)),
                    "WindowsAgent.Tests must include genuine negative assertions (Assert.False + Assert.Throws)");
                return "Negative assertions verified in WindowsAgent.Tests";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F11-04", TierName, "F11",
            "Default parallel xUnit execution completes with 0 file-lock or port-collision failures",
            TestScope.RepoAssertion, options, async () =>
            {
                var summary = await repoContext.TestWindowsAgentAsync(ct);
                CheckRunner.AssertTrue(summary.ProjectExists && summary.Failed == 0 && summary.Passed >= 1,
                    $"Parallel xUnit run failed (Passed={summary.Passed}, Failed={summary.Failed})");
                return $"Parallel xUnit run passed ({summary.Passed} tests, 0 failures)";
            }));

        results.Add(CheckRunner.Run("T2-F11-05", TierName, "F11",
            "WindowsAgent.Tests.csproj TargetFramework matches WindowsAgent.csproj",
            TestScope.RepoAssertion, options, () =>
            {
                var appDoc = repoContext.LoadXml(@"windows\WindowsAgent\WindowsAgent.csproj");
                var testDoc = repoContext.LoadXml(@"windows\WindowsAgent.Tests\WindowsAgent.Tests.csproj");
                var appTfm = appDoc.Descendants("TargetFramework").FirstOrDefault()?.Value?.Trim();
                var testTfm = testDoc.Descendants("TargetFramework").FirstOrDefault()?.Value?.Trim();
                CheckRunner.AssertEqual(appTfm, testTfm, "TargetFramework parity mismatch");
                return $"TargetFramework parity confirmed ({testTfm})";
            }));

        // ─── F12 Boundaries (Hybrid: Loopback negative + Repo verification) ───────
        results.Add(await CheckRunner.RunAsync("T2-F12-01", TierName, "F12",
            "Blank or 'unknown' deviceId in key_exchange rejected (4403) in harness and repo",
            TestScope.Hybrid, options, async () =>
            {
                await using var peer = new LoopbackMockPeer();
                await peer.StartAsync(ct);
                foreach (var badId in new[] { "", "unknown" })
                {
                    using var idKey = new SyncWireCrypto.IdentityKeyPair();
                    using var crypto = new SyncWireCrypto.SyncWireSessionCrypto();
                    crypto.GenerateKeyPair();
                    var nonce = SyncWireCrypto.GenerateNonceBase64();
                    var pub = crypto.GetPublicKeyBase64();
                    var c2s = new KeyExchangeC2S
                    {
                        DeviceId = badId,
                        DeviceName = "BadClient",
                        PubKey = pub,
                        IdentityPubKey = idKey.PublicKeySpkiBase64,
                        ClientNonce = nonce,
                        Signature = idKey.SignData(SyncWireCrypto.BuildC2STranscript(badId, pub, idKey.PublicKeySpkiBase64, nonce))
                    };
                    using var ws = new ClientWebSocket();
                    await ws.ConnectAsync(new Uri(peer.WsUrl), ct);
                    await SuiteHelpers.SendTextAsync(ws, JsonSerializer.Serialize(c2s), ct);
                    var (res, _) = await SuiteHelpers.ReceiveFrameOrCloseAsync(ws, TimeSpan.FromSeconds(2), ct);
                    CheckRunner.AssertEqual(WebSocketMessageType.Close, res.MessageType, $"Blank/unknown deviceId '{badId}' must close WS");
                    CheckRunner.AssertEqual((WebSocketCloseStatus)4403, res.CloseStatus ?? 0, "Expected 4403 close status");
                }

                var svc = SuiteHelpers.StripKotlinComments(
                    repoContext.ReadText(@"android\app\src\main\java\com\example\devicesync\SyncForegroundService.kt"));
                CheckRunner.AssertTrue(!svc.Contains("?: \"unknown\"", StringComparison.Ordinal) &&
                    svc.Contains("VIOLATED_POLICY", StringComparison.Ordinal),
                    "SyncForegroundService must reject blank/unknown deviceId instead of defaulting to \"unknown\"");
                return "Blank and 'unknown' deviceId rejected with 4403 in harness and Android service";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F12-02", TierName, "F12",
            "Spoofed deviceId with wrong or legacy-empty identityPubKey rejected (4403) without overwrite",
            TestScope.Hybrid, options, async () =>
            {
                await using var peer = new LoopbackMockPeer();
                await peer.StartAsync(ct);
                using var legitId = new SyncWireCrypto.IdentityKeyPair();
                using var attackerId = new SyncWireCrypto.IdentityKeyPair();
                const string pinnedId = "pinned-win-01";
                peer.PinTrustedDevice(pinnedId, legitId.PublicKeySpkiBase64);
                peer.PinTrustedDevice("legacy-empty-01", "");

                foreach (var (targetDev, key) in new[] { (pinnedId, attackerId), ("legacy-empty-01", attackerId) })
                {
                    using var crypto = new SyncWireCrypto.SyncWireSessionCrypto();
                    crypto.GenerateKeyPair();
                    var nonce = SyncWireCrypto.GenerateNonceBase64();
                    var pub = crypto.GetPublicKeyBase64();
                    var c2s = new KeyExchangeC2S
                    {
                        DeviceId = targetDev,
                        DeviceName = "Spoofer",
                        PubKey = pub,
                        IdentityPubKey = key.PublicKeySpkiBase64,
                        ClientNonce = nonce,
                        Signature = key.SignData(SyncWireCrypto.BuildC2STranscript(targetDev, pub, key.PublicKeySpkiBase64, nonce))
                    };
                    using var ws = new ClientWebSocket();
                    await ws.ConnectAsync(new Uri(peer.WsUrl), ct);
                    await SuiteHelpers.SendTextAsync(ws, JsonSerializer.Serialize(c2s), ct);
                    var (res, _) = await SuiteHelpers.ReceiveFrameOrCloseAsync(ws, TimeSpan.FromSeconds(2), ct);
                    CheckRunner.AssertEqual(WebSocketMessageType.Close, res.MessageType, $"Spoof for {targetDev} must close");
                    CheckRunner.AssertEqual((WebSocketCloseStatus)4403, res.CloseStatus ?? 0, "Expected 4403");
                }
                CheckRunner.AssertEqual(legitId.PublicKeySpkiBase64, peer.TrustedDevices[pinnedId],
                    "Pinned identityPubKey was overwritten!");

                var androidSrc = SuiteHelpers.ReadCombinedSource(repoContext, @"android\app\src\main\java\com\example\devicesync", ".kt");
                CheckRunner.AssertTrue(androidSrc.Contains("identityPubKey", StringComparison.Ordinal) &&
                    androidSrc.Contains("SYNC_KEY_EXCHANGE_C2S|v3|", StringComparison.Ordinal),
                    "Android lacks v3 identityPubKey anti-spoofing check");
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F12 anti-spoofing",
                    "spoof", "mismatch", "identityPubKey");
                return "Spoofed deviceId & legacy empty key rejected with 4403 without overwriting pinned key";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F12-03", TierName, "F12",
            "Tampered ephemeral ECDHE pubKey aborts handshake before session_init",
            TestScope.Hybrid, options, async () =>
            {
                await using var peer = new LoopbackMockPeer { SimulateMitmTamperServerPubKey = true };
                await peer.StartAsync(ct);

                bool aborted = false;
                try
                {
                    using var hs = await SuiteHelpers.PerformClientHandshakeAsync(peer, ct: ct);
                }
                catch (CheckAssertionException)
                {
                    aborted = true;
                }
                CheckRunner.AssertTrue(aborted, "Client failed to reject MITM-tampered server ephemeral pubKey");

                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F12 tampered pubKey",
                    "SessionCrypto", "Signature", "Tamper", "Invalid");
                return "Tampered ECDHE pubKey rejected before session_init";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F12-04", TierName, "F12",
            "1-bit tampered ECDSA signature fails verification on C2S and S2C",
            TestScope.Hybrid, options, async () =>
            {
                await using var peer = new LoopbackMockPeer();
                await peer.StartAsync(ct);

                using var idKey = new SyncWireCrypto.IdentityKeyPair();
                using var crypto = new SyncWireCrypto.SyncWireSessionCrypto();
                crypto.GenerateKeyPair();
                var nonce = SyncWireCrypto.GenerateNonceBase64();
                var pub = crypto.GetPublicKeyBase64();
                var sigBytes = Convert.FromBase64String(
                    idKey.SignData(SyncWireCrypto.BuildC2STranscript("dev-sig-tamper", pub, idKey.PublicKeySpkiBase64, nonce)));
                sigBytes[^1] ^= 0x01;

                var c2s = new KeyExchangeC2S
                {
                    DeviceId = "dev-sig-tamper",
                    DeviceName = "BadSig",
                    PubKey = pub,
                    IdentityPubKey = idKey.PublicKeySpkiBase64,
                    ClientNonce = nonce,
                    Signature = Convert.ToBase64String(sigBytes)
                };
                using var ws = new ClientWebSocket();
                await ws.ConnectAsync(new Uri(peer.WsUrl), ct);
                await SuiteHelpers.SendTextAsync(ws, JsonSerializer.Serialize(c2s), ct);
                var (res, _) = await SuiteHelpers.ReceiveFrameOrCloseAsync(ws, TimeSpan.FromSeconds(2), ct);
                CheckRunner.AssertEqual(WebSocketMessageType.Close, res.MessageType, "Invalid C2S signature must close WS");
                CheckRunner.AssertEqual((WebSocketCloseStatus)4403, res.CloseStatus ?? 0, "Expected 4403");

                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F12 Android invalid sig",
                    "signature", "tamper", "SessionCrypto");
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F12 Windows invalid sig",
                    "Signature", "Invalid", "SessionCrypto");
                return "1-bit tampered ECDSA signature rejected across harness, Android, and Windows";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F12-05", TierName, "F12",
            "Unencrypted WS clipboard or session_init injection is dropped/rejected",
            TestScope.Hybrid, options, async () =>
            {
                await using var peer = new LoopbackMockPeer();
                await peer.StartAsync(ct);
                using var hs = await SuiteHelpers.PerformClientHandshakeAsync(peer, ct: ct);

                await SuiteHelpers.SendTextAsync(hs.WebSocket, JsonSerializer.Serialize(new ClipboardPayload
                {
                    ClipboardId = Guid.NewGuid().ToString("D"),
                    Source = "windows",
                    Content = "PLAINTEXT_INJECT"
                }), ct);
                await SuiteHelpers.SendTextAsync(hs.WebSocket, JsonSerializer.Serialize(new SessionInitPayload
                {
                    SessionToken = "forged-token",
                    NetworkMode = "HOTSPOT_DIRECT"
                }), ct);

                var deadline = DateTime.UtcNow.AddSeconds(2);
                while (peer.RejectedUnencryptedFramesCount < 2 && DateTime.UtcNow < deadline)
                    await Task.Delay(20, ct);

                CheckRunner.AssertEqual(2, peer.RejectedUnencryptedFramesCount, "Expected both plaintext frames rejected");
                CheckRunner.AssertTrue(peer.ReceivedClipboards.IsEmpty, "Plaintext clipboard leaked into ReceivedClipboards");

                var svc = SuiteHelpers.StripKotlinComments(
                    repoContext.ReadText(@"android\app\src\main\java\com\example\devicesync\SyncForegroundService.kt"));
                CheckRunner.AssertTrue(svc.Contains("fromEncryptedEnvelope", StringComparison.Ordinal),
                    "SyncForegroundService.routeMessage must enforce fromEncryptedEnvelope");
                return "Plaintext clipboard/session_init injection rejected in harness and repo";
            }));

        // ─── F13 Boundaries ───────────────────────────────────────────────────────
        results.Add(await CheckRunner.RunAsync("T2-F13-01", TierName, "F13",
            "Invalid androidPort (0, -1, 65536) in devicesync_connect_to_android is rejected",
            TestScope.Hybrid, options, async () =>
            {
                await using var peer = new LoopbackMockPeer();
                await peer.StartAsync(ct);
                foreach (var badPort in new[] { 0, -1, 65536 })
                {
                    await SuiteHelpers.SendUdpConnectSignalAsync(peer.UdpPort, new ConnectToAndroidMsg
                    {
                        TargetDeviceId = peer.WindowsPeerDeviceId,
                        AndroidDeviceId = "and-1",
                        AndroidDeviceName = "Phone",
                        AndroidPort = badPort
                    }, ct);
                }
                var deadline = DateTime.UtcNow.AddSeconds(2);
                while (peer.RejectedConnectSignalsCount < 3 && DateTime.UtcNow < deadline)
                    await Task.Delay(20, ct);
                CheckRunner.AssertEqual(3, peer.RejectedConnectSignalsCount, "All 3 invalid ports must be rejected");
                CheckRunner.AssertTrue(peer.ReceivedConnectSignals.IsEmpty, "Invalid port triggered connect signal");

                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F13 invalid port",
                    "Port", "ConnectSignal", "NetworkMonitor");
                return "Invalid androidPort (0, -1, 65536) rejected in harness and WindowsAgent.Tests";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F13-02", TierName, "F13",
            "Mismatched targetDeviceId in devicesync_connect_to_android is ignored",
            TestScope.Hybrid, options, async () =>
            {
                await using var peer = new LoopbackMockPeer { WindowsPeerDeviceId = "win-local-1" };
                await peer.StartAsync(ct);
                await SuiteHelpers.SendUdpConnectSignalAsync(peer.UdpPort, new ConnectToAndroidMsg
                {
                    TargetDeviceId = "other-pc-uuid",
                    AndroidDeviceId = "and-1",
                    AndroidDeviceName = "Phone",
                    AndroidPort = 7777
                }, ct);
                var deadline = DateTime.UtcNow.AddSeconds(2);
                while (peer.RejectedConnectSignalsCount < 1 && DateTime.UtcNow < deadline)
                    await Task.Delay(20, ct);
                CheckRunner.AssertEqual(1, peer.RejectedConnectSignalsCount, "Mismatched targetDeviceId must be ignored");
                CheckRunner.AssertTrue(peer.ReceivedConnectSignals.IsEmpty, "Mismatched targetDeviceId triggered connect");

                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F13 mismatched targetDeviceId",
                    "TargetDeviceId", "NetworkMonitor");
                return "Mismatched targetDeviceId ignored in harness and WindowsAgent.Tests";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F13-03", TierName, "F13",
            "Malformed or truncated UDP 7778 datagram does not crash Windows listener loop",
            TestScope.RepoAssertion, options, async () =>
            {
                var netMon = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\NetworkMonitor.cs"));
                CheckRunner.AssertTrue(netMon.Contains("7778", StringComparison.Ordinal),
                    "NetworkMonitor.cs must listen on UDP 7778");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F13 malformed UDP",
                    "Malformed", "Invalid", "NetworkMonitor");
                return "Malformed UDP datagram resilience verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F13-04", TierName, "F13",
            "UDP listener startup handles SocketException / ReuseAddress gracefully",
            TestScope.RepoAssertion, options, async () =>
            {
                var netMon = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\NetworkMonitor.cs"));
                CheckRunner.AssertTrue(netMon.Contains("ReuseAddress", StringComparison.Ordinal) ||
                    netMon.Contains("SocketException", StringComparison.Ordinal),
                    "NetworkMonitor.cs must configure ReuseAddress or catch SocketException");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F13 UDP port busy",
                    "NetworkMonitor", "Udp");
                return "UDP SocketException / ReuseAddress handling verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F13-05", TierName, "F13",
            "Connect signal validates androidDeviceId, protocol, and port 1..65535",
            TestScope.RepoAssertion, options, async () =>
            {
                var netMon = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\NetworkMonitor.cs"));
                CheckRunner.AssertTrue(netMon.Contains("devicesync_connect_to_android", StringComparison.Ordinal) &&
                    netMon.Contains("65535", StringComparison.Ordinal),
                    "NetworkMonitor.cs must validate port bounds 1..65535");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F13 connect signal contract",
                    "devicesync_connect_to_android", "NetworkMonitor");
                return "Connect-signal field & port bounds validation verified";
            }));

        // ─── F14 Boundaries ───────────────────────────────────────────────────────
        results.Add(await CheckRunner.RunAsync("T2-F14-01", TierName, "F14",
            "Duplicate devicesync_windows_here beacons update in-place without duplicating UI rows",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F14 duplicate beacons",
                    "Duplicate", "Deduplicate", "WindowsHere", "Discovery");
                return "Duplicate beacon deduplication verified in Android JUnit";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F14-02", TierName, "F14",
            "DHCP IP change for existing Windows deviceId updates IP in-place",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F14 IP update",
                    "Ip", "Update", "Discovery", "WindowsHere");
                return "DHCP IP lease change update verified in Android JUnit";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F14-03", TierName, "F14",
            "Stale Windows peer past TTL is pruned/marked offline while Trusted DB row remains",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F14 stale peer TTL",
                    "Stale", "Ttl", "Offline", "Prune");
                return "Stale Windows peer TTL pruning verified in Android JUnit";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F14-04", TierName, "F14",
            "Malformed devicesync_windows_here missing deviceId or deviceName is ignored safely",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F14 malformed beacon",
                    "Malformed", "Blank", "Invalid", "WindowsHere");
                return "Malformed devicesync_windows_here rejection verified in Android JUnit";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F14-05", TierName, "F14",
            "Invalid port (<=0 or >65535) in devicesync_windows_here is dropped/sanitized safely",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F14 invalid beacon port",
                    "Port", "65535", "Invalid", "WindowsHere");
                return "Invalid beacon port handling verified in Android JUnit";
            }));

        // ─── F15 Boundaries ───────────────────────────────────────────────────────
        results.Add(await CheckRunner.RunAsync("T2-F15-01", TierName, "F15",
            "0 discovered peers renders clean empty state + manual connect/refresh without crash",
            TestScope.RepoAssertion, options, async () =>
            {
                var winUi = SuiteHelpers.ReadCombinedSource(repoContext, @"windows\WindowsAgent", ".xaml", false);
                var andUi = SuiteHelpers.ReadCombinedSource(repoContext, @"android\app\src\main\java\com\example\devicesync\ui", ".kt");
                CheckRunner.AssertTrue(winUi.Contains("Available Devices", StringComparison.OrdinalIgnoreCase) &&
                    andUi.Contains("Available Devices", StringComparison.OrdinalIgnoreCase),
                    "Both Windows and Android must implement Available Devices UI");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F15 empty devices", "Empty", "AvailableDevices");
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F15 empty devices", "Empty", "AvailableDevices", "Discovery");
                return "0-devices empty state verified on both platforms";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F15-02", TierName, "F15",
            "Unreachable candidate IP does not hang ProbeCandidateListAsync and still returns live peer",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F15 unreachable timeout",
                    "Timeout", "Unreachable", "Probe", "Candidate");
                return "ProbeCandidateListAsync timeout resilience verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F15-03", TierName, "F15",
            "Invalid manual IP input ('999.999.1.1', '', 'not-an-ip') shows validation error without FormatException",
            TestScope.RepoAssertion, options, async () =>
            {
                var winCode = SuiteHelpers.ReadCombinedSource(repoContext, @"windows\WindowsAgent", ".cs");
                CheckRunner.AssertTrue(winCode.Contains("IPAddress.TryParse", StringComparison.Ordinal),
                    "Windows manual IP connect must use IPAddress.TryParse");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F15 invalid manual IP",
                    "InvalidIp", "TryParse", "999.999");
                return "Invalid manual IP validation verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F15-04", TierName, "F15",
            "Switching active peer cleanly closes previous session before connecting to newly selected peer",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F15 switch peer",
                    "Switch", "Disconnect", "Selected", "AvailableDevices");
                return "Active peer switching cleanup verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F15-05", TierName, "F15",
            "3+ simultaneous peers with identical deviceName remain distinct by (deviceId, ip)",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F15 duplicate names 3+ peers",
                    "Distinct", "SameName", "DeviceId", "AvailableDevices");
                return "Distinct tracking of 3+ peers with identical names verified";
            }));

        // ─── F16 Boundaries ───────────────────────────────────────────────────────
        results.Add(await CheckRunner.RunAsync("T2-F16-01", TierName, "F16",
            "Corrupt/invalid settings.json falls back to safe defaults without startup crash",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F16 corrupt settings.json",
                    "Corrupt", "Malformed", "StorageSettings");
                return "Corrupt settings.json default fallback verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F16-02", TierName, "F16",
            "Blank DeviceDisplayName defaults safely and invalid DownloadFolder preserves prior valid path",
            TestScope.RepoAssertion, options, async () =>
            {
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F16 blank name / invalid folder",
                    "Blank", "Whitespace", "DownloadFolder", "StorageSettings");
                return "Blank DeviceDisplayName and invalid DownloadFolder validation verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F16-03", TierName, "F16",
            "Legacy .txt settings files migrate once into settings.json preserving device_id/last_ip",
            TestScope.RepoAssertion, options, async () =>
            {
                var settingsCs = SuiteHelpers.StripCSharpComments(
                    repoContext.ReadText(@"windows\WindowsAgent\StorageSettings.cs"));
                CheckRunner.AssertTrue(settingsCs.Contains("settings.json", StringComparison.Ordinal) &&
                    settingsCs.Contains("device_id.txt", StringComparison.Ordinal),
                    "StorageSettings.cs must migrate legacy .txt files into settings.json");
                var winTests = await repoContext.TestWindowsAgentAsync(ct);
                SuiteHelpers.AssertWindowsUnitTestsPassAndCover(repoContext, winTests, "F16 legacy txt migration",
                    "Migrate", "Legacy", "StorageSettings");
                return "Legacy .txt -> settings.json migration verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F16-04", TierName, "F16",
            "Android Settings Cancel discards edits and blank display name falls back to Build.MODEL",
            TestScope.RepoAssertion, options, async () =>
            {
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F16 Android cancel/blank name",
                    "Blank", "Cancel", "DisplayName", "StoragePreferences");
                return "Android Settings cancel & blank name fallback verified";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F16-05", TierName, "F16",
            "Android Room v3 -> v4 migration adds identityPubKey without destructive fallback wipe",
            TestScope.RepoAssertion, options, async () =>
            {
                var dbKt = SuiteHelpers.StripKotlinComments(
                    repoContext.ReadText(@"android\app\src\main\java\com\example\devicesync\data\SyncDatabase.kt"));
                CheckRunner.AssertTrue(Regex.IsMatch(dbKt, @"version\s*=\s*4\b"),
                    "SyncDatabase must be bumped to version = 4");
                CheckRunner.AssertTrue(dbKt.Contains("MIGRATION_3_4", StringComparison.Ordinal) &&
                    dbKt.Contains("identityPubKey", StringComparison.Ordinal) &&
                    !dbKt.Contains("fallbackToDestructiveMigration", StringComparison.Ordinal),
                    "SyncDatabase must define MIGRATION_3_4 adding identityPubKey without destructive migration");
                var gradle = await repoContext.RunAndroidAssembleAndTestAsync(false, options.GradleOffline, ct);
                SuiteHelpers.AssertAndroidUnitTestsPassAndCover(repoContext, gradle, "F16 Room v3->v4 migration",
                    "Migration", "TrustedDevice", "identityPubKey");
                return "Room v3 -> v4 non-destructive migration verified";
            }));

        // ─── F17 Boundaries ───────────────────────────────────────────────────────
        results.Add(CheckRunner.Run("T2-F17-01", TierName, "F17",
            "EXPANSION_PLAN.md excludes out-of-scope features (notification mirroring, call intercept, screen mirroring)",
            TestScope.RepoAssertion, options, () =>
            {
                var path = SuiteHelpers.FindExpansionPlanPath(repoContext)
                    ?? throw new CheckAssertionException("EXPANSION_PLAN.md missing");
                var doc = File.ReadAllText(path, Encoding.UTF8);
                // Check that it does not propose adding those out-of-scope features
                foreach (var forbidden in new[] { "notification mirroring", "call intercept", "screen mirroring" })
                {
                    if (doc.Contains(forbidden, StringComparison.OrdinalIgnoreCase))
                    {
                        CheckRunner.AssertTrue(
                            doc.Contains("out of scope", StringComparison.OrdinalIgnoreCase) ||
                            doc.Contains("not included", StringComparison.OrdinalIgnoreCase) ||
                            doc.Contains("excluded", StringComparison.OrdinalIgnoreCase) ||
                            doc.Contains("strictly", StringComparison.OrdinalIgnoreCase),
                            $"EXPANSION_PLAN.md mentions '{forbidden}' without explicitly excluding it");
                    }
                }
                return "EXPANSION_PLAN.md remains strictly scoped to clipboard & file sharing";
            }));

        results.Add(await CheckRunner.RunAsync("T2-F17-02", TierName, "F17",
            "Zero A2A/W2W classes or server/client endpoints exist in git diff main -- windows/ android/",
            TestScope.RepoAssertion, options, async () =>
            {
                var path = SuiteHelpers.FindExpansionPlanPath(repoContext);
                CheckRunner.AssertTrue(path != null, "EXPANSION_PLAN.md must exist");
                var diff = await repoContext.RunGitAsync("diff main -- windows/ android/", ct);
                foreach (var marker in new[] { "A2A", "W2W", "AndroidToAndroid", "WindowsToWindows", "HttpListener" })
                {
                    CheckRunner.AssertTrue(!diff.StdOut.Contains(marker, StringComparison.OrdinalIgnoreCase),
                        $"Found expansion implementation marker '{marker}' in git diff");
                }
                return "git diff contains zero A2A/W2W implementation symbols";
            }));

        results.Add(CheckRunner.Run("T2-F17-03", TierName, "F17",
            "EXPANSION_PLAN.md addresses A2A role collision, W2W firewall/WDAC, and Hotspot/Wi-Fi encryption",
            TestScope.RepoAssertion, options, () =>
            {
                var path = SuiteHelpers.FindExpansionPlanPath(repoContext)
                    ?? throw new CheckAssertionException("EXPANSION_PLAN.md missing");
                var doc = File.ReadAllText(path, Encoding.UTF8);
                CheckRunner.AssertTrue(
                    (doc.Contains("role", StringComparison.OrdinalIgnoreCase) || doc.Contains("election", StringComparison.OrdinalIgnoreCase) || doc.Contains("tie-break", StringComparison.OrdinalIgnoreCase)) &&
                    doc.Contains("WDAC", StringComparison.OrdinalIgnoreCase) &&
                    doc.Contains("firewall", StringComparison.OrdinalIgnoreCase) &&
                    doc.Contains("CHUNKED_AES_GCM", StringComparison.Ordinal),
                    "EXPANSION_PLAN.md missing A2A role negotiation, W2W firewall/WDAC, or CHUNKED_AES_GCM coverage");
                return "A2A role collision, W2W firewall/WDAC, and encryption rules addressed";
            }));

        results.Add(CheckRunner.Run("T2-F17-04", TierName, "F17",
            "EXPANSION_PLAN.md reuses v3.0 ECDHE/ECDSA/SAS and CHUNKED_AES_GCM/NONE contracts",
            TestScope.RepoAssertion, options, () =>
            {
                var path = SuiteHelpers.FindExpansionPlanPath(repoContext)
                    ?? throw new CheckAssertionException("EXPANSION_PLAN.md missing");
                var doc = File.ReadAllText(path, Encoding.UTF8);
                CheckRunner.AssertTrue(doc.Contains("ECDHE", StringComparison.OrdinalIgnoreCase) &&
                    doc.Contains("ECDSA", StringComparison.OrdinalIgnoreCase) &&
                    doc.Contains("SAS", StringComparison.Ordinal),
                    "EXPANSION_PLAN.md must reuse v3.0 ECDHE/ECDSA/SAS security contracts");
                return "v3.0 cryptographic protocol reuse confirmed in EXPANSION_PLAN.md";
            }));

        results.Add(CheckRunner.Run("T2-F17-05", TierName, "F17",
            "EXPANSION_PLAN.md contains no broken references to removed AGENTS.md, instructions.md, or .agents/teamwork/",
            TestScope.RepoAssertion, options, () =>
            {
                var path = SuiteHelpers.FindExpansionPlanPath(repoContext)
                    ?? throw new CheckAssertionException("EXPANSION_PLAN.md missing");
                var doc = File.ReadAllText(path, Encoding.UTF8);
                foreach (var badRef in new[] { "AGENTS.md", "instructions.md", ".agents/teamwork", ".agents\\teamwork" })
                    CheckRunner.AssertTrue(!doc.Contains(badRef, StringComparison.OrdinalIgnoreCase),
                        $"EXPANSION_PLAN.md references removed/internal path '{badRef}'");
                return "EXPANSION_PLAN.md link/path hygiene verified";
            }));

        return results;
    }
}
