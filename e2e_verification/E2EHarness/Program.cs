using E2EHarness.Context;
using E2EHarness.Models;
using E2EHarness.Reporting;
using E2EHarness.Suites;

namespace E2EHarness;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        HarnessOptions options;
        try
        {
            options = ParseArgs(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine($"Argument error: {ex.Message}");
            return 2;
        }

        options.RepoRoot = RepoVerificationContext.DiscoverRepoRoot(options.RepoRoot);
        if (string.IsNullOrWhiteSpace(options.ReportDir))
            options.ReportDir = Path.Combine(options.RepoRoot, "e2e_verification", "reports");

        var repoContext = new RepoVerificationContext(options.RepoRoot, options.SelfTest);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        var gitBranch = await repoContext.GetCurrentBranchAsync(cts.Token);
        var gitCommit = await repoContext.GetHeadCommitAsync(cts.Token);

        var (checks, totalDurationMs) = await SuiteRegistry.ExecuteAsync(options, repoContext, cts.Token);

        var passed = checks.Count(c => c.Status == TestStatus.Pass);
        var failed = checks.Count(c => c.Status == TestStatus.Fail);
        var skipped = checks.Count(c => c.Status == TestStatus.Skip);

        var report = new E2EReport
        {
            SchemaVersion = "1.0",
            TimestampUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            Mode = options.SelfTest ? "self-test" : "standard",
            RequestedTier = options.Tier,
            GitBranch = gitBranch,
            GitCommit = gitCommit,
            Summary = new ReportSummary
            {
                Total = checks.Count,
                Passed = passed,
                Failed = failed,
                Skipped = skipped,
                DurationMs = totalDurationMs
            },
            Checks = checks
        };

        var (jsonPath, summaryPath) = ReportWriter.WriteReports(report, options.ReportDir);

        Console.WriteLine(ReportWriter.FormatSummaryText(report));
        Console.WriteLine($"JSON Report   : {jsonPath}");
        Console.WriteLine($"Text Summary  : {summaryPath}");

        return failed == 0 ? 0 : 1;
    }

    private static HarnessOptions ParseArgs(string[] args)
    {
        var opts = new HarnessOptions();
        for (int i = 0; i < args.Length; i++)
        {
            var raw = args[i];
            string key;
            string? inlineVal = null;

            int eqIdx = raw.IndexOf('=');
            if (eqIdx > 0)
            {
                key = raw[..eqIdx].TrimStart('-').ToLowerInvariant();
                inlineVal = raw[(eqIdx + 1)..];
            }
            else
            {
                key = raw.TrimStart('-').ToLowerInvariant();
            }

            string NextValue(string flag)
            {
                if (inlineVal != null) return inlineVal;
                if (i + 1 >= args.Length)
                    throw new ArgumentException($"Missing value for '{flag}'.");
                return args[++i];
            }

            switch (key)
            {
                case "tier":
                    opts.Tier = NextValue(raw);
                    break;
                case "self-test":
                case "selftest":
                    opts.SelfTest = true;
                    break;
                case "target-ip":
                case "targetip":
                    opts.TargetIp = NextValue(raw);
                    break;
                case "port":
                    if (!int.TryParse(NextValue(raw), out var port) || port < 1 || port > 65535)
                        throw new ArgumentException("Invalid --port value (must be 1..65535).");
                    opts.Port = port;
                    break;
                case "report-dir":
                case "reportdir":
                    opts.ReportDir = NextValue(raw);
                    break;
                case "repo-root":
                case "reporoot":
                    opts.RepoRoot = NextValue(raw);
                    break;
                case "gradle-offline":
                case "gradleoffline":
                    opts.GradleOffline = true;
                    break;
                default:
                    throw new ArgumentException($"Unknown argument '{raw}'.");
            }
        }
        return opts;
    }
}
