using Rowles.LeanCorpus.Diagnostics;

namespace Rowles.LeanCorpus.Server.Core.Diagnostics.Telemetry;

/// <summary>
/// Sends every engine reading to the host's own collector and to the Server's switchable collector, so a collector
/// configured through the engine profile keeps working beside Server telemetry. Snapshots come from the host's collector.
/// </summary>
internal sealed class FanOutMetricsCollector(IMetricsCollector host, IMetricsCollector server) : IMetricsCollector
{
    /// <summary>Returns the collector an index should use: <paramref name="server"/> alone when the host configured none.</summary>
    internal static IMetricsCollector Combine(IMetricsCollector? host, IMetricsCollector server)
        => host is null or NullMetricsCollector || ReferenceEquals(host, server) ? server : new FanOutMetricsCollector(host, server);

    #region Forwarded calls

    /// <inheritdoc />
    public void RecordSearchLatency(TimeSpan elapsed) { host.RecordSearchLatency(elapsed); server.RecordSearchLatency(elapsed); }

    /// <inheritdoc />
    public void RecordCacheHit() { host.RecordCacheHit(); server.RecordCacheHit(); }

    /// <inheritdoc />
    public void RecordCacheMiss() { host.RecordCacheMiss(); server.RecordCacheMiss(); }

    /// <inheritdoc />
    public void RecordFlush(TimeSpan elapsed) { host.RecordFlush(elapsed); server.RecordFlush(elapsed); }

    /// <inheritdoc />
    public void RecordMerge(TimeSpan elapsed, int segmentsMerged) { host.RecordMerge(elapsed, segmentsMerged); server.RecordMerge(elapsed, segmentsMerged); }

    /// <inheritdoc />
    public void RecordCommit(TimeSpan elapsed) { host.RecordCommit(elapsed); server.RecordCommit(elapsed); }

    /// <inheritdoc />
    public void RecordFileSync(TimeSpan elapsed, long bytes, int fileCount) { host.RecordFileSync(elapsed, bytes, fileCount); server.RecordFileSync(elapsed, bytes, fileCount); }

    /// <inheritdoc />
    public void RecordCodecFlush(string codec, TimeSpan elapsed, long bytesWritten) { host.RecordCodecFlush(codec, elapsed, bytesWritten); server.RecordCodecFlush(codec, elapsed, bytesWritten); }

    /// <inheritdoc />
    public void RecordWriterMemory(long activeBytes, long flushingBytes, long deleteBytes) { host.RecordWriterMemory(activeBytes, flushingBytes, deleteBytes); server.RecordWriterMemory(activeBytes, flushingBytes, deleteBytes); }

    /// <inheritdoc />
    public void RecordDeleteApplication(TimeSpan elapsed, int terms, int changedSegments) { host.RecordDeleteApplication(elapsed, terms, changedSegments); server.RecordDeleteApplication(elapsed, terms, changedSegments); }

    /// <inheritdoc />
    public void RecordMergeBacklog(long pendingBytes, TimeSpan producerStall) { host.RecordMergeBacklog(pendingBytes, producerStall); server.RecordMergeBacklog(pendingBytes, producerStall); }

    /// <inheritdoc />
    public void RecordHnswSearch(TimeSpan elapsed, int nodesVisited) { host.RecordHnswSearch(elapsed, nodesVisited); server.RecordHnswSearch(elapsed, nodesVisited); }

    /// <inheritdoc />
    public void RecordHnswSearch(TimeSpan elapsed, int nodesVisited, int scannedVectors, bool usedExhaustiveFallback)
    {
        host.RecordHnswSearch(elapsed, nodesVisited, scannedVectors, usedExhaustiveFallback);
        server.RecordHnswSearch(elapsed, nodesVisited, scannedVectors, usedExhaustiveFallback);
    }

    /// <inheritdoc />
    public void RecordHnswSelectiveFilterScan(int vectorsScanned) { host.RecordHnswSelectiveFilterScan(vectorsScanned); server.RecordHnswSelectiveFilterScan(vectorsScanned); }

    /// <inheritdoc />
    public void RecordVectorExactScan(int vectorsScanned, bool retiredHnswGraphIgnored) { host.RecordVectorExactScan(vectorsScanned, retiredHnswGraphIgnored); server.RecordVectorExactScan(vectorsScanned, retiredHnswGraphIgnored); }

    /// <inheritdoc />
    public void RecordVectorSearchRoute(VectorSearchRoute route) { host.RecordVectorSearchRoute(route); server.RecordVectorSearchRoute(route); }

    /// <inheritdoc />
    public void RecordVectorGraphWastedTraversal(TimeSpan elapsed, int distanceEvaluations) { host.RecordVectorGraphWastedTraversal(elapsed, distanceEvaluations); server.RecordVectorGraphWastedTraversal(elapsed, distanceEvaluations); }

    /// <inheritdoc />
    public void RecordVectorGraphBuildSkipped(VectorGraphBuildSkipReason reason) { host.RecordVectorGraphBuildSkipped(reason); server.RecordVectorGraphBuildSkipped(reason); }

    /// <inheritdoc />
    public void RecordHnswBuild(TimeSpan elapsed, int nodes) { host.RecordHnswBuild(elapsed, nodes); server.RecordHnswBuild(elapsed, nodes); }

    /// <inheritdoc />
    public MetricsSnapshot GetSnapshot() => host.GetSnapshot();

    #endregion
}
