using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Rowles.LeanCorpus.Diagnostics;

/// <summary>
/// Continuous, low-cardinality Store and commit instruments on the shared <c>Rowles.LeanCorpus</c>
/// meter (ADR055). Every tag value comes from a bounded vocabulary defined here; paths, file names,
/// segment IDs, generations and exception messages never become tags.
/// </summary>
/// <remarks>
/// Instruments do no work without an enabled listener. Recording points sit at coarse boundaries
/// (one commit phase, one physical sync, one compound pack), never on primitive reads or writes.
/// The instrument inventory is documented in <c>docs/content/observability/</c>.
/// </remarks>
internal static class StoreTelemetry
{
    private static Meter Meter => LeanCorpusMaintenanceMetrics.Meter;

    private static readonly Histogram<double> CommitPhaseDuration = Meter.CreateHistogram<double>(
        "leancorpus.index.commit.phase.duration",
        unit: "ms",
        description: "Elapsed time of each commit phase, by bounded phase name.");

    private static readonly Counter<long> CommitOperations = Meter.CreateCounter<long>(
        "leancorpus.index.commit.operations",
        unit: "{operation}",
        description: "Commit-publishing operations, by operation kind and result.");

    private static readonly Counter<long> DurabilityCandidateFiles = Meter.CreateCounter<long>(
        "leancorpus.store.durability.candidate_files",
        unit: "{file}",
        description: "Dirty data files selected for persistence by durable commits.");

    private static readonly Counter<long> DurabilityCandidateBytes = Meter.CreateCounter<long>(
        "leancorpus.store.durability.candidate_bytes",
        unit: "By",
        description: "Bytes in the dirty data files selected for persistence by durable commits.");

    private static readonly Counter<long> PersistenceRequests = Meter.CreateCounter<long>(
        "leancorpus.store.persistence.requests",
        unit: "{request}",
        description: "Physical file and directory persistence requests, by target and result.");

    private static readonly Histogram<double> PersistenceDuration = Meter.CreateHistogram<double>(
        "leancorpus.store.persistence.duration",
        unit: "ms",
        description: "Elapsed time of each physical file or directory persistence request.");

    private static readonly Counter<long> DurabilityBaselines = Meter.CreateCounter<long>(
        "leancorpus.store.durability.baselines",
        unit: "{baseline}",
        description: "Reopen durability baselines established for inherited segment files.");

    private static readonly Counter<long> DurabilityBaselineFiles = Meter.CreateCounter<long>(
        "leancorpus.store.durability.baseline_files",
        unit: "{file}",
        description: "Inherited segment files registered for persistence by reopen durability baselines.");

    private static readonly Counter<long> CompoundPacks = Meter.CreateCounter<long>(
        "leancorpus.store.compound.packs",
        unit: "{pack}",
        description: "Compound containers written, by origin.");

    private static readonly Counter<long> CompoundMembers = Meter.CreateCounter<long>(
        "leancorpus.store.compound.members",
        unit: "{file}",
        description: "Loose codec files packed into compound containers, by origin.");

    private static readonly Counter<long> CompoundInputBytes = Meter.CreateCounter<long>(
        "leancorpus.store.compound.input_bytes",
        unit: "By",
        description: "Member bytes read while packing compound containers, by origin.");

    private static readonly Counter<long> CompoundOutputBytes = Meter.CreateCounter<long>(
        "leancorpus.store.compound.output_bytes",
        unit: "By",
        description: "Container bytes written while packing compound containers, by origin.");

    private static readonly Histogram<double> CompoundPackDuration = Meter.CreateHistogram<double>(
        "leancorpus.store.compound.pack.duration",
        unit: "ms",
        description: "Elapsed time of each compound pack, from first member read to loose-member deletion.");

    private static readonly Counter<long> InputsOpened = Meter.CreateCounter<long>(
        "leancorpus.store.inputs.opened",
        unit: "{input}",
        description: "Logical index inputs opened, by kind: mapped (owns a mapping) or shared_slice (a view over another input's mapping).");

    private static readonly UpDownCounter<long> InputsActive = Meter.CreateUpDownCounter<long>(
        "leancorpus.store.inputs.active",
        unit: "{input}",
        description: "Logical index inputs open and not yet released, by kind. Counts from when the listener started.");

    private static readonly Counter<long> MappingsCreated = Meter.CreateCounter<long>(
        "leancorpus.store.mappings.created",
        unit: "{mapping}",
        description: "Physical memory mappings created. Each mapping owns exactly one view.");

