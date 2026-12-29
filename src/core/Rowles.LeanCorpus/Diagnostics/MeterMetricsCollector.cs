using System.Diagnostics.Metrics;

namespace Rowles.LeanCorpus.Diagnostics;

/// <summary>
/// <see cref="IMetricsCollector"/> backed by <see cref="System.Diagnostics.Metrics.Meter"/>.
/// Instruments are published under the meter name <c>Rowles.LeanCorpus</c> and can be consumed
/// by any <see cref="MeterListener"/> — including OpenTelemetry OTLP exporters.
/// </summary>
/// <remarks>
/// Construct once and assign to both <see cref="Search.Searcher.IndexSearcherConfig.Metrics"/>
/// and <see cref="Index.Indexer.IndexWriterConfig.Metrics"/> so all operations share the same meter.
/// Pass an <see cref="IMeterFactory"/> when using the Microsoft.Extensions.DependencyInjection hosting
/// model; otherwise a standalone <see cref="Meter"/> is created automatically.
/// </remarks>
public sealed class MeterMetricsCollector : IMetricsCollector, IDisposable
{
    private readonly Meter _meter;
    private readonly bool _ownsMeter;

    private readonly Histogram<double> _searchDuration;
    private readonly Counter<long> _searchCount;
    private readonly Counter<long> _cacheHits;
    private readonly Counter<long> _cacheMisses;
    private readonly Histogram<double> _flushDuration;
    private readonly Histogram<double> _mergeDuration;
    private readonly Counter<long> _mergeSegments;
    private readonly Histogram<double> _commitDuration;
    private readonly Histogram<double> _fileSyncDuration;
    private readonly Counter<long> _fileSyncBytes;
    private readonly Counter<long> _fileSyncFiles;
    private readonly Histogram<double> _hnswSearchDuration;
    private readonly Histogram<long> _hnswNodesVisited;
    private readonly Histogram<long> _hnswVectorsScanned;
    private readonly Counter<long> _hnswExhaustiveFallbacks;
    private readonly Counter<long> _hnswSelectiveFilterScans;
    private readonly Histogram<long> _hnswSelectiveFilterVectorsScanned;
    private readonly Counter<long> _vectorExactScans;
    private readonly Histogram<long> _vectorExactVectorsScanned;
    private readonly Counter<long> _vectorRetiredHnswExactScans;
    private readonly Counter<long> _vectorSearchRoutes;
    private readonly Counter<long> _vectorGraphWastedEvaluations;
    private readonly Histogram<double> _vectorGraphWastedDuration;
    private readonly Counter<long> _vectorGraphBuildsSkipped;
    private readonly Histogram<double> _hnswBuildDuration;
    private readonly Histogram<long> _hnswBuildSize;

#pragma warning disable CS0169 // padding fields for false-sharing prevention
    // Cache line 1: Search
    private long _snSearchCount;
    private long _snSearchTotalMs;
    private long _snSearchMaxMs;
    private long _padSn1_0, _padSn1_1, _padSn1_2, _padSn1_3, _padSn1_4;

    // Cache line 2: Cache
    private long _snCacheHits;
    private long _snCacheMisses;
    private long _padSn2_0, _padSn2_1, _padSn2_2, _padSn2_3, _padSn2_4, _padSn2_5;

    // Cache line 3: Flush
    private long _snFlushCount;
    private long _snFlushTotalMs;
    private long _padSn3_0, _padSn3_1, _padSn3_2, _padSn3_3, _padSn3_4, _padSn3_5;

    // Cache line 4: Merge
    private long _snMergeCount;
    private long _snMergeSegments;
    private long _snMergeTotalMs;
    private long _padSn4_0, _padSn4_1, _padSn4_2, _padSn4_3, _padSn4_4;

    #region Cache line 5: Commit

    private long _snCommitCount;
    private long _snCommitTotalMs;
    private long _snFileSyncOperationCount;
    private long _snFileSyncTotalMs;
    private long _snFileSyncBytes;
    private long _snFileSyncFileCount;
    private long _padSn5_0, _padSn5_1;

