using System.Diagnostics;

namespace Rowles.LeanCorpus.Diagnostics;

/// <summary>Process-wide counters for low-level filesystem operations.</summary>
public static class FileSystemDiagnostics
{
    private static long s_filesCreated;
    private static long s_retryCount;
    private static long s_retryDelayMilliseconds;
    private static long s_syncOperationCount;
    private static long s_syncStopwatchTicks;
    private static long s_dirtyRegistrations;
    private static long s_dirtySnapshotCount;
    private static long s_dirtySnapshotEntriesScanned;
    private static long s_dirtySnapshotEntriesReturned;
    private static long s_fileSyncCount;
    private static long s_fileSyncStopwatchTicks;
    private static long s_directorySyncAttemptCount;
    private static long s_directorySyncSuccessCount;
    private static long s_directorySyncUnsupportedCount;
    private static long s_directorySyncSkippedCount;
    private static long s_directorySyncStopwatchTicks;
    private static long s_immediateDurableAtomicWriteCount;
    private static long s_indexInputOpenCount;
    private static long s_memoryMappedFileCreationCount;
    private static long s_memoryMappedViewCreationCount;
    private static long s_activeLifetimeLeases;
    private static long s_maximumActiveLifetimeLeases;
    private static long s_lifetimeLeaseAcquisitions;
    private static long s_readSessions;
    private static int s_detailedMeasurementScopes;

    /// <summary>Returns a point-in-time snapshot of filesystem counters.</summary>
    public static FileSystemDiagnosticsSnapshot GetSnapshot() => new(
        Interlocked.Read(ref s_filesCreated),
        Interlocked.Read(ref s_retryCount),
        Interlocked.Read(ref s_retryDelayMilliseconds),
        Interlocked.Read(ref s_syncOperationCount),
        Interlocked.Read(ref s_syncStopwatchTicks) * 1000d / Stopwatch.Frequency)
    {
        DirtyRegistrations = Interlocked.Read(ref s_dirtyRegistrations),
        DirtySnapshotCount = Interlocked.Read(ref s_dirtySnapshotCount),
        DirtySnapshotEntriesScanned = Interlocked.Read(ref s_dirtySnapshotEntriesScanned),
        DirtySnapshotEntriesReturned = Interlocked.Read(ref s_dirtySnapshotEntriesReturned),
        FileSyncCount = Interlocked.Read(ref s_fileSyncCount),
        FileSyncElapsedMilliseconds = ToMilliseconds(Interlocked.Read(ref s_fileSyncStopwatchTicks)),
        DirectorySyncAttemptCount = Interlocked.Read(ref s_directorySyncAttemptCount),
        DirectorySyncSuccessCount = Interlocked.Read(ref s_directorySyncSuccessCount),
        DirectorySyncUnsupportedCount = Interlocked.Read(ref s_directorySyncUnsupportedCount),
        DirectorySyncSkippedCount = Interlocked.Read(ref s_directorySyncSkippedCount),
        DirectorySyncElapsedMilliseconds = ToMilliseconds(Interlocked.Read(ref s_directorySyncStopwatchTicks)),
        ImmediateDurableAtomicWriteCount = Interlocked.Read(ref s_immediateDurableAtomicWriteCount),
        IndexInputOpenCount = Interlocked.Read(ref s_indexInputOpenCount),
        MemoryMappedFileCreationCount = Interlocked.Read(ref s_memoryMappedFileCreationCount),
        MemoryMappedViewCreationCount = Interlocked.Read(ref s_memoryMappedViewCreationCount),
        ActiveLifetimeLeases = Interlocked.Read(ref s_activeLifetimeLeases),
        MaximumActiveLifetimeLeases = Interlocked.Read(ref s_maximumActiveLifetimeLeases),
        LifetimeLeaseAcquisitionCount = Interlocked.Read(ref s_lifetimeLeaseAcquisitions),
        ReadSessionCount = Interlocked.Read(ref s_readSessions)
    };

    /// <summary>
    /// Enables detailed dirty-tracker, atomic-writer, input, mapping, lifetime-lease and read-session
    /// counters, and file lifetime registry lock-hold timing, until the returned scope is disposed.
    /// They are disabled by default to keep hot indexing and search paths free of extra global atomics.
    /// </summary>
    public static IDisposable BeginDetailedMeasurement()
    {
        Interlocked.Increment(ref s_detailedMeasurementScopes);
        return new DetailedMeasurementScope();
    }

