using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rowles.LeanCorpus.ReleaseBenchmarks.Protocol;

/// <summary>One (engine version, scenario) cell, executed by one fresh child process.</summary>
public sealed record ReleaseRunRequest(
    int SchemaVersion,
    string Engine,
    string EngineVersion,
    string Scenario,
    string RecordsPath,
    string QueriesPath,
    string WorkDirectory,
    string ArtifactsDirectory,
    bool Smoke);

/// <summary>The terminal result of one cell. Times are nanoseconds per operation.</summary>
public sealed record ReleaseRunResult(
    int SchemaVersion,
    int HarnessVersion,
    string Engine,
    string EngineVersion,
    string EngineInformationalVersion,
    string Scenario,
    string Status,
    string? Failure,
    string Runtime,
    bool ServerGc,
    string? QueriesSha256,
    IReadOnlyList<ReleaseMeasurement> Measurements,
    IReadOnlyDictionary<string, double> Metrics,
    IReadOnlyDictionary<string, ReleaseAnswers> Answers);

public sealed record ReleaseMeasurement(
    string Name,
    int OperationsPerInvoke,
    int Iterations,
    double MeanNanoseconds,
    double MedianNanoseconds,
    double StandardErrorNanoseconds,
    double StandardDeviationNanoseconds,
    double MinNanoseconds,
    double MaxNanoseconds,
    long? AllocatedBytesPerOperation,
    IReadOnlyList<double> IterationNanoseconds);

/// <summary>Result identities proven outside the timed region, so a faster wrong answer is visible.</summary>
public sealed record ReleaseAnswers(string Sha256, int EmptyResults, IReadOnlyList<IReadOnlyList<string>> Results);

public static class ReleaseProtocol
{
    public const int SchemaVersion = 1;

    /// <summary>Changes whenever scenarios, queries or measurement rules change, which starts a new series.</summary>
    public const int HarnessVersion = 1;

    public const string Completed = "completed";
    public const string NotSupported = "not-supported";
    public const string Failed = "failed";

    public static JsonSerializerOptions Json { get; } = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };
}
