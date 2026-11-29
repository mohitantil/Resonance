using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace E2EHarness.Context;

public sealed class CommandResult
{
    public int ExitCode { get; init; }
    public string StdOut { get; init; } = "";
    public string StdErr { get; init; } = "";
    public long DurationMs { get; init; }
    public bool TimedOut { get; init; }
    public bool Succeeded => !TimedOut && ExitCode == 0;
}

public sealed class DotnetTestSummary
{
    public bool ProjectExists { get; init; }
    public CommandResult? Command { get; init; }
    public int Total { get; init; }
    public int Passed { get; init; }
    public int Failed { get; init; }
    public int Skipped { get; init; }
    public IReadOnlyList<string> PassedOrReportedSummaryLines { get; init; } = Array.Empty<string>();
}

public sealed class JUnitTestCaseRecord
{
    public string ClassName { get; init; } = "";
    public string Name { get; init; } = "";
    public bool Failed { get; init; }
    public bool Skipped { get; init; }
    public string? FailureMessage { get; init; }
}

public sealed class AndroidGradleResult
{
    public CommandResult? Command { get; init; }
    public int TotalTests { get; init; }
    public int Failures { get; init; }
    public int Errors { get; init; }
    public int Skipped { get; init; }
    public IReadOnlyList<JUnitTestCaseRecord> TestCases { get; init; } = Array.Empty<JUnitTestCaseRecord>();
    public string? MergedManifestPath { get; init; }
    public string? DebugApkPath { get; init; }
    public bool LintExecuted { get; init; }
}

public sealed class ProcessLockInfo
{
    public bool IsLocked { get; init; }
    public string Details { get; init; } = "";
}

public sealed class RepoVerificationContext
{
    private readonly bool _selfTestMode;
    private readonly SemaphoreSlim _windowsBuildLock = new(1, 1);
    private readonly SemaphoreSlim _windowsTestLock = new(1, 1);
    private readonly SemaphoreSlim _androidGradleLock = new(1, 1);

    private CommandResult? _cachedWindowsBuild;
    private DotnetTestSummary? _cachedWindowsTests;
    private AndroidGradleResult? _cachedAndroidGradle;

    public RepoVerificationContext(string repoRoot, bool selfTestMode = false)
    {
        RepoRoot = Path.GetFullPath(repoRoot);
        _selfTestMode = selfTestMode;
    }

    public string RepoRoot { get; }
    public string DotnetRootPath => Path.Combine(RepoRoot, "dotnet_sdk");
    public string DotnetExePath => Path.Combine(DotnetRootPath, "dotnet.exe");

