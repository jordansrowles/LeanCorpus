using System.Diagnostics;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Diagnostics;

/// <summary>
/// Explicit, writer-owned diagnostics for one commit-publishing operation (ADR055).
/// </summary>
/// <remarks>
/// The writer creates one context per operation under its write lock and passes it to the code
/// that does the work, so evidence cannot be lost when work moves between threads. Phases are
/// opened and closed explicitly; a failure closes the open phase as failed and keeps the evidence
/// of every phase that completed. One small allocation per commit is accepted for clarity.
/// </remarks>
internal sealed class CommitDiagnosticsContext : IStoreCheckpointSink, IAtomicWriteObserver
{
    private const int MaxCheckpoints = 32;
    private static readonly int PhaseCount = Enum.GetValues<CommitPhase>().Length;

    private readonly long _startedAt = Stopwatch.GetTimestamp();
    private readonly DateTimeOffset _startedAtUtc = DateTimeOffset.UtcNow;
    private readonly long[] _phaseTicks = new long[PhaseCount];
    private readonly bool[] _phaseRan = new bool[PhaseCount];
    private readonly StoreCheckpointRecord[] _checkpoints = new StoreCheckpointRecord[MaxCheckpoints];
    private readonly CompoundPackAccumulator? _packs;
    private readonly CompoundPackTotals _packsAtStart;
    private readonly CompoundPackTotals _packsBefore;
    private readonly long _retryCountAtStart;
    private readonly long _retryDelayAtStart;
    private CommitPhase? _openPhase;
    private long _openPhaseStartedAt;
    private int _checkpointCount;
    private int _droppedCheckpoints;
    private int _candidateFiles;
    private long _candidateBytes;
    private int _skippedTemporaryFiles;
    private int _persistenceRequests;
    private int _persistedFiles;
    private long _persistedBytes;
    private int _missingFiles;
    private DirectorySyncResult? _preDirectory;
    private DirectorySyncResult? _postDirectory;
    private long _markerBytes;
    private bool _consumedBaseline;
    private CommitPhase? _failedPhase;

    internal CommitDiagnosticsContext(
        CommitOperation operation,
        int generation,
        bool durable,
        bool compoundFiles,
        CompoundPackAccumulator? packs,
        CompoundPackTotals packsAtPreviousOperation)
    {
        Operation = operation;
        Generation = generation;
        Durable = durable;
        CompoundFiles = compoundFiles;
        _packs = packs;
        _packsAtStart = packs?.Snapshot() ?? default;
        _packsBefore = CompoundPackAccumulator.Subtract(_packsAtStart, packsAtPreviousOperation);
        var retries = FileSystemDiagnostics.GetRetrySnapshot();
        _retryCountAtStart = retries.Count;
        _retryDelayAtStart = retries.DelayMilliseconds;
    }

    internal CommitOperation Operation { get; }

    internal int Generation { get; set; }

    internal bool Durable { get; }

    internal bool CompoundFiles { get; }

    /// <summary>Gets or sets whether the operation reached writing a commit marker.</summary>
    internal bool WroteCommitMarker { get; set; }

    /// <summary>Gets the writer's pack totals when the operation finished, for the next operation.</summary>
    internal CompoundPackTotals PacksAtEnd { get; private set; }

    internal void BeginPhase(CommitPhase phase)
    {
        CloseOpenPhase();
        _openPhase = phase;
        _openPhaseStartedAt = Stopwatch.GetTimestamp();
    }

    internal void EndPhase(CommitPhase phase)
    {
        if (_openPhase == phase)
            CloseOpenPhase();
    }

    internal Action<int>? OnPublished { get; set; }
    internal Action<StoreCheckpoint>? TestObserver { get; set; }

    public void Reach(StoreCheckpoint checkpoint)
    {
        if (checkpoint == StoreCheckpoint.AfterCommitPublication)
            OnPublished?.Invoke(Generation);
        TestObserver?.Invoke(checkpoint);
        if (_checkpointCount < MaxCheckpoints)
            _checkpoints[_checkpointCount++] = new StoreCheckpointRecord(checkpoint, Stopwatch.GetTimestamp() - _startedAt);
        else
            _droppedCheckpoints++;
    }

    internal void RecordCandidates(int candidateFiles, long candidateBytes, int skippedTemporaryFiles)
    {
        _candidateFiles = candidateFiles;
        _candidateBytes = candidateBytes;
        _skippedTemporaryFiles = skippedTemporaryFiles;
        StoreTelemetry.RecordDurabilityCandidates(candidateFiles, candidateBytes);
    }

