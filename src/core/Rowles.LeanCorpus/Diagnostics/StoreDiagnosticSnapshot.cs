using System.Globalization;
using System.Text;

namespace Rowles.LeanCorpus.Diagnostics;

/// <summary>
/// A point-in-time view of one index directory's Store state: open inputs, physical mappings, shared
/// compound slices, leases, pending deletes and, when captured through a writer, the last commit and
/// the bounded Store trace (ADR055).
/// </summary>
/// <remarks>
/// A snapshot is observational, not transactional. Each part is copied quickly under its own lock with
/// no filesystem work, while other threads keep opening and closing inputs, so counts taken from
/// different parts can disagree slightly. File names appear only when
/// <see cref="StoreSnapshotOptions.IncludeFiles"/> is set and full paths only when
/// <see cref="StoreSnapshotOptions.IncludePaths"/> is set.
/// </remarks>
public sealed record StoreDiagnosticSnapshot
{
    /// <summary>Gets when the snapshot was captured.</summary>
    public required DateTimeOffset CapturedAt { get; init; }

    /// <summary>Gets the directory implementation, for example <c>MMapDirectory</c>.</summary>
    public required string DirectoryImplementation { get; init; }

    /// <summary>Gets the directory path, or <see langword="null"/> unless paths were requested.</summary>
    public string? DirectoryPath { get; init; }

    /// <summary>Gets the inputs opened through the directory and not yet released.</summary>
    public required int OpenInputs { get; init; }

    /// <summary>Gets the physical mappings those inputs own.</summary>
    public required int ActiveMappings { get; init; }

    /// <summary>Gets the bytes covered by those mappings' views.</summary>
    public required long MappedBytes { get; init; }

    /// <summary>Gets the shared slices currently open over those mappings, such as compound members.</summary>
    public required int SharedSlices { get; init; }

    /// <summary>Gets the operations and slice leases currently active on those inputs.</summary>
    public required int ActiveOperationLeases { get; init; }

    /// <summary>Gets the file lifetime leases held in this directory by every reader and snapshot.</summary>
    public required int FileLeases { get; init; }

    /// <summary>Gets the files whose deletion waits for their last lease.</summary>
    public required int PendingDeletes { get; init; }

    /// <summary>Gets the files the lifetime registry tracks for this directory.</summary>
    public required int TrackedFiles { get; init; }

    /// <summary>Gets finaliser-driven deferred deletions not yet completed.</summary>
    public required int PendingFinaliserCallbacks { get; init; }

    /// <summary>Gets what this process has observed about persisting this directory.</summary>
    public required DirectoryPersistenceCapability DirectoryPersistence { get; init; }

    /// <summary>Gets the transient filesystem retries recorded by this process so far.</summary>
    public required long ProcessRetryCount { get; init; }

    /// <summary>Gets the total retry delay recorded by this process so far.</summary>
    public required TimeSpan ProcessRetryDelay { get; init; }

    /// <summary>
    /// Gets one entry per physical file with leases, mappings or a pending delete, when
    /// <see cref="StoreSnapshotOptions.IncludeFiles"/> was set; otherwise empty. Shared slices are
    /// grouped under the physical file, normally a compound <c>.cfs</c>, whose mapping they share.
    /// </summary>
    public IReadOnlyList<StoreFileDiagnostics> Files { get; init; } = [];

    /// <summary>Gets the writer's last commit diagnostics, when captured through a writer.</summary>
    public CommitDiagnostics? LastCommit { get; init; }

    /// <summary>Gets the writer's reopen durability baseline, when captured through a writer.</summary>
    public DurabilityBaselineDiagnostics? DurabilityBaseline { get; init; }

    /// <summary>
    /// Gets the writer's bounded Store trace, oldest first, when captured through a writer whose
    /// <c>StoreTraceLevel</c> records one; otherwise empty.
    /// </summary>
    public IReadOnlyList<StoreTraceEvent> Trace { get; init; } = [];