    #endregion

    #region Cache line 6: HNSW

    private long _snHnswSearchCount;
    private long _snHnswSearchTotalMs;
    private long _snHnswNodesVisited;
    private long _snHnswVectorsScanned;
    private long _snHnswExhaustiveFallbackCount;
    private long _snHnswSelectiveFilterScanCount;
    private long _snHnswSelectiveFilterVectorsScanned;
    private long _snVectorExactScanCount;
    private long _snVectorExactVectorsScanned;
    private long _snVectorRetiredHnswExactScanCount;
    private long _snVectorGraphRouteCount;
    private long _snVectorGraphFallbackCount;
    private long _snVectorGraphWastedTraversalCount;
    private long _snVectorGraphWastedEvaluations;
    private long _snVectorGraphWastedTicks;
    private long _snVectorGraphBuildSkippedCount;
    private long _snHnswBuildCount;
    private long _snHnswBuildTotalMs;
    private long _snHnswNodesBuilt;
    private long _padSn6_0, _padSn6_1;

#pragma warning restore CS0169

    #endregion

    #region Cache line 7: Latency (array = 64 B)

    private readonly long[] _snLatencyBuckets = new long[8];
    private static readonly int[] BucketThresholdsMs = [1, 5, 10, 50, 100, 500, 1000];