    internal static void RecordFileCreated()
    {
        FileSystemMeasurement.Record(FileSystemMeasurement.FileCreated);
        Interlocked.Increment(ref s_filesCreated);
    }

    /// <summary>Reads the process-wide retry totals without allocating a full snapshot.</summary>
    internal static (long Count, long DelayMilliseconds) GetRetrySnapshot()
        => (Interlocked.Read(ref s_retryCount), Interlocked.Read(ref s_retryDelayMilliseconds));

    internal static void RecordRetry(string operation, int delayMilliseconds)
    {
        Interlocked.Increment(ref s_retryCount);
        Interlocked.Add(ref s_retryDelayMilliseconds, delayMilliseconds);
        StoreTelemetry.RecordRetry(operation, delayMilliseconds);
    }

    /// <summary>Gets whether a detailed measurement scope is open.</summary>
    internal static bool IsDetailedMeasurementEnabled => Volatile.Read(ref s_detailedMeasurementScopes) != 0;

    internal static long StartSync() => Stopwatch.GetTimestamp();

    internal static void RecordSync(long startedAt)
    {
        Interlocked.Increment(ref s_syncOperationCount);
        Interlocked.Add(ref s_syncStopwatchTicks, Stopwatch.GetTimestamp() - startedAt);
    }

    internal static void RecordDirtyRegistration()
    {
        if (Volatile.Read(ref s_detailedMeasurementScopes) != 0)
            Interlocked.Increment(ref s_dirtyRegistrations);
    }

    internal static void RecordDirtySnapshot(int entriesScanned, int entriesReturned)
    {
        if (Volatile.Read(ref s_detailedMeasurementScopes) == 0)
            return;
        Interlocked.Increment(ref s_dirtySnapshotCount);
        Interlocked.Add(ref s_dirtySnapshotEntriesScanned, entriesScanned);
        Interlocked.Add(ref s_dirtySnapshotEntriesReturned, entriesReturned);
    }

    internal static long StartFileSync() => Stopwatch.GetTimestamp();

    internal static void RecordFileSync(long startedAt)
    {
        Interlocked.Increment(ref s_fileSyncCount);
        Interlocked.Add(ref s_fileSyncStopwatchTicks, Stopwatch.GetTimestamp() - startedAt);
    }

    internal static long StartDirectorySync() => Stopwatch.GetTimestamp();

    internal static void RecordDirectorySync(long startedAt, Store.DirectorySyncResult result)
    {
        if (result != Store.DirectorySyncResult.SkippedUnsupported)
            Interlocked.Increment(ref s_directorySyncAttemptCount);
        if (result == Store.DirectorySyncResult.Succeeded)
            Interlocked.Increment(ref s_directorySyncSuccessCount);
        else if (result == Store.DirectorySyncResult.Unsupported)
            Interlocked.Increment(ref s_directorySyncUnsupportedCount);
        else if (result == Store.DirectorySyncResult.SkippedUnsupported)
            Interlocked.Increment(ref s_directorySyncSkippedCount);
        Interlocked.Add(ref s_directorySyncStopwatchTicks, Stopwatch.GetTimestamp() - startedAt);
    }

    internal static void RecordImmediateDurableAtomicWrite()
    {
        if (Volatile.Read(ref s_detailedMeasurementScopes) != 0)
            Interlocked.Increment(ref s_immediateDurableAtomicWriteCount);
    }

    internal static void RecordIndexInputOpen()
    {
        FileSystemMeasurement.Record(FileSystemMeasurement.InputOpen);
        if (Volatile.Read(ref s_detailedMeasurementScopes) != 0)
            Interlocked.Increment(ref s_indexInputOpenCount);
    }

    internal static void RecordMemoryMappedFileCreation()
    {
        FileSystemMeasurement.Record(FileSystemMeasurement.MmapFile);
        if (Volatile.Read(ref s_detailedMeasurementScopes) != 0)
            Interlocked.Increment(ref s_memoryMappedFileCreationCount);
    }

    internal static void RecordMemoryMappedViewCreation()
    {
        FileSystemMeasurement.Record(FileSystemMeasurement.MmapView);
        if (Volatile.Read(ref s_detailedMeasurementScopes) != 0)
            Interlocked.Increment(ref s_memoryMappedViewCreationCount);
    }

    internal static bool RecordLifetimeLeaseAcquired()
    {
        if (Volatile.Read(ref s_detailedMeasurementScopes) == 0)
            return false;

        Interlocked.Increment(ref s_lifetimeLeaseAcquisitions);
        long active = Interlocked.Increment(ref s_activeLifetimeLeases);
        long maximum = Volatile.Read(ref s_maximumActiveLifetimeLeases);
        while (active > maximum)
        {
            long observed = Interlocked.CompareExchange(ref s_maximumActiveLifetimeLeases, active, maximum);
            if (observed == maximum)
                break;
            maximum = observed;
        }

        return true;
    }