    /// <summary>Gets the number of trace events discarded because the bounded trace was full.</summary>
    public long DroppedTraceEvents { get; init; }

    /// <summary>Formats the snapshot as plain text for logs and support requests.</summary>
    public string Format()
    {
        var text = new StringBuilder();
        var culture = CultureInfo.InvariantCulture;
        text.Append(culture, $"Directory: {DirectoryImplementation}");
        if (DirectoryPath is not null)
            text.Append(culture, $" ({DirectoryPath})");
        text.AppendLine();
        text.AppendLine(culture, $"Captured: {CapturedAt:O}");
        text.AppendLine(culture, $"Open inputs: {OpenInputs}");
        text.AppendLine(culture, $"Active mappings: {ActiveMappings} ({MappedBytes} bytes)");
        text.AppendLine(culture, $"Shared slices: {SharedSlices}");
        text.AppendLine(culture, $"Active operation leases: {ActiveOperationLeases}");
        text.AppendLine(culture, $"File leases: {FileLeases}");
        text.AppendLine(culture, $"Pending deletes: {PendingDeletes}");
        text.AppendLine(culture, $"Directory persistence: {DirectoryPersistence}");
        text.AppendLine(culture, $"Process retries: {ProcessRetryCount} ({ProcessRetryDelay.TotalMilliseconds:F0} ms)");

        if (DurabilityBaseline is { } baseline)
        {
            text.AppendLine("Reopen durability baseline:");
            text.AppendLine(culture, $"  required: {baseline.Required}");
            text.AppendLine(culture, $"  generation: {baseline.OpenedGeneration}");
            text.AppendLine(culture, $"  inherited files registered: {baseline.FilesRegistered}");
        }

        if (LastCommit is { } commit)
        {
            text.AppendLine("Last commit:");
            text.AppendLine(culture, $"  operation: {commit.Operation}, generation {commit.Generation}, durable: {commit.Durable}");
            text.AppendLine(culture, $"  result: {(commit.Succeeded ? "succeeded" : $"failed in {commit.FailedPhase?.ToString() ?? "no phase"} ({commit.FailureType})")}");
            text.AppendLine(culture, $"  duration: {commit.Duration.TotalMilliseconds:F1} ms");
            foreach (var phase in commit.Phases)
            {
                if (phase.Status != CommitPhaseStatus.NotApplicable)
                    text.AppendLine(culture, $"    {phase.Phase}: {phase.Status} {phase.Duration.TotalMilliseconds:F2} ms");
            }

            var packs = commit.CompoundPackingDuringOperation;
            text.AppendLine(culture, $"  compound: {packs.Packs} packs, {packs.Members} members, {packs.InputBytes} in, {packs.OutputBytes} out, {packs.Elapsed.TotalMilliseconds:F1} ms");
            var durability = commit.Durability;
            text.AppendLine(culture, $"  durability: {durability.CandidateFiles} candidate files ({durability.CandidateBytes} bytes), {durability.PersistenceRequests} requests in {durability.PersistenceElapsed.TotalMilliseconds:F1} ms");
            text.AppendLine(culture, $"  directory persistence: {commit.PrePublicationDirectoryPersistence} before, {commit.PostPublicationDirectoryPersistence} after publication");
            text.AppendLine(culture, $"  retries: {commit.RetryCount} ({commit.RetryDelay.TotalMilliseconds:F0} ms)");
        }

        if (Files.Count > 0)
        {
            text.AppendLine("Files:");
            foreach (var file in Files)
            {
                text.AppendLine(culture,
                    $"  {file.FileName}: mappings {file.MappingOwners}, shared slices {file.SharedSlices}, leases {file.Leases}, operations {file.ActiveOperationLeases}{(file.DeletePending ? ", delete pending" : string.Empty)}");
            }
        }

        if (Trace.Count > 0)
        {
            text.AppendLine(culture, $"Trace ({Trace.Count} events, {DroppedTraceEvents} dropped):");
            foreach (var entry in Trace)
                text.AppendLine(culture, $"  {entry.Timestamp:O} {entry.Describe()}");
        }

        return text.ToString();
    }
}