    /// <summary>
    /// Initialises a <see cref="MeterMetricsCollector"/> using the provided <see cref="IMeterFactory"/>
    /// (for hosted / DI scenarios). If <paramref name="meterFactory"/> is <see langword="null"/> a
    /// standalone <see cref="Meter"/> is created and owned by this instance.
    /// </summary>
    public MeterMetricsCollector(IMeterFactory? meterFactory = null)
    {
        if (meterFactory is not null)
        {
            _meter = meterFactory.Create(LeanCorpusTelemetry.MeterName, LeanCorpusTelemetry.Version);
            _ownsMeter = false;
        }
        else
        {
            _meter = LeanCorpusMaintenanceMetrics.Meter;
            _ownsMeter = false;
        }

        _searchDuration = _meter.CreateHistogram<double>(
            "leancorpus.search.duration", unit: "ms",
            description: "Elapsed time for each search operation.");

        _searchCount = _meter.CreateCounter<long>(
            "leancorpus.search.count", unit: "{query}",
            description: "Total number of search operations executed.");

        _cacheHits = _meter.CreateCounter<long>(
            "leancorpus.cache.hits", unit: "{hit}",
            description: "Number of query cache hits.");

        _cacheMisses = _meter.CreateCounter<long>(
            "leancorpus.cache.misses", unit: "{miss}",
            description: "Number of query cache misses.");

        _flushDuration = _meter.CreateHistogram<double>(
            "leancorpus.index.flush.duration", unit: "ms",
            description: "Elapsed time for each segment flush.");

        _mergeDuration = _meter.CreateHistogram<double>(
            "leancorpus.index.merge.duration", unit: "ms",
            description: "Elapsed time for each segment merge.");

        _mergeSegments = _meter.CreateCounter<long>(
            "leancorpus.index.merge.segments", unit: "{segment}",
            description: "Total number of segments consumed by merge operations.");

        _commitDuration = _meter.CreateHistogram<double>(
            "leancorpus.index.commit.duration", unit: "ms",
            description: "Elapsed time for each index commit.");

        _fileSyncDuration = _meter.CreateHistogram<double>(
            "leancorpus.store.sync.duration", unit: "ms",
            description: "Elapsed time synchronising changed index files.");
        _fileSyncBytes = _meter.CreateCounter<long>(
            "leancorpus.store.sync.bytes", unit: "By",
            description: "Bytes submitted for durable file synchronisation.");
        _fileSyncFiles = _meter.CreateCounter<long>(
            "leancorpus.store.sync.files", unit: "{file}",
            description: "Changed files submitted for durable synchronisation.");

        _hnswSearchDuration = _meter.CreateHistogram<double>(
            "leancorpus.hnsw.search.duration", unit: "ms",
            description: "Elapsed time for each HNSW graph traversal.");

        _hnswNodesVisited = _meter.CreateHistogram<long>(
            "leancorpus.hnsw.search.nodes_visited", unit: "{node}",
            description: "Graph node visits per HNSW search, including retries; primary recall-vs-cost signal.");

        _hnswVectorsScanned = _meter.CreateHistogram<long>(
            "leancorpus.hnsw.search.scanned_vectors", unit: "{vector}",
            description: "Vectors examined by exhaustive scans after underfilled HNSW traversals.");

        _hnswExhaustiveFallbacks = _meter.CreateCounter<long>(
            "leancorpus.hnsw.search.exhaustive_fallbacks", unit: "{query}",
            description: "HNSW searches completed by an exhaustive underfill scan.");

        _hnswSelectiveFilterScans = _meter.CreateCounter<long>(
            "leancorpus.hnsw.search.selective_filter_scans", unit: "{query}",
            description: "Exact vector scans selected for highly selective HNSW filters.");

        _hnswSelectiveFilterVectorsScanned = _meter.CreateHistogram<long>(
            "leancorpus.hnsw.search.selective_filter_vectors_scanned", unit: "{vector}",
            description: "Vectors scored by highly selective HNSW filter scans.");

        _vectorExactScans = _meter.CreateCounter<long>(
            "leancorpus.vector.search.exact_scans", unit: "{query}",
            description: "Intentional exact vector scans, separate from HNSW underfill fallback scans.");
        _vectorExactVectorsScanned = _meter.CreateHistogram<long>(
            "leancorpus.vector.search.exact_scanned_vectors", unit: "{vector}",
            description: "Vectors scored by intentional exact vector scans.");
        _vectorRetiredHnswExactScans = _meter.CreateCounter<long>(
            "leancorpus.vector.search.retired_hnsw_exact_scans", unit: "{query}",
            description: "Exact vector scans that ignored an existing retired HNSW graph.");
        _vectorSearchRoutes = _meter.CreateCounter<long>(
            "leancorpus.vector.search.routes", unit: "{segment}",
            description: "Float32 vector query segments by candidate route (tag: route); every route except Graph is an exact scan.");
        _vectorGraphWastedEvaluations = _meter.CreateCounter<long>(
            "leancorpus.vector.graph.wasted_evaluations", unit: "{evaluation}",
            description: "Distance evaluations spent in vector graph traversals discarded for an exact fallback.");
        _vectorGraphWastedDuration = _meter.CreateHistogram<double>(
            "leancorpus.vector.graph.wasted_duration", unit: "ms",
            description: "Elapsed time of each vector graph traversal discarded for an exact fallback.");
        _vectorGraphBuildsSkipped = _meter.CreateCounter<long>(
            "leancorpus.vector.graph.builds_skipped", unit: "{field}",
            description: "Flushes and merges that wrote a vector field without its requested graph (tag: reason).");

        _hnswBuildDuration = _meter.CreateHistogram<double>(
            "leancorpus.hnsw.build.duration", unit: "ms",
            description: "Elapsed time for each HNSW graph build (flush or merge).");

        _hnswBuildSize = _meter.CreateHistogram<long>(
            "leancorpus.hnsw.build.nodes", unit: "{node}",
            description: "Nodes inserted per HNSW build operation.");
    }

    /// <inheritdoc/>
    public void RecordSearchLatency(TimeSpan elapsed)
    {
        double ms = elapsed.TotalMilliseconds;
        _searchDuration.Record(ms);
        _searchCount.Add(1);

        Interlocked.Increment(ref _snSearchCount);
        long msLong = (long)ms;
        Interlocked.Add(ref _snSearchTotalMs, msLong);
        InterlockedMax(ref _snSearchMaxMs, msLong);

        int bucket = 0;
        for (int i = 0; i < BucketThresholdsMs.Length; i++)
        {
            if (msLong < BucketThresholdsMs[i]) { bucket = i; break; }
            bucket = i + 1;
        }
        Interlocked.Increment(ref _snLatencyBuckets[bucket]);
    }