    internal static void RecordLifetimeLeaseReleased() => Interlocked.Decrement(ref s_activeLifetimeLeases);

    /// <summary>
    /// Counts one scoped read session. Sessions amortise drain synchronisation over a decoded block
    /// (ADR027); comparing them with lease acquisitions shows whether hot decoders use them. Primitive
    /// per-call drain entries are deliberately not counted, to keep the hottest reads untouched.
    /// </summary>
    internal static void RecordReadSession()
    {
        if (Volatile.Read(ref s_detailedMeasurementScopes) != 0)
            Interlocked.Increment(ref s_readSessions);
    }

    private static double ToMilliseconds(long ticks) => ticks * 1000d / Stopwatch.Frequency;

    private sealed class DetailedMeasurementScope : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                Interlocked.Decrement(ref s_detailedMeasurementScopes);
        }
    }
}

/// <summary>Point-in-time process-wide filesystem counters.</summary>
/// <param name="FilesCreated">Successful create or create-new file opens.</param>
/// <param name="RetryCount">Filesystem operations retried after classified transient failures.</param>
/// <param name="RetryDelayMilliseconds">Total requested retry delay.</param>
/// <param name="SyncOperationCount">File and directory synchronisation calls.</param>
/// <param name="SyncElapsedMilliseconds">Cumulative elapsed synchronisation time.</param>
public readonly record struct FileSystemDiagnosticsSnapshot(
    long FilesCreated,
    long RetryCount,
    long RetryDelayMilliseconds,
    long SyncOperationCount,
    double SyncElapsedMilliseconds)
{
    /// <summary>Gets the number of file versions registered as dirty.</summary>
    public long DirtyRegistrations { get; init; }

    /// <summary>Gets the number of dirty-state snapshots requested by commits.</summary>
    public long DirtySnapshotCount { get; init; }

    /// <summary>Gets the number of entries inspected by dirty-state snapshots.</summary>
    public long DirtySnapshotEntriesScanned { get; init; }

    /// <summary>Gets the number of entries returned by dirty-state snapshots.</summary>
    public long DirtySnapshotEntriesReturned { get; init; }

    /// <summary>Gets the number of file synchronisation operations.</summary>
    public long FileSyncCount { get; init; }

    /// <summary>Gets cumulative elapsed time spent synchronising files.</summary>
    public double FileSyncElapsedMilliseconds { get; init; }

    /// <summary>Gets the number of native directory synchronisation attempts.</summary>
    public long DirectorySyncAttemptCount { get; init; }

    /// <summary>Gets the number of successful native directory synchronisations.</summary>
    public long DirectorySyncSuccessCount { get; init; }

    /// <summary>Gets the number of native directory synchronisations found to be unsupported.</summary>
    public long DirectorySyncUnsupportedCount { get; init; }

    /// <summary>Gets the number of directory synchronisations skipped after capability detection.</summary>
    public long DirectorySyncSkippedCount { get; init; }

    /// <summary>Gets cumulative elapsed time spent in directory synchronisation calls.</summary>
    public double DirectorySyncElapsedMilliseconds { get; init; }

    /// <summary>Gets the number of atomic writers requesting immediate independent durability.</summary>
    public long ImmediateDurableAtomicWriteCount { get; init; }

    /// <summary>Gets the number of logical <c>IndexInput</c> instances opened.</summary>
    public long IndexInputOpenCount { get; init; }

    /// <summary>Gets the number of physical memory-mapped files created.</summary>
    public long MemoryMappedFileCreationCount { get; init; }

    /// <summary>Gets the number of physical memory-mapped views created.</summary>
    public long MemoryMappedViewCreationCount { get; init; }

    /// <summary>Gets the current number of active long-lived operation leases.</summary>
    public long ActiveLifetimeLeases { get; init; }

    /// <summary>Gets the process-wide high-water mark for active long-lived operation leases.</summary>
    public long MaximumActiveLifetimeLeases { get; init; }

    /// <summary>Gets the number of long-lived operation leases acquired.</summary>
    public long LifetimeLeaseAcquisitionCount { get; init; }

    /// <summary>Gets the number of scoped read sessions opened by internal decoders.</summary>
    public long ReadSessionCount { get; init; }
}