    private static readonly UpDownCounter<long> MappingsActive = Meter.CreateUpDownCounter<long>(
        "leancorpus.store.mappings.active",
        unit: "{mapping}",
        description: "Physical memory mappings not yet released. Counts from when the listener started.");

    private static readonly UpDownCounter<long> MappedBytesActive = Meter.CreateUpDownCounter<long>(
        "leancorpus.store.mapped_bytes.active",
        unit: "By",
        description: "Bytes covered by physical mapping views not yet released. Counts from when the listener started.");

    private static readonly Histogram<double> MappingDuration = Meter.CreateHistogram<double>(
        "leancorpus.store.mapping.duration",
        unit: "ms",
        description: "Elapsed time to create one physical mapping and its view.");

    private static readonly Counter<long> DrainWaits = Meter.CreateCounter<long>(
        "leancorpus.store.drain.waits",
        unit: "{wait}",
        description: "Disposals that waited for active operations on a mapped input, directory or reader to drain.");

    private static readonly Histogram<double> DrainWaitDuration = Meter.CreateHistogram<double>(
        "leancorpus.store.drain.wait.duration",
        unit: "ms",
        description: "Elapsed time a disposal waited for active operations to drain.");

    private static readonly Counter<long> FileLeasesAcquired = Meter.CreateCounter<long>(
        "leancorpus.store.file_leases.acquired",
        unit: "{lease}",
        description: "File lifetime leases acquired by mapped inputs and searcher snapshots.");

    private static readonly Counter<long> RegistryLockContentions = Meter.CreateCounter<long>(
        "leancorpus.store.lifetime_registry.lock.contentions",
        unit: "{acquisition}",
        description: "File lifetime registry lock acquisitions that had to wait for another holder.");

    private static readonly Histogram<double> RegistryLockWaitDuration = Meter.CreateHistogram<double>(
        "leancorpus.store.lifetime_registry.lock.wait.duration",
        unit: "ms",
        description: "Elapsed wait for a contended file lifetime registry lock.");

    private static readonly Histogram<double> RegistryLockHoldDuration = Meter.CreateHistogram<double>(
        "leancorpus.store.lifetime_registry.lock.hold.duration",
        unit: "ms",
        description: "Elapsed hold of the file lifetime registry lock. Recorded only during detailed measurement.");

    private static readonly Counter<long> Deletes = Meter.CreateCounter<long>(
        "leancorpus.store.deletes",
        unit: "{file}",
        description: "Physical file deletions, by result: deleted, missing or failure.");

    private static readonly Histogram<double> DeleteDuration = Meter.CreateHistogram<double>(
        "leancorpus.store.delete.duration",
        unit: "ms",
        description: "Elapsed time of each physical file deletion, including transient retries.");

    private static readonly Counter<long> DeletesDeferred = Meter.CreateCounter<long>(
        "leancorpus.store.deletes.deferred",
        unit: "{file}",
        description: "File deletions deferred because a mapped input or snapshot still leased the file.");

    private static readonly Counter<long> Retries = Meter.CreateCounter<long>(
        "leancorpus.store.retries",
        unit: "{retry}",
        description: "Filesystem operations retried after a classified transient failure, by operation.");

    private static readonly Counter<long> RetryDelay = Meter.CreateCounter<long>(
        "leancorpus.store.retry.delay",
        unit: "ms",
        description: "Delay requested before retrying a transient filesystem failure, by operation.");

    private static readonly Counter<long> OutputsOpened = Meter.CreateCounter<long>(
        "leancorpus.store.outputs.opened",
        unit: "{output}",
        description: "Buffered index outputs opened.");

    private static readonly UpDownCounter<long> OutputsActive = Meter.CreateUpDownCounter<long>(
        "leancorpus.store.outputs.active",
        unit: "{output}",
        description: "Buffered index outputs open and not yet closed. Counts from when the listener started.");

    private static readonly Counter<long> OutputBytes = Meter.CreateCounter<long>(
        "leancorpus.store.output.bytes",
        unit: "By",
        description: "Bytes written by closed buffered index outputs.");

    private static readonly Counter<long> OutputBufferFlushes = Meter.CreateCounter<long>(
        "leancorpus.store.output.buffer_flushes",
        unit: "{flush}",
        description: "Write-buffer flushes to the operating system by closed buffered index outputs.");

    private static readonly Histogram<double> OutputBufferFlushDuration = Meter.CreateHistogram<double>(
        "leancorpus.store.output.buffer_flush.duration",
        unit: "ms",
        description: "Total time one buffered index output spent flushing its write buffer, recorded on close.");