/// <summary>What to include in a <see cref="StoreDiagnosticSnapshot"/>.</summary>
public sealed record StoreSnapshotOptions
{
    /// <summary>Gets the default options: aggregate counts only, no file names or paths.</summary>
    public static StoreSnapshotOptions Default { get; } = new();

    /// <summary>Gets whether to list each physical file with its leases, mappings and slices.</summary>
    public bool IncludeFiles { get; init; }

    /// <summary>Gets whether to include the directory's full path.</summary>
    public bool IncludePaths { get; init; }
}

/// <summary>One physical file's lifetime and mapping state in a Store snapshot.</summary>
/// <param name="FileName">The file name within the index directory.</param>
/// <param name="IsCompound">Whether the file is a compound container.</param>
/// <param name="Leases">File lifetime leases held by readers and snapshots.</param>
/// <param name="DeletePending">Whether deletion waits for the last lease.</param>
/// <param name="MappingOwners">Inputs opened through the directory that map this file.</param>
/// <param name="SharedSlices">Shared slices open over those mappings, such as compound members.</param>
/// <param name="ActiveOperationLeases">Operations and slice leases active on those inputs.</param>
/// <param name="MappedBytes">Bytes covered by those mappings.</param>
public sealed record StoreFileDiagnostics(
    string FileName,
    bool IsCompound,
    int Leases,
    bool DeletePending,
    int MappingOwners,
    int SharedSlices,
    int ActiveOperationLeases,
    long MappedBytes);

/// <summary>What a process has observed about persisting a directory.</summary>
public enum DirectoryPersistenceCapability
{
    /// <summary>No directory barrier has run on this directory in this process.</summary>
    Unknown,

    /// <summary>The platform persisted the directory.</summary>
    Supported,

    /// <summary>The platform reported directory persistence as unsupported for the volume.</summary>
    Unsupported,
}

/// <summary>How much Store evidence an <see cref="Rowles.LeanCorpus.Index.Indexer.IndexWriter"/> retains.</summary>
public enum StoreTraceLevel
{
    /// <summary>Only the last commit's diagnostics. No trace is kept. The default.</summary>
    Summary,

    /// <summary>A bounded trace of the checkpoints reached by commits, flushes, packs and merges.</summary>
    Checkpoints,

    /// <summary>The checkpoint trace plus one event per data file a durable commit persists, with its name, size and time.</summary>
    Verbose,
}

/// <summary>One entry in the bounded Store trace.</summary>
/// <param name="Timestamp">When the event happened.</param>
/// <param name="Operation">The commit-publishing operation, or <see langword="null"/> for flush, pack and merge checkpoints.</param>
/// <param name="Generation">The commit generation, or -1 outside a commit.</param>
/// <param name="Checkpoint">The checkpoint reached, or <see langword="null"/> for a file event.</param>
/// <param name="FileName">The file persisted, for <see cref="StoreTraceLevel.Verbose"/> file events.</param>
/// <param name="Bytes">The file's size, for file events.</param>
/// <param name="Duration">The persistence time, for file events.</param>
public readonly record struct StoreTraceEvent(
    DateTimeOffset Timestamp,
    CommitOperation? Operation,
    int Generation,
    StoreCheckpoint? Checkpoint,
    string? FileName,
    long Bytes,
    TimeSpan Duration)
{
    internal string Describe() => Checkpoint is { } checkpoint
        ? string.Create(CultureInfo.InvariantCulture, $"{checkpoint}{(Operation is { } operation ? $" ({operation} {Generation})" : string.Empty)}")
        : string.Create(CultureInfo.InvariantCulture, $"persisted {FileName} ({Bytes} bytes, {Duration.TotalMilliseconds:F2} ms)");
}
