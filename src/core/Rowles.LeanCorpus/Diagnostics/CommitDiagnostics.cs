namespace Rowles.LeanCorpus.Diagnostics;

/// <summary>
/// A bounded breakdown of the most recent commit-publishing operation of an
/// <see cref="Rowles.LeanCorpus.Index.Indexer.IndexWriter"/>.
/// </summary>
/// <remarks>
/// <para>
/// The breakdown describes the protocol LeanCorpus executed and what the platform reported. A
/// completed durable commit means LeanCorpus's durable commit path finished: data files and the
/// commit marker were flushed and the publication barrier ran. It is not proof that the data
/// survives every physical power loss, which depends on the storage stack.
/// </para>
/// <para>
/// A failed operation keeps the evidence of the phases it completed and names the phase that failed.
/// </para>
/// </remarks>
public sealed record CommitDiagnostics
{
    /// <summary>Gets the operation that published, or attempted to publish, a commit.</summary>
    public required CommitOperation Operation { get; init; }

    /// <summary>Gets the commit generation the operation wrote or attempted to write.</summary>
    public required int Generation { get; init; }

    /// <summary>Gets whether the writer was configured for durable commits.</summary>
    public required bool Durable { get; init; }

    /// <summary>Gets whether new segments are packed into compound files.</summary>
    public required bool CompoundFiles { get; init; }

    /// <summary>Gets when the operation started.</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>Gets the elapsed time of the whole operation.</summary>
    public required TimeSpan Duration { get; init; }

    /// <summary>Gets whether the operation completed.</summary>
    public required bool Succeeded { get; init; }

    /// <summary>Gets the phase that failed, or <see langword="null"/> when the operation succeeded.</summary>
    public CommitPhase? FailedPhase { get; init; }

    /// <summary>Gets the failure's exception type name, or <see langword="null"/> when the operation succeeded.</summary>
    public string? FailureType { get; init; }

    /// <summary>
    /// Gets one entry per <see cref="CommitPhase"/>, in protocol order. Phases the operation does not
    /// perform are <see cref="CommitPhaseStatus.NotApplicable"/> rather than zero.
    /// </summary>
    public required IReadOnlyList<CommitPhaseTiming> Phases { get; init; }

    /// <summary>Gets the data-file durability work of a durable commit.</summary>
    public required CommitDurabilityDiagnostics Durability { get; init; }

    /// <summary>Gets the result of the directory barrier before the commit marker was written.</summary>
    public required DirectoryPersistenceResult PrePublicationDirectoryPersistence { get; init; }

    /// <summary>Gets the result of the directory barrier after the commit marker was published.</summary>
    public required DirectoryPersistenceResult PostPublicationDirectoryPersistence { get; init; }

    /// <summary>Gets the publication strategy. Currently always <c>atomic-move</c>.</summary>
    public string PublicationStrategy { get; init; } = "atomic-move";

    /// <summary>Gets the size of the commit marker in bytes, or zero when no marker was written.</summary>
    public long CommitMarkerBytes { get; init; }

    /// <summary>Gets the compound packing completed while this operation ran, including its own flushes.</summary>
    public required CompoundPackTotals CompoundPackingDuringOperation { get; init; }

    /// <summary>
    /// Gets the compound packing completed by background flushes and merges between the previous
    /// operation and this one. Its cost was paid outside this operation's duration.
    /// </summary>
    public required CompoundPackTotals CompoundPackingBeforeOperation { get; init; }

    /// <summary>Gets the writer's reopen durability baseline and whether this operation consumed it.</summary>
    public required DurabilityBaselineDiagnostics DurabilityBaseline { get; init; }

    /// <summary>
    /// Gets the transient filesystem retries recorded process-wide while the operation ran. Another
    /// index in the same process can contribute, so treat this as an upper bound.
    /// </summary>
    public required long RetryCount { get; init; }

    /// <summary>Gets the retry delay recorded process-wide while the operation ran.</summary>
    public required TimeSpan RetryDelay { get; init; }

    /// <summary>Returns the timing of one phase.</summary>
    public CommitPhaseTiming GetPhase(CommitPhase phase)
    {
        foreach (var timing in Phases)
        {
            if (timing.Phase == phase)
                return timing;
        }

        return new CommitPhaseTiming(phase, CommitPhaseStatus.NotApplicable, TimeSpan.Zero);
    }
}

/// <summary>An operation that publishes a commit generation.</summary>
public enum CommitOperation
{
    /// <summary><c>IndexWriter.Commit()</c> writing and publishing a new generation.</summary>
    Commit,

    /// <summary><c>IndexWriter.PrepareCommit()</c> writing a pending commit marker.</summary>
    PrepareCommit,

    /// <summary><c>IndexWriter.Commit()</c> publishing a previously prepared commit.</summary>
    PublishPreparedCommit,

    /// <summary><c>IndexWriter.Compact()</c> merging every segment and committing the result.</summary>
    Compact,

    /// <summary><c>IndexWriter.ForceMerge(int)</c> merging segments and committing the result.</summary>
    ForceMerge,
}

/// <summary>A phase of a commit-publishing operation, in protocol order.</summary>
public enum CommitPhase
{
    /// <summary>Waiting for and completing pending segment flushes, including any compound packing they perform.</summary>
    Flush,

    /// <summary>Applying queued deletions to committed segments.</summary>
    ApplyDeletes,

    /// <summary>Merging segments, for compaction and forced merges.</summary>
    Merge,

    /// <summary>Writing commit statistics and serialising the commit marker content.</summary>
    MetadataPreparation,

    /// <summary>Selecting the dirty data files the commit must persist.</summary>
    DurabilitySelection,

    /// <summary>Persisting the selected data files.</summary>
    DataFilePersistence,