    private static readonly Counter<long> OutputPreallocatedBytes = Meter.CreateCounter<long>(
        "leancorpus.store.output.preallocated_bytes",
        unit: "By",
        description: "Bytes reserved in advance by buffered index outputs that requested preallocation.");

    private static readonly Counter<long> OutputPreallocatedWrittenBytes = Meter.CreateCounter<long>(
        "leancorpus.store.output.preallocated_written_bytes",
        unit: "By",
        description: "Bytes actually written by buffered index outputs that requested preallocation.");

    private static readonly TagList MappedInputTags = new() { { "kind", "mapped" } };
    private static readonly TagList SharedSliceTags = new() { { "kind", "shared_slice" } };

    internal static void RecordInputOpened(bool sharedSlice)
    {
        var tags = sharedSlice ? SharedSliceTags : MappedInputTags;
        InputsOpened.Add(1, tags);
        InputsActive.Add(1, tags);
    }

    internal static void RecordInputReleased(bool sharedSlice)
        => InputsActive.Add(-1, sharedSlice ? SharedSliceTags : MappedInputTags);

    internal static void RecordMappingCreated(long viewBytes, long startedAt)
    {
        MappingsCreated.Add(1);
        MappingsActive.Add(1);
        MappedBytesActive.Add(viewBytes);
        if (MappingDuration.Enabled)
            MappingDuration.Record(ToMilliseconds(Stopwatch.GetTimestamp() - startedAt));
    }

    internal static void RecordMappingReleased(long viewBytes)
    {
        MappingsActive.Add(-1);
        MappedBytesActive.Add(-viewBytes);
    }

    internal static void RecordDrainWait(long startedAt)
    {
        DrainWaits.Add(1);
        if (DrainWaitDuration.Enabled)
            DrainWaitDuration.Record(ToMilliseconds(Stopwatch.GetTimestamp() - startedAt));
    }

    internal static void RecordFileLeasesAcquired(int count) => FileLeasesAcquired.Add(count);

    internal static void RecordRegistryLockWait(long startedAt)
    {
        RegistryLockContentions.Add(1);
        if (RegistryLockWaitDuration.Enabled)
            RegistryLockWaitDuration.Record(ToMilliseconds(Stopwatch.GetTimestamp() - startedAt));
    }

    internal static void RecordRegistryLockHold(long heldSince)
    {
        if (RegistryLockHoldDuration.Enabled)
            RegistryLockHoldDuration.Record(ToMilliseconds(Stopwatch.GetTimestamp() - heldSince));
    }

    internal static void RecordDelete(string result, long startedAt)
    {
        var tags = new TagList { { "result", result } };
        Deletes.Add(1, tags);
        if (DeleteDuration.Enabled)
            DeleteDuration.Record(ToMilliseconds(Stopwatch.GetTimestamp() - startedAt), tags);
    }

    internal static void RecordDeleteDeferred() => DeletesDeferred.Add(1);

    internal static void RecordRetry(string operation, int delayMilliseconds)
    {
        var tags = new TagList { { "operation", operation } };
        Retries.Add(1, tags);
        RetryDelay.Add(delayMilliseconds, tags);
    }

    /// <summary>Whether a listener needs output sizes, which cost one length query per close.</summary>
    internal static bool IsOutputSizeMeasured => OutputBytes.Enabled || OutputPreallocatedWrittenBytes.Enabled;

    internal static void RecordOutputOpened()
    {
        OutputsOpened.Add(1);
        OutputsActive.Add(1);
    }

    internal static void RecordOutputClosed(long bytesWritten, int bufferFlushes, long bufferFlushTicks, long preallocationBytes)
    {
        OutputsActive.Add(-1);
        OutputBytes.Add(bytesWritten);
        OutputBufferFlushes.Add(bufferFlushes);
        if (OutputBufferFlushDuration.Enabled)
            OutputBufferFlushDuration.Record(ToMilliseconds(bufferFlushTicks));
        if (preallocationBytes > 0)
        {
            OutputPreallocatedBytes.Add(preallocationBytes);
            OutputPreallocatedWrittenBytes.Add(bytesWritten);
        }
    }

    /// <summary>Registers gauges read only when a listener collects, so they cost nothing otherwise.</summary>
    internal static void EnsureObservableInstruments() => _ = s_observableInstruments;

    private static readonly object s_observableInstruments = CreateObservableInstruments();