    internal void RecordPersisted(long bytes)
    {
        _persistenceRequests++;
        _persistedFiles++;
        _persistedBytes += bytes;
    }

    internal void RecordMissing(bool requested)
    {
        if (requested)
            _persistenceRequests++;
        _missingFiles++;
    }

    internal void RecordPrePublicationDirectory(DirectorySyncResult result) => _preDirectory = result;

    internal void RecordPostPublicationDirectory(DirectorySyncResult result) => _postDirectory = result;

    internal void MarkBaselineConsumed() => _consumedBaseline = true;

    public void OnStageStarted(AtomicWriteStage stage)
    {
        if (stage == AtomicWriteStage.Publication && PublishesCommit)
            Reach(StoreCheckpoint.BeforeCommitPublication);
        BeginPhase(ToPhase(stage));
    }

    public void OnStageCompleted(AtomicWriteStage stage)
    {
        EndPhase(ToPhase(stage));
        switch (stage)
        {
            case AtomicWriteStage.TemporaryWrite:
                Reach(StoreCheckpoint.CommitMarkerTemporaryWritten);
                break;
            case AtomicWriteStage.TemporaryPersist:
                Reach(StoreCheckpoint.CommitMarkerTemporaryPersisted);
                break;
            case AtomicWriteStage.Publication when PublishesCommit:
                Reach(StoreCheckpoint.AfterCommitPublication);
                break;
            case AtomicWriteStage.DirectoryPersist when PublishesCommit:
                Reach(StoreCheckpoint.AfterPublicationDirectoryPersist);
                break;
        }
    }

    public void OnTemporaryWritten(long bytes) => _markerBytes = bytes;

    /// <summary>
    /// A prepared commit renames its marker to <c>.pending</c>; readers cannot observe it until
    /// <see cref="CommitOperation.PublishPreparedCommit"/>, so only that rename is a publication boundary.
    /// </summary>
    private bool PublishesCommit => Operation != CommitOperation.PrepareCommit;

    public void OnDirectoryPersisted(DirectorySyncResult result) => _postDirectory = result;

    /// <summary>Closes the operation and builds its diagnostics.</summary>
    internal CommitDiagnostics Complete(DurabilityBaselineDiagnostics baseline, Exception? failure)
    {
        CommitPhase? failedPhase = null;
        if (failure is not null && _openPhase is { } open)
        {
            failedPhase = open;
            _failedPhase = open;
            CloseOpenPhase();
        }
        else
        {
            CloseOpenPhase();
        }

        if (failure is null)
            Reach(StoreCheckpoint.CommitReturned);

        long elapsed = Stopwatch.GetTimestamp() - _startedAt;
        PacksAtEnd = _packs?.Snapshot() ?? default;
        var retries = FileSystemDiagnostics.GetRetrySnapshot();
        var phases = BuildPhases(failure is not null, failedPhase);

        foreach (var timing in phases)
        {
            if (timing.Status is CommitPhaseStatus.Completed or CommitPhaseStatus.Failed)
                StoreTelemetry.RecordCommitPhase(timing.Phase, Durable, timing.Duration);
        }
        StoreTelemetry.RecordCommitOperation(Operation, failure is null);

        return new CommitDiagnostics
        {
            Operation = Operation,
            Generation = Generation,
            Durable = Durable,
            CompoundFiles = CompoundFiles,
            StartedAt = _startedAtUtc,
            Duration = ToTimeSpan(elapsed),
            Succeeded = failure is null,
            FailedPhase = failure is null ? null : failedPhase,
            FailureType = failure?.GetType().Name,
            Phases = phases,
            Durability = new CommitDurabilityDiagnostics(
                _candidateFiles,
                _candidateBytes,
                _skippedTemporaryFiles,
                _persistenceRequests,
                _persistedFiles,
                _persistedBytes,
                _missingFiles,
                ToTimeSpan(_phaseTicks[(int)CommitPhase.DataFilePersistence])),
            PrePublicationDirectoryPersistence = ToDirectoryResult(_preDirectory, CommitPhase.PrePublicationDirectoryPersistence, failure is not null),
            PostPublicationDirectoryPersistence = ToDirectoryResult(_postDirectory, CommitPhase.PostPublicationDirectoryPersistence, failure is not null),
            CommitMarkerBytes = _markerBytes,
            CompoundPackingDuringOperation = CompoundPackAccumulator.Subtract(PacksAtEnd, _packsAtStart),
            CompoundPackingBeforeOperation = _packsBefore,
            DurabilityBaseline = baseline with { ConsumedByOperation = _consumedBaseline },
            RetryCount = retries.Count - _retryCountAtStart,
            RetryDelay = TimeSpan.FromMilliseconds(retries.DelayMilliseconds - _retryDelayAtStart),
        };
    }

