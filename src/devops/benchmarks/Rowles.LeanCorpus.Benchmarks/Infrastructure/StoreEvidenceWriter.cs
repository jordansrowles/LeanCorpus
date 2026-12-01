using System.Text.Json;
using System.Text.Json.Serialization;
using Rowles.LeanCorpus.Diagnostics;

namespace Rowles.LeanCorpus.Benchmarks;

/// <summary>
/// Writes Store evidence records for a managed benchmark run (ADR055): each record pairs a workload
/// cell's commit diagnostics with its filesystem counter deltas, so structural effects such as
/// durability fan-out can be compared across machines alongside the timings. Records go to
/// <c>$LEANCORPUS_ARTIFACT_DIR/store-evidence/&lt;process&gt;.ndjson</c>; outside a managed run nothing
/// is written. Callers append from iteration cleanup, outside the measured region.
/// </summary>
internal static class StoreEvidenceWriter
{
    internal const int SchemaVersion = 1;
    internal const string DirectoryName = "store-evidence";
    private static readonly string? s_directory = ResolveDirectory();
    private static readonly Lock s_lock = new();
    private static readonly JsonSerializerOptions s_options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    internal static string EnvironmentInstanceId { get; } =
        Environment.GetEnvironmentVariable("LEANCORPUS_ENVIRONMENT_INSTANCE_ID") is { Length: > 0 } id ? id : "unknown";

    internal static void Append(StoreEvidenceRecord record)
    {
        if (s_directory is null)
            return;

        string line = JsonSerializer.Serialize(record, s_options) + "\n";
        lock (s_lock)
        {
            Directory.CreateDirectory(s_directory);
            File.AppendAllText(Path.Combine(s_directory, $"{Environment.ProcessId}.ndjson"), line);
        }
    }

    /// <summary>
    /// Derives a benchmark lifecycle label from the facts Core reports, rather than asking Core to
    /// classify commits. A writer that created its index is <c>fresh</c>. On a reopened index, the
    /// durable commit that persisted the reopen baseline is <c>reopened-first</c>, later durable
    /// commits are <c>reopened-steady</c>, and non-durable commits are <c>reopened</c>.
    /// </summary>
    internal static string ClassifyLifecycle(CommitDiagnostics commit)
    {
        var baseline = commit.DurabilityBaseline;
        if (baseline.OpenedGeneration < 0)
            return "fresh";
        if (baseline.ConsumedByOperation)
            return "reopened-first";
        return commit.Durable ? "reopened-steady" : "reopened";
    }

    private static string? ResolveDirectory()
        => Environment.GetEnvironmentVariable("LEANCORPUS_ARTIFACT_DIR") is { Length: > 0 } artifactDirectory
            ? Path.Combine(artifactDirectory, DirectoryName)
            : null;
}

/// <summary>One workload cell's Store evidence: its commits and the filesystem counters it moved.</summary>
internal sealed record StoreEvidenceRecord(
    int SchemaVersion,
    string EnvironmentInstanceId,
    string Benchmark,
    string Scenario,
    int Iteration,
    IReadOnlyDictionary<string, string> Parameters,
    IReadOnlyList<CommitDiagnostics> Commits,
    IReadOnlyList<string> Lifecycles,
    StoreFileSystemDelta FileSystem,
    int PhysicalFiles);

/// <summary>Process-wide filesystem counter deltas over one workload cell.</summary>
internal sealed record StoreFileSystemDelta(
    long FileSyncCount,
    double FileSyncElapsedMilliseconds,
    long DirectorySyncAttempts,
    long DirectorySyncUnsupported,
    long DirectorySyncSkipped,
    double DirectorySyncElapsedMilliseconds,
    long DirtyRegistrations,
    long IndexInputOpens,
    long MemoryMappedFileCreations,
    long Retries,
    long RetryDelayMilliseconds,
    long FilesCreated)
{
    internal static StoreFileSystemDelta Between(FileSystemDiagnosticsSnapshot before, FileSystemDiagnosticsSnapshot after) => new(
        after.FileSyncCount - before.FileSyncCount,
        after.FileSyncElapsedMilliseconds - before.FileSyncElapsedMilliseconds,
        after.DirectorySyncAttemptCount - before.DirectorySyncAttemptCount,
        after.DirectorySyncUnsupportedCount - before.DirectorySyncUnsupportedCount,
        after.DirectorySyncSkippedCount - before.DirectorySyncSkippedCount,
        after.DirectorySyncElapsedMilliseconds - before.DirectorySyncElapsedMilliseconds,
        after.DirtyRegistrations - before.DirtyRegistrations,
        after.IndexInputOpenCount - before.IndexInputOpenCount,
        after.MemoryMappedFileCreationCount - before.MemoryMappedFileCreationCount,
        after.RetryCount - before.RetryCount,
        after.RetryDelayMilliseconds - before.RetryDelayMilliseconds,
        after.FilesCreated - before.FilesCreated);
}