    private static object CreateObservableInstruments()
    {
        Meter.CreateObservableGauge(
            "leancorpus.store.file_leases.active",
            static () => Store.FileLifetimeRegistry.GetProcessTotals().FileLeases,
            unit: "{lease}",
            description: "File lifetime leases currently held, across every registered index directory.");
        Meter.CreateObservableGauge(
            "leancorpus.store.deletes.pending",
            static () => Store.FileLifetimeRegistry.GetProcessTotals().PendingDeletes,
            unit: "{file}",
            description: "Files whose deletion is deferred until their last lease is released.");
        Meter.CreateObservableGauge(
            "leancorpus.store.lifetime_registry.files",
            static () => Store.FileLifetimeRegistry.GetProcessTotals().TrackedFiles,
            unit: "{file}",
            description: "Files tracked by the file lifetime registry.");
        Meter.CreateObservableGauge(
            "leancorpus.store.lifetime_registry.directories",
            static () => Store.FileLifetimeRegistry.GetProcessTotals().Directories,
            unit: "{directory}",
            description: "Index directories registered with the file lifetime registry.");
        return new object();
    }

    internal static void RecordCommitPhase(CommitPhase phase, bool durable, TimeSpan elapsed)
    {
        if (!CommitPhaseDuration.Enabled)
            return;
        CommitPhaseDuration.Record(elapsed.TotalMilliseconds, new TagList
        {
            { "phase", CommitPhaseNames.Get(phase) },
            { "durable", durable }
        });
    }

    internal static void RecordCommitOperation(CommitOperation operation, bool succeeded)
    {
        if (!CommitOperations.Enabled)
            return;
        CommitOperations.Add(1, new TagList
        {
            { "operation", CommitPhaseNames.Get(operation) },
            { "result", succeeded ? "success" : "failure" }
        });
    }

    internal static void RecordDurabilityCandidates(int files, long bytes)
    {
        DurabilityCandidateFiles.Add(files);
        DurabilityCandidateBytes.Add(bytes);
    }

    internal static void RecordFilePersistence(bool succeeded, long startedAt)
        => RecordPersistence("file", succeeded ? "success" : "failure", startedAt);

    internal static void RecordDirectoryPersistence(Store.DirectorySyncResult result, long startedAt)
        => RecordPersistence("directory", GetResultName(result), startedAt);

    internal static void RecordDurabilityBaseline(int filesRegistered)
    {
        DurabilityBaselines.Add(1);
        DurabilityBaselineFiles.Add(filesRegistered);
    }

    internal static void RecordCompoundPack(CompoundPackOrigin origin, in CompoundPackMeasurement measurement)
    {
        var tags = new TagList { { "origin", GetOriginName(origin) } };
        CompoundPacks.Add(1, tags);
        CompoundMembers.Add(measurement.Members, tags);
        CompoundInputBytes.Add(measurement.InputBytes, tags);
        CompoundOutputBytes.Add(measurement.OutputBytes, tags);
        if (CompoundPackDuration.Enabled)
            CompoundPackDuration.Record(ToMilliseconds(measurement.ElapsedTicks), tags);
    }

    internal static string GetResultName(Store.DirectorySyncResult result) => result switch
    {
        Store.DirectorySyncResult.Succeeded => "success",
        Store.DirectorySyncResult.Unsupported => "unsupported",
        Store.DirectorySyncResult.SkippedUnsupported => "skipped_unsupported",
        _ => "failure",
    };

    internal static string GetOriginName(CompoundPackOrigin origin) => origin switch
    {
        CompoundPackOrigin.Flush => "flush",
        CompoundPackOrigin.Merge => "merge",
        _ => "migration",
    };

    internal static double ToMilliseconds(long stopwatchTicks) => stopwatchTicks * 1000d / Stopwatch.Frequency;

    private static void RecordPersistence(string target, string result, long startedAt)
    {
        bool requests = PersistenceRequests.Enabled;
        bool duration = PersistenceDuration.Enabled;
        if (!requests && !duration)
            return;

        var tags = new TagList { { "target", target }, { "result", result } };
        if (requests)
            PersistenceRequests.Add(1, tags);
        if (duration)
            PersistenceDuration.Record(ToMilliseconds(Stopwatch.GetTimestamp() - startedAt), tags);
    }
}

/// <summary>Where a compound container was packed.</summary>
internal enum CompoundPackOrigin
{
    Flush,
    Merge,
    Migration,
}

/// <summary>The measured work of one compound pack.</summary>
internal readonly record struct CompoundPackMeasurement(int Members, long InputBytes, long OutputBytes, long ElapsedTicks);