    /// <inheritdoc/>
    public void RecordCacheHit()
    {
        _cacheHits.Add(1);
        Interlocked.Increment(ref _snCacheHits);
    }

    /// <inheritdoc/>
    public void RecordCacheMiss()
    {
        _cacheMisses.Add(1);
        Interlocked.Increment(ref _snCacheMisses);
    }

    /// <inheritdoc/>
    public void RecordFlush(TimeSpan elapsed)
    {
        double ms = elapsed.TotalMilliseconds;
        _flushDuration.Record(ms);

        Interlocked.Increment(ref _snFlushCount);
        Interlocked.Add(ref _snFlushTotalMs, (long)ms);
    }

    /// <inheritdoc/>
    public void RecordMerge(TimeSpan elapsed, int segmentsMerged)
    {
        double ms = elapsed.TotalMilliseconds;
        _mergeDuration.Record(ms);
        _mergeSegments.Add(segmentsMerged);

        Interlocked.Increment(ref _snMergeCount);
        Interlocked.Add(ref _snMergeSegments, segmentsMerged);
        Interlocked.Add(ref _snMergeTotalMs, (long)ms);
    }

    /// <inheritdoc/>
    public void RecordCommit(TimeSpan elapsed)
    {
        double ms = elapsed.TotalMilliseconds;
        _commitDuration.Record(ms);

        Interlocked.Increment(ref _snCommitCount);
        Interlocked.Add(ref _snCommitTotalMs, (long)ms);
    }

    /// <inheritdoc/>
    public void RecordFileSync(TimeSpan elapsed, long bytes, int fileCount)
    {
        _fileSyncDuration.Record(elapsed.TotalMilliseconds);
        _fileSyncBytes.Add(bytes);
        _fileSyncFiles.Add(fileCount);
        Interlocked.Increment(ref _snFileSyncOperationCount);
        Interlocked.Add(ref _snFileSyncTotalMs, (long)elapsed.TotalMilliseconds);
        Interlocked.Add(ref _snFileSyncBytes, bytes);
        Interlocked.Add(ref _snFileSyncFileCount, fileCount);
    }

    /// <inheritdoc/>
    public void RecordHnswSearch(TimeSpan elapsed, int nodesVisited)
    {
        double ms = elapsed.TotalMilliseconds;
        _hnswSearchDuration.Record(ms);
        _hnswNodesVisited.Record(nodesVisited);

        Interlocked.Increment(ref _snHnswSearchCount);
        Interlocked.Add(ref _snHnswSearchTotalMs, (long)ms);
        Interlocked.Add(ref _snHnswNodesVisited, nodesVisited);
    }

