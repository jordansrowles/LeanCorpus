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
