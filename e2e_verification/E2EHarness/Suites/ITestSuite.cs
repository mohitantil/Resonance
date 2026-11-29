using System.Diagnostics;
using E2EHarness.Context;
using E2EHarness.Models;

namespace E2EHarness.Suites;

public interface ITestSuite
{
    string TierName { get; }
    int Order { get; }
    Task<IReadOnlyList<TestCheckResult>> RunAsync(
        HarnessOptions options,
        RepoVerificationContext repoContext,
        CancellationToken ct);
}

public sealed class CheckAssertionException : Exception
{
    public CheckAssertionException(string message) : base(message) { }
}

public static class CheckRunner
{
    public static void AssertTrue(bool condition, string message)
    {
        if (!condition)
            throw new CheckAssertionException(message);
    }

    public static void AssertEqual<T>(T expected, T actual, string message)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new CheckAssertionException($"{message} (expected: '{expected}', actual: '{actual}')");
    }

    public static TestCheckResult Run(
        string id,
        string tier,
        string feature,
        string name,
        TestScope scope,
        HarnessOptions options,
        Func<string> check)
    {
        if (options.SelfTest && scope != TestScope.HarnessPure)
        {
            return new TestCheckResult
            {
                Id = id,
                Tier = tier,
                Feature = feature,
                Name = name,
                Scope = scope,
                Status = TestStatus.Skip,
                DurationMs = 0,
                Details = "Skipped in --self-test mode (requires repository/build context)"
            };
        }

        var sw = Stopwatch.StartNew();
        try
        {
            var details = check();
            sw.Stop();
            return new TestCheckResult
            {
                Id = id,
                Tier = tier,
                Feature = feature,
                Name = name,
                Scope = scope,
                Status = TestStatus.Pass,
                DurationMs = sw.ElapsedMilliseconds,
                Details = details
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new TestCheckResult
            {
                Id = id,
                Tier = tier,
                Feature = feature,
                Name = name,
                Scope = scope,
                Status = TestStatus.Fail,
                DurationMs = sw.ElapsedMilliseconds,
                Details = "Assertion failed",
                Error = ex is CheckAssertionException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}"
            };
        }
    }

    public static async Task<TestCheckResult> RunAsync(
        string id,
        string tier,
        string feature,
        string name,
        TestScope scope,
        HarnessOptions options,
        Func<Task<string>> check)
    {
        if (options.SelfTest && scope != TestScope.HarnessPure)
        {
            return new TestCheckResult
            {
                Id = id,
                Tier = tier,
                Feature = feature,
                Name = name,
                Scope = scope,
                Status = TestStatus.Skip,
                DurationMs = 0,
                Details = "Skipped in --self-test mode (requires repository/build context)"
            };
        }

        var sw = Stopwatch.StartNew();
        try
        {
            var details = await check();
            sw.Stop();
            return new TestCheckResult
            {
                Id = id,
                Tier = tier,
                Feature = feature,
                Name = name,
                Scope = scope,
                Status = TestStatus.Pass,
                DurationMs = sw.ElapsedMilliseconds,
                Details = details
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new TestCheckResult
            {
                Id = id,
                Tier = tier,
                Feature = feature,
                Name = name,
                Scope = scope,
                Status = TestStatus.Fail,
                DurationMs = sw.ElapsedMilliseconds,
                Details = "Assertion failed",
                Error = ex is CheckAssertionException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}"
            };
        }
    }
}