    /// <inheritdoc/>
    public void RecordHnswSearch(TimeSpan elapsed, int nodesVisited, int scannedVectors, bool usedExhaustiveFallback)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(scannedVectors);
        RecordHnswSearch(elapsed, nodesVisited);
        _hnswVectorsScanned.Record(scannedVectors);
        Interlocked.Add(ref _snHnswVectorsScanned, scannedVectors);
        if (usedExhaustiveFallback)
        {
            _hnswExhaustiveFallbacks.Add(1);
            Interlocked.Increment(ref _snHnswExhaustiveFallbackCount);
        }
    }

    /// <inheritdoc/>
    public void RecordHnswSelectiveFilterScan(int vectorsScanned)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(vectorsScanned);
        _hnswSelectiveFilterScans.Add(1);
        _hnswSelectiveFilterVectorsScanned.Record(vectorsScanned);
        Interlocked.Increment(ref _snHnswSelectiveFilterScanCount);
        Interlocked.Add(ref _snHnswSelectiveFilterVectorsScanned, vectorsScanned);
    }

    /// <inheritdoc/>
    public void RecordVectorSearchRoute(VectorSearchRoute route)
    {
        _vectorSearchRoutes.Add(1, new KeyValuePair<string, object?>("route", RouteName(route)));
        if (route == VectorSearchRoute.Graph)
            Interlocked.Increment(ref _snVectorGraphRouteCount);
        else if (route != VectorSearchRoute.ExactNoGraph)
            Interlocked.Increment(ref _snVectorGraphFallbackCount);
    }

    // Constant tag values, so recording a route never formats or boxes an enum.
    private static string RouteName(VectorSearchRoute route) => route switch
    {
        VectorSearchRoute.Graph => "graph",
        VectorSearchRoute.ExactNoGraph => "exact_no_graph",
        VectorSearchRoute.ExactSelectiveFilter => "exact_selective_filter",
        VectorSearchRoute.ExactBudgetExceeded => "exact_budget_exceeded",
        VectorSearchRoute.ExactUnderfilled => "exact_underfilled",
        VectorSearchRoute.ExactGraphUnavailable => "exact_graph_unavailable",
        VectorSearchRoute.ExactScoreTransform => "exact_score_transform",
        VectorSearchRoute.ExactBudgetPredicted => "exact_budget_predicted",
        _ => "unknown",
    };

    /// <inheritdoc/>
    public void RecordVectorGraphWastedTraversal(TimeSpan elapsed, int distanceEvaluations)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(distanceEvaluations);
        _vectorGraphWastedEvaluations.Add(distanceEvaluations);
        _vectorGraphWastedDuration.Record(elapsed.TotalMilliseconds);
        Interlocked.Increment(ref _snVectorGraphWastedTraversalCount);
        Interlocked.Add(ref _snVectorGraphWastedEvaluations, distanceEvaluations);
        Interlocked.Add(ref _snVectorGraphWastedTicks, elapsed.Ticks);
    }

    /// <inheritdoc/>
    public void RecordVectorGraphBuildSkipped(VectorGraphBuildSkipReason reason)
    {
        _vectorGraphBuildsSkipped.Add(1, new KeyValuePair<string, object?>("reason", reason switch
        {
            VectorGraphBuildSkipReason.TooLarge => "too_large",
            VectorGraphBuildSkipReason.Unreachable => "unreachable",
            _ => "unknown",
        }));
        Interlocked.Increment(ref _snVectorGraphBuildSkippedCount);
    }

    /// <inheritdoc/>
    public void RecordVectorExactScan(int vectorsScanned, bool retiredHnswGraphIgnored)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(vectorsScanned);
        _vectorExactScans.Add(1);
        _vectorExactVectorsScanned.Record(vectorsScanned);
        Interlocked.Increment(ref _snVectorExactScanCount);
        Interlocked.Add(ref _snVectorExactVectorsScanned, vectorsScanned);
        if (retiredHnswGraphIgnored)
        {
            _vectorRetiredHnswExactScans.Add(1);
            Interlocked.Increment(ref _snVectorRetiredHnswExactScanCount);
        }
    }

    /// <inheritdoc/>
    public void RecordHnswBuild(TimeSpan elapsed, int nodes)
    {
        double ms = elapsed.TotalMilliseconds;
        _hnswBuildDuration.Record(ms);
        _hnswBuildSize.Record(nodes);

        Interlocked.Increment(ref _snHnswBuildCount);
        Interlocked.Add(ref _snHnswBuildTotalMs, (long)ms);
        Interlocked.Add(ref _snHnswNodesBuilt, nodes);
    }

    /// <inheritdoc/>
    public MetricsSnapshot GetSnapshot()
    {
        long searchCount = Interlocked.Read(ref _snSearchCount);
        long hits = Interlocked.Read(ref _snCacheHits);
        long misses = Interlocked.Read(ref _snCacheMisses);
        long total = hits + misses;

        var buckets = new long[_snLatencyBuckets.Length];
        for (int i = 0; i < buckets.Length; i++)
            buckets[i] = Interlocked.Read(ref _snLatencyBuckets[i]);

        return new MetricsSnapshot
        {
            SearchCount = searchCount,
            SearchTotalMs = Interlocked.Read(ref _snSearchTotalMs),
            SearchMaxMs = Interlocked.Read(ref _snSearchMaxMs),
            SearchAvgMs = searchCount > 0 ? (double)Interlocked.Read(ref _snSearchTotalMs) / searchCount : 0,
            CacheHits = hits,
            CacheMisses = misses,
            CacheHitRate = total > 0 ? (double)hits / total : 0,
            FlushCount = Interlocked.Read(ref _snFlushCount),
            FlushTotalMs = Interlocked.Read(ref _snFlushTotalMs),
            MergeCount = Interlocked.Read(ref _snMergeCount),
            MergeSegments = Interlocked.Read(ref _snMergeSegments),
            MergeTotalMs = Interlocked.Read(ref _snMergeTotalMs),
            CommitCount = Interlocked.Read(ref _snCommitCount),
            CommitTotalMs = Interlocked.Read(ref _snCommitTotalMs),
            FileSyncOperationCount = Interlocked.Read(ref _snFileSyncOperationCount),
            FileSyncTotalMs = Interlocked.Read(ref _snFileSyncTotalMs),
            FileSyncBytes = Interlocked.Read(ref _snFileSyncBytes),
            FileSyncFileCount = Interlocked.Read(ref _snFileSyncFileCount),
            LatencyHistogram = buckets,
            HnswSearchCount = Interlocked.Read(ref _snHnswSearchCount),
            HnswSearchTotalMs = Interlocked.Read(ref _snHnswSearchTotalMs),
            HnswNodesVisited = Interlocked.Read(ref _snHnswNodesVisited),
            HnswVectorsScanned = Interlocked.Read(ref _snHnswVectorsScanned),
            HnswExhaustiveFallbackCount = Interlocked.Read(ref _snHnswExhaustiveFallbackCount),
            HnswSelectiveFilterScanCount = Interlocked.Read(ref _snHnswSelectiveFilterScanCount),
            HnswSelectiveFilterVectorsScanned = Interlocked.Read(ref _snHnswSelectiveFilterVectorsScanned),
            HnswBuildCount = Interlocked.Read(ref _snHnswBuildCount),
            HnswBuildTotalMs = Interlocked.Read(ref _snHnswBuildTotalMs),
            HnswNodesBuilt = Interlocked.Read(ref _snHnswNodesBuilt),
            VectorExactScanCount = Interlocked.Read(ref _snVectorExactScanCount),
            VectorExactVectorsScanned = Interlocked.Read(ref _snVectorExactVectorsScanned),
            VectorRetiredHnswExactScanCount = Interlocked.Read(ref _snVectorRetiredHnswExactScanCount),
            VectorGraphRouteCount = Interlocked.Read(ref _snVectorGraphRouteCount),
            VectorGraphFallbackCount = Interlocked.Read(ref _snVectorGraphFallbackCount),
            VectorGraphWastedTraversalCount = Interlocked.Read(ref _snVectorGraphWastedTraversalCount),
            VectorGraphWastedEvaluations = Interlocked.Read(ref _snVectorGraphWastedEvaluations),
            VectorGraphWastedTotalMs = TimeSpan.FromTicks(Interlocked.Read(ref _snVectorGraphWastedTicks)).TotalMilliseconds,
            VectorGraphBuildSkippedCount = Interlocked.Read(ref _snVectorGraphBuildSkippedCount)
        };
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_ownsMeter) _meter.Dispose();
    }

    private static void InterlockedMax(ref long location, long value)
    {
        long current = Interlocked.Read(ref location);
        while (value > current)
        {
            long prev = Interlocked.CompareExchange(ref location, value, current);
            if (prev == current) break;
            current = prev;
        }
    }

    #endregion
}
