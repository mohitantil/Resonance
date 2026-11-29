using System.Text;
using System.Text.Json;
using E2EHarness.Models;

namespace E2EHarness.Reporting;

public static class ReportWriter
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static (string JsonPath, string SummaryPath) WriteReports(E2EReport report, string reportDir)
    {
        Directory.CreateDirectory(reportDir);

        var jsonPath = Path.Combine(reportDir, "e2e_report.json");
        var summaryPath = Path.Combine(reportDir, "e2e_summary.txt");

        var json = JsonSerializer.Serialize(report, JsonOptions);
        File.WriteAllText(jsonPath, json, Encoding.UTF8);

        var summaryText = FormatSummaryText(report);
        File.WriteAllText(summaryPath, summaryText, Encoding.UTF8);

        return (jsonPath, summaryPath);
    }

    public static string FormatSummaryText(E2EReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("========================================================================");
        sb.AppendLine("DeviceSync (SyncDevice) Opaque-Box E2E Verification Summary");
        sb.AppendLine("========================================================================");
        sb.AppendLine($"Timestamp (UTC) : {report.TimestampUtc}");
        sb.AppendLine($"Mode            : {report.Mode}");
        sb.AppendLine($"Requested Tier  : {report.RequestedTier}");
        sb.AppendLine($"Git Branch      : {report.GitBranch}");
        sb.AppendLine($"Git Commit      : {report.GitCommit}");
        sb.AppendLine("------------------------------------------------------------------------");

        foreach (var tierGroup in report.Checks.GroupBy(c => c.Tier))
        {
            var tPassed = tierGroup.Count(c => c.Status == TestStatus.Pass);
            var tFailed = tierGroup.Count(c => c.Status == TestStatus.Fail);
            var tSkipped = tierGroup.Count(c => c.Status == TestStatus.Skip);
            sb.AppendLine();
            sb.AppendLine($"[{tierGroup.Key}] Total={tierGroup.Count()} Pass={tPassed} Fail={tFailed} Skip={tSkipped}");

            foreach (var c in tierGroup)
            {
                var tag = c.Status switch
                {
                    TestStatus.Pass => "PASS",
                    TestStatus.Fail => "FAIL",
                    TestStatus.Skip => "SKIP",
                    _ => "FAIL"
                };
                sb.AppendLine($"  [{tag}] {c.Id,-14} ({c.DurationMs,4} ms) | {c.Name}");
                if (!string.IsNullOrWhiteSpace(c.Details))
                    sb.AppendLine($"         Details: {c.Details}");
                if (!string.IsNullOrWhiteSpace(c.Error))
                    sb.AppendLine($"         Error  : {c.Error}");
            }
        }

        sb.AppendLine();
        sb.AppendLine("========================================================================");
        sb.AppendLine(
            $"TOTAL: {report.Summary.Total} | PASSED: {report.Summary.Passed} | FAILED: {report.Summary.Failed} | SKIPPED: {report.Summary.Skipped} | DURATION: {report.Summary.DurationMs} ms");
        sb.AppendLine("========================================================================");
        return sb.ToString();
    }
}