    /// <summary>Persisting the directory before the commit marker is written.</summary>
    PrePublicationDirectoryPersistence,

    /// <summary>Writing the temporary commit marker.</summary>
    MarkerWrite,

    /// <summary>Flushing the temporary commit marker to storage.</summary>
    MarkerPersistence,

    /// <summary>Publishing the commit marker by atomic rename.</summary>
    Publication,

    /// <summary>Persisting the directory after the commit marker was published.</summary>
    PostPublicationDirectoryPersistence,

    /// <summary>Applying the deletion policy, removing obsolete files and scheduling merges.</summary>
    Cleanup,
}

/// <summary>Whether a commit phase ran.</summary>
public enum CommitPhaseStatus
{
    /// <summary>The operation does not perform this phase in its configuration.</summary>
    NotApplicable,

    /// <summary>The operation would perform this phase but failed before reaching it.</summary>
    NotReached,

    /// <summary>The phase completed.</summary>
    Completed,

    /// <summary>The phase started and failed.</summary>
    Failed,
}

/// <summary>The status and elapsed time of one commit phase.</summary>
/// <param name="Phase">The phase.</param>
/// <param name="Status">Whether the phase ran.</param>
/// <param name="Duration">Elapsed time, summed when the phase ran more than once.</param>
public readonly record struct CommitPhaseTiming(CommitPhase Phase, CommitPhaseStatus Status, TimeSpan Duration);

/// <summary>
/// Durable-commit data-file work. Candidate selection and the persistence requests actually made
/// are reported separately, as are object counts and bytes.
/// </summary>
/// <param name="CandidateFiles">Dirty data files selected for this commit.</param>
/// <param name="CandidateBytes">Bytes in the selected files.</param>
/// <param name="SkippedTemporaryFiles">Selected files skipped because they are temporary.</param>
/// <param name="PersistenceRequests">File persistence requests made.</param>
/// <param name="PersistedFiles">Requests that succeeded.</param>
/// <param name="PersistedBytes">Bytes in the files that were persisted.</param>
/// <param name="MissingFiles">Requests for files that no longer existed and were discarded.</param>
/// <param name="PersistenceElapsed">Elapsed time spent in file persistence requests.</param>
public readonly record struct CommitDurabilityDiagnostics(
    int CandidateFiles,
    long CandidateBytes,
    int SkippedTemporaryFiles,
    int PersistenceRequests,
    int PersistedFiles,
    long PersistedBytes,
    int MissingFiles,
    TimeSpan PersistenceElapsed);

/// <summary>The result of a directory persistence barrier.</summary>
public enum DirectoryPersistenceResult
{
    /// <summary>The operation does not perform this barrier in its configuration.</summary>
    NotApplicable,

    /// <summary>The barrier was not reached because the operation failed first.</summary>
    NotReached,

    /// <summary>The platform persisted the directory.</summary>
    Succeeded,

    /// <summary>The platform reported directory persistence as unsupported for this volume.</summary>
    Unsupported,

    /// <summary>Skipped because the volume was already observed not to support directory persistence.</summary>
    SkippedUnsupported,

    /// <summary>The barrier failed.</summary>
    Failed,
}

/// <summary>Totals for compound packing.</summary>
/// <param name="Packs">Compound containers written.</param>
/// <param name="Members">Loose files packed.</param>
/// <param name="InputBytes">Member bytes read.</param>
/// <param name="OutputBytes">Container bytes written.</param>
/// <param name="Elapsed">Summed pack time. Concurrent packs can make this exceed wall-clock time.</param>
public readonly record struct CompoundPackTotals(int Packs, int Members, long InputBytes, long OutputBytes, TimeSpan Elapsed);

/// <summary>
/// The reopen durability baseline (ADR029). When a writer opens a commit that this process has not
/// yet made durable, its inherited segment files are registered once for persistence by the first
/// durable commit.
/// </summary>
/// <param name="OpenedGeneration">The committed generation the writer opened, or -1 for a new index.</param>
/// <param name="Required">Whether opening required a baseline.</param>
/// <param name="FilesExamined">Inherited segment files examined when the baseline was established.</param>
/// <param name="FilesRegistered">Inherited files newly registered for persistence.</param>
/// <param name="ConsumedByOperation">Whether this operation was the durable commit that persisted the baseline.</param>
public readonly record struct DurabilityBaselineDiagnostics(
    int OpenedGeneration,
    bool Required,
    int FilesExamined,
    int FilesRegistered,
    bool ConsumedByOperation);

internal static class CommitPhaseNames
{
    internal static string Get(CommitPhase phase) => phase switch
    {
        CommitPhase.Flush => "flush",
        CommitPhase.ApplyDeletes => "apply_deletes",
        CommitPhase.Merge => "merge",
        CommitPhase.MetadataPreparation => "metadata_preparation",
        CommitPhase.DurabilitySelection => "durability_selection",
        CommitPhase.DataFilePersistence => "data_file_persistence",
        CommitPhase.PrePublicationDirectoryPersistence => "pre_publication_directory_persistence",
        CommitPhase.MarkerWrite => "marker_write",
        CommitPhase.MarkerPersistence => "marker_persistence",
        CommitPhase.Publication => "publication",
        CommitPhase.PostPublicationDirectoryPersistence => "post_publication_directory_persistence",
        CommitPhase.Cleanup => "cleanup",
        _ => "unknown",
    };

    internal static string Get(CommitOperation operation) => operation switch
    {
        CommitOperation.Commit => "commit",
        CommitOperation.PrepareCommit => "prepare_commit",
        CommitOperation.PublishPreparedCommit => "publish_prepared_commit",
        CommitOperation.Compact => "compact",
        CommitOperation.ForceMerge => "force_merge",
        _ => "unknown",
    };
}
