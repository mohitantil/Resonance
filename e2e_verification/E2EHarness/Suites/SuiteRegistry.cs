using System.Diagnostics;
using System.Reflection;
using E2EHarness.Context;
using E2EHarness.Models;

namespace E2EHarness.Suites;

public static class SuiteRegistry
{
    public static IReadOnlyList<ITestSuite> DiscoverSuites(Assembly? assembly = null)
    {
        var targetAssembly = assembly ?? typeof(SuiteRegistry).Assembly;
        return targetAssembly
            .GetTypes()
            .Where(t => !t.IsAbstract && !t.IsInterface && typeof(ITestSuite).IsAssignableFrom(t))
            .Select(t => (ITestSuite)Activator.CreateInstance(t)!)
            .OrderBy(s => s.Order)
            .ThenBy(s => s.TierName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static IReadOnlyList<ITestSuite> SelectSuites(IReadOnlyList<ITestSuite> allSuites, HarnessOptions options)
    {
        var requested = (options.Tier ?? "All").Trim();

        if (options.SelfTest)
        {
            if (string.Equals(requested, "All", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(requested, "SelfTest", StringComparison.OrdinalIgnoreCase))
            {
                return allSuites.ToList();
            }

            return allSuites
                .Where(s => string.Equals(s.TierName, "SelfTest", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(s.TierName, requested, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        if (string.Equals(requested, "All", StringComparison.OrdinalIgnoreCase))
        {
            return allSuites
                .Where(s => !string.Equals(s.TierName, "SelfTest", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        return allSuites
            .Where(s => string.Equals(s.TierName, requested, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public static async Task<(IReadOnlyList<TestCheckResult> Results, long TotalDurationMs)> ExecuteAsync(
        HarnessOptions options,
        RepoVerificationContext repoContext,
        CancellationToken ct)
    {
        var allSuites = DiscoverSuites();
        var selected = SelectSuites(allSuites, options);
        var results = new List<TestCheckResult>();
        var totalSw = Stopwatch.StartNew();

        foreach (var suite in selected)
        {
            ct.ThrowIfCancellationRequested();
            var suiteResults = await suite.RunAsync(options, repoContext, ct);
            results.AddRange(suiteResults);
        }

        totalSw.Stop();
        return (results, totalSw.ElapsedMilliseconds);
    }
}