    public static string DiscoverRepoRoot(string? explicitRepoRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitRepoRoot))
            return Path.GetFullPath(explicitRepoRoot);

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "windows", "WindowsAgent", "WindowsAgent.csproj")) &&
                Directory.Exists(Path.Combine(dir.FullName, "android")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        var cwd = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (cwd != null)
        {
            if (File.Exists(Path.Combine(cwd.FullName, "windows", "WindowsAgent", "WindowsAgent.csproj")) &&
                Directory.Exists(Path.Combine(cwd.FullName, "android")))
            {
                return cwd.FullName;
            }
            cwd = cwd.Parent;
        }

        return Path.GetFullPath(Directory.GetCurrentDirectory());
    }

    public string ResolvePath(string relativePath)
    {
        return Path.IsPathRooted(relativePath)
            ? relativePath
            : Path.GetFullPath(Path.Combine(RepoRoot, relativePath));
    }

    public bool FileExists(string relativePath) => File.Exists(ResolvePath(relativePath));

    public bool DirectoryExists(string relativePath) => Directory.Exists(ResolvePath(relativePath));

    public string ReadText(string relativePath) => File.ReadAllText(ResolvePath(relativePath), Encoding.UTF8);

    public string[] ReadLines(string relativePath) => File.ReadAllLines(ResolvePath(relativePath), Encoding.UTF8);

    public XDocument LoadXml(string path)
    {
        var full = ResolvePath(path);
        return XDocument.Load(full);
    }

    public IReadOnlyList<string> FindFiles(string relativeDir, string searchPattern, SearchOption option = SearchOption.AllDirectories)
    {
        var fullDir = ResolvePath(relativeDir);
        if (!Directory.Exists(fullDir))
            return Array.Empty<string>();
        return Directory.GetFiles(fullDir, searchPattern, option);
    }

    public async Task<CommandResult> RunGitAsync(string gitArgs, CancellationToken ct = default)
    {
        return await RunProcessAsync(
            "git",
            $"-C \"{RepoRoot}\" {gitArgs}",
            RepoRoot,
            timeout: TimeSpan.FromSeconds(30),
            ct: ct);
    }

    public async Task<string> GetCurrentBranchAsync(CancellationToken ct = default)
    {
        var res = await RunGitAsync("branch --show-current", ct);
        return res.Succeeded ? res.StdOut.Trim() : "unknown";
    }

    public async Task<string> GetHeadCommitAsync(CancellationToken ct = default)
    {
        var res = await RunGitAsync("rev-parse --short=12 HEAD", ct);
        return res.Succeeded ? res.StdOut.Trim() : "unknown";
    }

    public async Task<IReadOnlyList<string>> GetGitStatusPorcelainAsync(CancellationToken ct = default)
    {
        var res = await RunGitAsync("status --porcelain", ct);
        if (!res.Succeeded) return Array.Empty<string>();
        return res.StdOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
    }

    public async Task<IReadOnlyList<string>> GetTrackedFilesAsync(CancellationToken ct = default)
    {
        var res = await RunGitAsync("ls-files", ct);
        if (!res.Succeeded) return Array.Empty<string>();
        return res.StdOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
    }

    public async Task<IReadOnlyList<string>> GetDiffFilesAsync(string rangeOrArgs, CancellationToken ct = default)
    {
        var res = await RunGitAsync($"diff --name-only {rangeOrArgs}", ct);
        if (!res.Succeeded) return Array.Empty<string>();
        return res.StdOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
    }

    public async Task<CommandResult> GetMergeBaseAsync(string refA, string refB, CancellationToken ct = default)
    {
        return await RunGitAsync($"merge-base {refA} {refB}", ct);
    }

    public async Task<ProcessLockInfo> CheckWindowsAgentProcessLockAsync(CancellationToken ct = default)
    {
        const string psCmd =
            "Get-CimInstance Win32_Process | Where-Object { $_.Name -eq 'WindowsAgent.exe' -or ($_.Name -eq 'dotnet.exe' -and $_.CommandLine -like '*WindowsAgent*') } | Select-Object -ExpandProperty ProcessId";
        var res = await RunProcessAsync(
            "powershell",
            $"-NoProfile -ExecutionPolicy Bypass -Command \"{psCmd}\"",
            RepoRoot,
            timeout: TimeSpan.FromSeconds(15),
            ct: ct);

        var pids = res.StdOut
            .Split(new[] { '\r', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(s => int.TryParse(s, out _))
            .ToList();

        return pids.Count > 0
            ? new ProcessLockInfo { IsLocked = true, Details = $"Active WindowsAgent PIDs: {string.Join(", ", pids)}" }
            : new ProcessLockInfo { IsLocked = false, Details = "No WindowsAgent process lock active" };
    }

    public async Task<CommandResult> BuildWindowsAgentAsync(CancellationToken ct = default)
    {
        if (_selfTestMode)
            throw new InvalidOperationException("Repository builds are disabled in --self-test mode.");

        await _windowsBuildLock.WaitAsync(ct);
        try
        {
            if (_cachedWindowsBuild != null)
                return _cachedWindowsBuild;

            var lockInfo = await CheckWindowsAgentProcessLockAsync(ct);
            if (lockInfo.IsLocked)
            {
                _cachedWindowsBuild = new CommandResult
                {
                    ExitCode = 1,
                    StdErr = $"MSB3027 pre-check blocked: {lockInfo.Details}. Stop running WindowsAgent before building.",
                    DurationMs = 0
                };
                return _cachedWindowsBuild;
            }

            var proj = ResolvePath(@"windows\WindowsAgent\WindowsAgent.csproj");
            var assets = ResolvePath(@"windows\WindowsAgent\obj\project.assets.json");
            var restoreFlag = File.Exists(assets) ? "--no-restore" : "";
            var env = BuildDotnetEnv();

            _cachedWindowsBuild = await RunProcessAsync(
                DotnetExePath,
                $"build \"{proj}\" {restoreFlag} --nologo",
                RepoRoot,
                env,
                TimeSpan.FromMinutes(3),
                ct);
            return _cachedWindowsBuild;
        }
        finally
        {
            _windowsBuildLock.Release();
        }
    }

    public async Task<DotnetTestSummary> TestWindowsAgentAsync(CancellationToken ct = default)
    {
        if (_selfTestMode)
            throw new InvalidOperationException("Repository tests are disabled in --self-test mode.");

        await _windowsTestLock.WaitAsync(ct);
        try
        {
            if (_cachedWindowsTests != null)
                return _cachedWindowsTests;

            var testProj = ResolvePath(@"windows\WindowsAgent.Tests\WindowsAgent.Tests.csproj");
            if (!File.Exists(testProj))
            {
                _cachedWindowsTests = new DotnetTestSummary { ProjectExists = false };
                return _cachedWindowsTests;
            }

            var assets = ResolvePath(@"windows\WindowsAgent.Tests\obj\project.assets.json");
            var restoreFlag = File.Exists(assets) ? "--no-restore" : "";
            var env = BuildDotnetEnv();

            var cmd = await RunProcessAsync(
                DotnetExePath,
                $"test \"{testProj}\" {restoreFlag} --nologo --verbosity normal",
                RepoRoot,
                env,
                TimeSpan.FromMinutes(3),
                ct);

            _cachedWindowsTests = ParseDotnetTestOutput(cmd);
            return _cachedWindowsTests;
        }
        finally
        {
            _windowsTestLock.Release();
        }
    }

    public async Task<AndroidGradleResult> RunAndroidAssembleAndTestAsync(bool includeLint = false, bool offline = false, CancellationToken ct = default)
    {
        if (_selfTestMode)
            throw new InvalidOperationException("Android Gradle builds are disabled in --self-test mode.");

        await _androidGradleLock.WaitAsync(ct);
        try
        {
            if (_cachedAndroidGradle != null && (!includeLint || _cachedAndroidGradle.LintExecuted))
                return _cachedAndroidGradle;

            var androidDir = ResolvePath("android");
            var gradlew = Path.Combine(androidDir, "gradlew.bat");
            var tasks = includeLint
                ? "assembleDebug testDebugUnitTest lintDebug"
                : "assembleDebug testDebugUnitTest";
            if (offline)
                tasks += " --offline";

            var cmd = await RunProcessAsync(
                "cmd.exe",
                $"/c \"\"{gradlew}\" {tasks} --no-daemon\"",
                androidDir,
                timeout: TimeSpan.FromMinutes(10),
                ct: ct);

            var testCases = new List<JUnitTestCaseRecord>();
            int total = 0, failures = 0, errors = 0, skipped = 0;

            var testResultsDir = Path.Combine(androidDir, "app", "build", "test-results", "testDebugUnitTest");
            if (Directory.Exists(testResultsDir))
            {
                foreach (var xmlFile in Directory.GetFiles(testResultsDir, "TEST-*.xml"))
                {
                    var doc = XDocument.Load(xmlFile);
                    var suite = doc.Root;
                    if (suite == null) continue;

                    total += int.TryParse(suite.Attribute("tests")?.Value, out var t) ? t : 0;
                    failures += int.TryParse(suite.Attribute("failures")?.Value, out var f) ? f : 0;
                    errors += int.TryParse(suite.Attribute("errors")?.Value, out var e) ? e : 0;
                    skipped += int.TryParse(suite.Attribute("skipped")?.Value, out var s) ? s : 0;

                    foreach (var tc in suite.Elements("testcase"))
                    {
                        var failureEl = tc.Element("failure") ?? tc.Element("error");
                        var skippedEl = tc.Element("skipped");
                        testCases.Add(new JUnitTestCaseRecord
                        {
                            ClassName = tc.Attribute("classname")?.Value ?? "",
                            Name = tc.Attribute("name")?.Value ?? "",
                            Failed = failureEl != null,
                            Skipped = skippedEl != null,
                            FailureMessage = failureEl?.Attribute("message")?.Value ?? failureEl?.Value
                        });
                    }
                }
            }

            string? mergedManifest = new[]
            {
                Path.Combine(androidDir, "app", "build", "intermediates", "merged_manifests", "debug", "processDebugManifest", "AndroidManifest.xml"),
                Path.Combine(androidDir, "app", "build", "intermediates", "merged_manifests", "debug", "AndroidManifest.xml"),
                Path.Combine(androidDir, "app", "build", "intermediates", "merged_manifest", "debug", "processDebugMainManifest", "AndroidManifest.xml"),
                Path.Combine(androidDir, "app", "build", "intermediates", "merged_manifest", "debug", "AndroidManifest.xml")
            }.FirstOrDefault(File.Exists);

            string? debugApk = Path.Combine(androidDir, "app", "build", "outputs", "apk", "debug", "app-debug.apk");
            if (!File.Exists(debugApk)) debugApk = null;

            _cachedAndroidGradle = new AndroidGradleResult
            {
                Command = cmd,
                TotalTests = total,
                Failures = failures,
                Errors = errors,
                Skipped = skipped,
                TestCases = testCases,
                MergedManifestPath = mergedManifest,
                DebugApkPath = debugApk,
                LintExecuted = includeLint
            };
            return _cachedAndroidGradle;
        }
        finally
        {
            _androidGradleLock.Release();
        }
    }

    private Dictionary<string, string> BuildDotnetEnv()
    {
        var currentPath = Environment.GetEnvironmentVariable("PATH") ?? "";
        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["DOTNET_ROOT"] = DotnetRootPath,
            ["PATH"] = $"{DotnetRootPath};{currentPath}",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1"
        };
    }

    private static DotnetTestSummary ParseDotnetTestOutput(CommandResult cmd)
    {
        var combined = cmd.StdOut + "\n" + cmd.StdErr;
        int total = 0, passed = 0, failed = 0, skipped = 0;

        var totalMatch = Regex.Match(combined, @"Total tests:\s*(\d+)");
        var passedMatch = Regex.Match(combined, @"Passed:\s*(\d+)");
        var failedMatch = Regex.Match(combined, @"Failed:\s*(\d+)");
        var skippedMatch = Regex.Match(combined, @"Skipped:\s*(\d+)");

        if (totalMatch.Success) int.TryParse(totalMatch.Groups[1].Value, out total);
        if (passedMatch.Success) int.TryParse(passedMatch.Groups[1].Value, out passed);
        if (failedMatch.Success) int.TryParse(failedMatch.Groups[1].Value, out failed);
        if (skippedMatch.Success) int.TryParse(skippedMatch.Groups[1].Value, out skipped);

        var summaryLines = combined
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l.Contains("Passed ", StringComparison.Ordinal) ||
                        l.Contains("Failed ", StringComparison.Ordinal) ||
                        l.Contains("Total tests:", StringComparison.Ordinal))
            .Take(50)
            .ToList();

        return new DotnetTestSummary
        {
            ProjectExists = true,
            Command = cmd,
            Total = total,
            Passed = passed,
            Failed = failed,
            Skipped = skipped,
            PassedOrReportedSummaryLines = summaryLines
        };
    }

    public static async Task<CommandResult> RunProcessAsync(
        string fileName,
        string arguments,
        string workingDirectory,
        IDictionary<string, string>? envOverrides = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        using var proc = new Process();
        proc.StartInfo = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        if (envOverrides != null)
        {
            foreach (var kv in envOverrides)
                proc.StartInfo.Environment[kv.Key] = kv.Value;
        }

        var stdoutSb = new StringBuilder();
        var stderrSb = new StringBuilder();

        proc.OutputDataReceived += (_, e) => { if (e.Data != null) lock (stdoutSb) stdoutSb.AppendLine(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (stderrSb) stderrSb.AppendLine(e.Data); };

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout ?? TimeSpan.FromMinutes(2));

        bool timedOut = false;
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            timedOut = true;
            try { proc.Kill(entireProcessTree: true); } catch { }
        }

        sw.Stop();
        return new CommandResult
        {
            ExitCode = timedOut ? -1 : proc.ExitCode,
            StdOut = stdoutSb.ToString(),
            StdErr = stderrSb.ToString(),
            DurationMs = sw.ElapsedMilliseconds,
            TimedOut = timedOut
        };
    }
}
