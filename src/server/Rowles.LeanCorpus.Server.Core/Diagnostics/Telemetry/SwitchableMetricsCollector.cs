using Rowles.LeanCorpus.Diagnostics;

namespace Rowles.LeanCorpus.Server.Core.Diagnostics.Telemetry;

/// <summary>
/// The engine collector every Server index receives when it opens. It forwards to a target the telemetry service
/// swaps at run time, so switching collection on or off never reopens an index. While off, the target is the
/// no-op collector and a call costs one volatile read.
/// </summary>
internal sealed class SwitchableMetricsCollector : IMetricsCollector
{
    private volatile IMetricsCollector _target = NullMetricsCollector.Instance;

    /// <summary>The collector calls currently go to.</summary>
    internal IMetricsCollector Target => _target;

    /// <summary>Sends further calls to <paramref name="target"/>, or nowhere when it is <see langword="null"/>.</summary>
    internal void Switch(IMetricsCollector? target) => _target = target ?? NullMetricsCollector.Instance;

    #region Forwarded calls

    /// <inheritdoc />
    public void RecordSearchLatency(TimeSpan elapsed) => _target.RecordSearchLatency(elapsed);

    /// <inheritdoc />
    public void RecordCacheHit() => _target.RecordCacheHit();

    /// <inheritdoc />
    public void RecordCacheMiss() => _target.RecordCacheMiss();

    /// <inheritdoc />
    public void RecordFlush(TimeSpan elapsed) => _target.RecordFlush(elapsed);

    /// <inheritdoc />
    public void RecordMerge(TimeSpan elapsed, int segmentsMerged) => _target.RecordMerge(elapsed, segmentsMerged);

    /// <inheritdoc />
    public void RecordCommit(TimeSpan elapsed) => _target.RecordCommit(elapsed);

    /// <inheritdoc />
    public void RecordFileSync(TimeSpan elapsed, long bytes, int fileCount) => _target.RecordFileSync(elapsed, bytes, fileCount);

    /// <inheritdoc />
    public void RecordCodecFlush(string codec, TimeSpan elapsed, long bytesWritten) => _target.RecordCodecFlush(codec, elapsed, bytesWritten);

    /// <inheritdoc />
    public void RecordWriterMemory(long activeBytes, long flushingBytes, long deleteBytes) => _target.RecordWriterMemory(activeBytes, flushingBytes, deleteBytes);

    /// <inheritdoc />
    public void RecordDeleteApplication(TimeSpan elapsed, int terms, int changedSegments) => _target.RecordDeleteApplication(elapsed, terms, changedSegments);

    /// <inheritdoc />
    public void RecordMergeBacklog(long pendingBytes, TimeSpan producerStall) => _target.RecordMergeBacklog(pendingBytes, producerStall);

    /// <inheritdoc />
    public void RecordHnswSearch(TimeSpan elapsed, int nodesVisited) => _target.RecordHnswSearch(elapsed, nodesVisited);

    /// <inheritdoc />
    public void RecordHnswSearch(TimeSpan elapsed, int nodesVisited, int scannedVectors, bool usedExhaustiveFallback)
        => _target.RecordHnswSearch(elapsed, nodesVisited, scannedVectors, usedExhaustiveFallback);

    /// <inheritdoc />
    public void RecordHnswSelectiveFilterScan(int vectorsScanned) => _target.RecordHnswSelectiveFilterScan(vectorsScanned);

    /// <inheritdoc />
    public void RecordVectorExactScan(int vectorsScanned, bool retiredHnswGraphIgnored) => _target.RecordVectorExactScan(vectorsScanned, retiredHnswGraphIgnored);

    /// <inheritdoc />
    public void RecordVectorSearchRoute(VectorSearchRoute route) => _target.RecordVectorSearchRoute(route);

    /// <inheritdoc />
    public void RecordVectorGraphWastedTraversal(TimeSpan elapsed, int distanceEvaluations) => _target.RecordVectorGraphWastedTraversal(elapsed, distanceEvaluations);

    /// <inheritdoc />
    public void RecordVectorGraphBuildSkipped(VectorGraphBuildSkipReason reason) => _target.RecordVectorGraphBuildSkipped(reason);

    /// <inheritdoc />
    public void RecordHnswBuild(TimeSpan elapsed, int nodes) => _target.RecordHnswBuild(elapsed, nodes);

    /// <inheritdoc />
    public MetricsSnapshot GetSnapshot() => _target.GetSnapshot();

    #endregion
}