    /// <summary>Gets the checkpoints reached, in order, with their offsets from the operation start.</summary>
    internal IReadOnlyList<StoreCheckpointRecord> Checkpoints => new ArraySegment<StoreCheckpointRecord>(_checkpoints, 0, _checkpointCount);

    /// <summary>Gets the number of checkpoints not retained because the bounded buffer was full.</summary>
    internal int DroppedCheckpoints => _droppedCheckpoints;

    private CommitPhaseTiming[] BuildPhases(bool failed, CommitPhase? failedPhase)
    {
        var phases = new CommitPhaseTiming[PhaseCount];
        bool afterFailure = false;
        for (int i = 0; i < PhaseCount; i++)
        {
            var phase = (CommitPhase)i;
            CommitPhaseStatus status;
            if (failed && failedPhase == phase)
            {
                status = CommitPhaseStatus.Failed;
                afterFailure = true;
            }
            else if (_phaseRan[i])
            {
                status = CommitPhaseStatus.Completed;
            }
            else if (failed && (afterFailure || failedPhase is null) && IsExpected(phase))
            {
                status = CommitPhaseStatus.NotReached;
            }
            else
            {
                status = CommitPhaseStatus.NotApplicable;
            }

            phases[i] = new CommitPhaseTiming(phase, status, ToTimeSpan(_phaseTicks[i]));
        }

        return phases;
    }

    /// <summary>Whether the operation always performs a phase in its configuration.</summary>
    private bool IsExpected(CommitPhase phase) => phase switch
    {
        CommitPhase.Flush => Operation != CommitOperation.PublishPreparedCommit,
        CommitPhase.Merge => Operation is CommitOperation.Compact or CommitOperation.ForceMerge,
        CommitPhase.MetadataPreparation or CommitPhase.MarkerWrite =>
            Operation != CommitOperation.PublishPreparedCommit,
        CommitPhase.DurabilitySelection or CommitPhase.DataFilePersistence or
            CommitPhase.PrePublicationDirectoryPersistence or CommitPhase.MarkerPersistence =>
            Durable && Operation != CommitOperation.PublishPreparedCommit,
        CommitPhase.Publication => true,
        CommitPhase.PostPublicationDirectoryPersistence => Durable,
        CommitPhase.Cleanup => Operation != CommitOperation.PrepareCommit,
        _ => false,
    };

    private DirectoryPersistenceResult ToDirectoryResult(DirectorySyncResult? result, CommitPhase phase, bool failed)
    {
        if (result is { } observed)
        {
            return observed switch
            {
                DirectorySyncResult.Succeeded => DirectoryPersistenceResult.Succeeded,
                DirectorySyncResult.Unsupported => DirectoryPersistenceResult.Unsupported,
                DirectorySyncResult.SkippedUnsupported => DirectoryPersistenceResult.SkippedUnsupported,
                DirectorySyncResult.NotAttempted => DirectoryPersistenceResult.NotApplicable,
                _ => DirectoryPersistenceResult.Failed,
            };
        }

        if (failed && _failedPhase == phase)
            return DirectoryPersistenceResult.Failed;
        return failed && IsExpected(phase) ? DirectoryPersistenceResult.NotReached : DirectoryPersistenceResult.NotApplicable;
    }

    private void CloseOpenPhase()
    {
        if (_openPhase is not { } phase)
            return;

        _phaseTicks[(int)phase] += Stopwatch.GetTimestamp() - _openPhaseStartedAt;
        _phaseRan[(int)phase] = true;
        _openPhase = null;
    }

    private static CommitPhase ToPhase(AtomicWriteStage stage) => stage switch
    {
        AtomicWriteStage.TemporaryWrite => CommitPhase.MarkerWrite,
        AtomicWriteStage.TemporaryPersist => CommitPhase.MarkerPersistence,
        AtomicWriteStage.Publication => CommitPhase.Publication,
        _ => CommitPhase.PostPublicationDirectoryPersistence,
    };

    private static TimeSpan ToTimeSpan(long stopwatchTicks) => TimeSpan.FromSeconds(stopwatchTicks / (double)Stopwatch.Frequency);
}

/// <summary>A checkpoint reached during an operation and its offset from the operation start.</summary>
internal readonly record struct StoreCheckpointRecord(StoreCheckpoint Checkpoint, long OffsetStopwatchTicks)
{
    internal TimeSpan Offset => TimeSpan.FromSeconds(OffsetStopwatchTicks / (double)Stopwatch.Frequency);
}
