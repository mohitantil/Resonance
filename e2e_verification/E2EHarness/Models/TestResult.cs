using System.Text.Json.Serialization;

namespace E2EHarness.Models;

public enum TestStatus
{
    Pass,
    Fail,
    Skip
}

public enum TestScope
{
    HarnessPure,
    RepoAssertion,
    Hybrid
}

public sealed class HarnessOptions
{
    public string Tier { get; set; } = "All";
    public bool SelfTest { get; set; }
    public string? TargetIp { get; set; }
    public int Port { get; set; } = 7777;
    public string ReportDir { get; set; } = "";
    public string RepoRoot { get; set; } = "";
    public bool GradleOffline { get; set; }
}

public sealed class TestCheckResult
{
    public string Id { get; init; } = "";
    public string Tier { get; init; } = "";
    public string Feature { get; init; } = "";
    public string Name { get; init; } = "";

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TestScope Scope { get; init; } = TestScope.HarnessPure;

    [JsonConverter(typeof(UpperTestStatusConverter))]
    public TestStatus Status { get; init; } = TestStatus.Fail;

    public long DurationMs { get; init; }
    public string Details { get; init; } = "";
    public string? Error { get; init; }
}

public sealed class UpperTestStatusConverter : JsonConverter<TestStatus>
{
    public override TestStatus Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options)
    {
        var value = reader.GetString()?.Trim().ToUpperInvariant();
        return value switch
        {
            "PASS" => TestStatus.Pass,
            "FAIL" => TestStatus.Fail,
            "SKIP" => TestStatus.Skip,
            _ => throw new System.Text.Json.JsonException($"Unknown TestStatus '{value}'")
        };
    }

    public override void Write(System.Text.Json.Utf8JsonWriter writer, TestStatus value, System.Text.Json.JsonSerializerOptions options)
    {
        writer.WriteStringValue(value switch
        {
            TestStatus.Pass => "PASS",
            TestStatus.Fail => "FAIL",
            TestStatus.Skip => "SKIP",
            _ => "FAIL"
        });
    }
}

public sealed class ReportSummary
{
    public int Total { get; init; }
    public int Passed { get; init; }
    public int Failed { get; init; }
    public int Skipped { get; init; }
    public long DurationMs { get; init; }
}

public sealed class E2EReport
{
    public string SchemaVersion { get; init; } = "1.0";
    public string TimestampUtc { get; init; } = "";
    public string Mode { get; init; } = "standard";
    public string RequestedTier { get; init; } = "All";
    public string GitBranch { get; init; } = "";
    public string GitCommit { get; init; } = "";
    public ReportSummary Summary { get; init; } = new();
    public IReadOnlyList<TestCheckResult> Checks { get; init; } = Array.Empty<TestCheckResult>();
}
