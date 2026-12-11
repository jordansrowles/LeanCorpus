using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;

namespace Rowles.LeanCorpus.Search.Aggregations;

/// <summary>
/// Computes numeric aggregations over matching documents using numeric doc values.
/// Operates per-segment for cache-friendliness.
/// </summary>

public static class NumericAggregator
{
    /// <summary>Maximum number of histogram buckets. Prevents OOM from malicious or misconfigured requests.</summary>
    internal const int MaxBucketCount = 100_000;

    /// <summary>Creates request-local streaming aggregation state for one exhaustive search traversal.</summary>
    internal static NumericAggregationCollector CreateCollector(
        AggregationRequest[] requests,
        IReadOnlyList<Index.Segment.SegmentReader> readers)
        => new(requests, readers);

    /// <summary>
    /// Computes all requested aggregations over the given matching document IDs.
    /// </summary>
    /// <param name="matchingDocs">Global document IDs that matched the query.</param>
    /// <param name="requests">Aggregation requests to compute.</param>
    /// <param name="readers">Segment readers.</param>
    /// <param name="docBases">Per-segment document base offsets.</param>
    /// <param name="totalDocCount">Total number of documents across all segments.</param>
    public static AggregationResult[] Aggregate(
        ReadOnlySpan<int> matchingDocs,
        AggregationRequest[] requests,
        IReadOnlyList<Index.Segment.SegmentReader> readers,
        int[] docBases,
        int totalDocCount)
    {
        RequireUsage(requests, readers);
        return AggregateCore(matchingDocs, requests, readers, docBases, totalDocCount);
    }

    /// <summary>
    /// Computes all requested aggregations directly from search result documents.
    /// Avoids the intermediate <see cref="HashSet{T}"/> and <c>int[]</c> allocation
    /// that the <c>ReadOnlySpan&lt;int&gt;</c> overload requires callers to build.
    /// </summary>
    /// <param name="matchingDocs">ScoreDocs from the search — doc IDs are extracted in-place.</param>
    /// <param name="requests">Aggregation requests to compute.</param>
    /// <param name="readers">Segment readers.</param>
    /// <param name="docBases">Per-segment document base offsets.</param>
    /// <param name="totalDocCount">Total number of documents across all segments.</param>
    public static AggregationResult[] Aggregate(
        ReadOnlySpan<ScoreDoc> matchingDocs,
        AggregationRequest[] requests,
        IReadOnlyList<Index.Segment.SegmentReader> readers,
        int[] docBases,
        int totalDocCount)
    {
        RequireUsage(requests, readers);
        // Extract doc IDs onto the stack for the shared implementation.
        Span<int> docIds = stackalloc int[Math.Min(matchingDocs.Length, 4096)];
        if (matchingDocs.Length > docIds.Length)
        {
            // Fall back to heap allocation only for very large result sets.
            var rented = System.Buffers.ArrayPool<int>.Shared.Rent(matchingDocs.Length);
            var heapSpan = rented.AsSpan(0, matchingDocs.Length);
            ExtractDocIds(matchingDocs, heapSpan);
            var result = AggregateCore(heapSpan, requests, readers, docBases, totalDocCount);
            System.Buffers.ArrayPool<int>.Shared.Return(rented);
            return result;
        }

        ExtractDocIds(matchingDocs, docIds);
        return AggregateCore(docIds, requests, readers, docBases, totalDocCount);
    }

    /// <summary>
    /// Refuses a field written without Sort or Facet before any value is read, as the streaming
    /// collector does (ADR060). Without either usage a multi-valued numeric field has no sorted-numeric
    /// doc values, and the scalar fallback would silently keep only one value per document.
    /// </summary>
    private static void RequireUsage(AggregationRequest[] requests, IReadOnlyList<Index.Segment.SegmentReader> readers)
    {
        if (requests is null || readers is null)
            return;
        foreach (AggregationRequest request in requests)
        {
            if (request is not null)
                FieldUsageGuard.Require(readers, request.Field, FieldUsage.Sort | FieldUsage.Facet, "aggregate");
        }
    }

    private static void ExtractDocIds(ReadOnlySpan<ScoreDoc> scoreDocs, Span<int> docIds)
    {
        for (int i = 0; i < scoreDocs.Length; i++)
            docIds[i] = scoreDocs[i].DocId;
    }

    private static AggregationResult[] AggregateCore(
        ReadOnlySpan<int> matchingDocs,
        AggregationRequest[] requests,
        IReadOnlyList<Index.Segment.SegmentReader> readers,
        int[] docBases,
        int totalDocCount)
    {
        var states = new INumericAggregationState[requests.Length];

        // Pre-compute segment boundaries for O(1) reader resolution.
        // Each entry: (maxGlobalDocId, readerIdx, docBase).
        // The last segment has max = int.MaxValue as a sentinel.
        var segments = new (int MaxGlobal, int ReaderIdx, int DocBase)[docBases.Length];
        for (int s = 0; s < docBases.Length; s++)
        {
            int maxGlobal = s + 1 < docBases.Length ? docBases[s + 1] - 1 : int.MaxValue;
            segments[s] = (maxGlobal, s, docBases[s]);
        }

        // Resolve storage representation and create each aggregation state once. Requests on the
        // same field share one accessor plan, as the streaming collector does.
        var fieldIndexByName = new Dictionary<string, int>(StringComparer.Ordinal);
        var fieldNames = new List<string>();
        var fieldAccessors = new List<NumericFieldAccessor>();
        var requestField = new int[requests.Length];
        for (int r = 0; r < requests.Length; r++)
        {
            ArgumentNullException.ThrowIfNull(requests[r]);
            requests[r].Validate();
            if (!fieldIndexByName.TryGetValue(requests[r].Field, out int fieldIndex))
            {
                fieldIndex = fieldNames.Count;
                fieldAccessors.Add(NumericFieldValues.ResolveFieldAccessor(requests[r].Field, readers));
                fieldNames.Add(requests[r].Field);
                fieldIndexByName.Add(requests[r].Field, fieldIndex);
            }
            requestField[r] = fieldIndex;
            states[r] = NumericAggregationStateFactory.Create(requests[r]);
        }

        // Traverse matching documents once, in their given order. Every state receives the same
        // representation-aware values without owning document traversal. Matching documents may
        // interleave segments, so each visited (segment, field) pair keeps its own resolution and
        // the representation check runs once per pair. Scratch exists only for segments that hold
        // a matching document, so empty and sparse hit lists over many segments allocate little.
        if (matchingDocs.Length > 0)
        {
            int fieldCount = fieldNames.Count;
            var segmentAccessors = new Dictionary<int, NumericSegmentAccessor[]>();
            var values = new NumericDocumentValues[fieldCount];
            var hasValue = new bool[fieldCount];
            foreach (int globalDocId in matchingDocs)
            {
                var (readerIdx, localDocId) = ResolveDoc(globalDocId, segments);
                var reader = readers[readerIdx];
                if (!segmentAccessors.TryGetValue(readerIdx, out var row))
                {
                    row = new NumericSegmentAccessor[fieldCount];
                    segmentAccessors.Add(readerIdx, row);
                }

                for (int f = 0; f < fieldCount; f++)
                    hasValue[f] = row[f].TryRead(reader, fieldNames[f], localDocId, fieldAccessors[f], out values[f]);
                for (int r = 0; r < requests.Length; r++)
                {
                    int f = requestField[r];
                    if (hasValue[f])
                        states[r].Collect(values[f]);
                }
            }
        }

        var results = new AggregationResult[states.Length];
        for (int r = 0; r < states.Length; r++)
            results[r] = states[r].Finish();
        return results;
    }

    private static (int ReaderIdx, int LocalDocId) ResolveDoc(
        int globalDocId, (int MaxGlobal, int ReaderIdx, int DocBase)[] segments)
    {
        // Linear scan over segments (typically 1-4). The sentinel on the last
        // segment guarantees a match.
        for (int s = 0; s < segments.Length; s++)
        {
            if (globalDocId <= segments[s].MaxGlobal)
                return (segments[s].ReaderIdx, globalDocId - segments[s].DocBase);
        }
        return (0, globalDocId);
    }

}

/// <summary>Consumes matching documents directly from search execution without retaining their IDs.</summary>
internal sealed class NumericAggregationCollector
{
    private readonly string[] _fields;
    private readonly NumericFieldAccessor[] _accessors;
    private readonly int[][] _requestIndexes;
    private readonly NumericSegmentAccessor[] _segmentAccessors;
    private readonly INumericAggregationState[] _states;

    public NumericAggregationCollector(
        AggregationRequest[] requests,
        IReadOnlyList<Index.Segment.SegmentReader> readers)
    {
        ArgumentNullException.ThrowIfNull(requests);
        _states = new INumericAggregationState[requests.Length];
        // One plan per distinct field, in first-request order.
        var fieldPlans = new Dictionary<string, (NumericFieldAccessor Accessor, List<int> RequestIndexes)>(StringComparer.Ordinal);
        var fieldOrder = new List<string>();
        for (int i = 0; i < requests.Length; i++)
        {
            ArgumentNullException.ThrowIfNull(requests[i]);
            requests[i].Validate();
            _states[i] = NumericAggregationStateFactory.Create(requests[i]);
            if (!fieldPlans.TryGetValue(requests[i].Field, out var plan))
            {
                plan = (NumericFieldValues.ResolveFieldAccessor(requests[i].Field, readers), []);
                fieldPlans.Add(requests[i].Field, plan);
                fieldOrder.Add(requests[i].Field);
            }
            plan.RequestIndexes.Add(i);
        }

        _fields = fieldOrder.ToArray();
        _accessors = new NumericFieldAccessor[_fields.Length];
        _requestIndexes = new int[_fields.Length][];
        _segmentAccessors = new NumericSegmentAccessor[_fields.Length];
        for (int f = 0; f < _fields.Length; f++)
        {
            var plan = fieldPlans[_fields[f]];
            _accessors[f] = plan.Accessor;
            _requestIndexes[f] = plan.RequestIndexes.ToArray();
        }
    }

    public void Collect(Index.Segment.SegmentReader reader, int localDocId)
    {
        for (int f = 0; f < _fields.Length; f++)
        {
            if (!_segmentAccessors[f].TryRead(reader, _fields[f], localDocId, _accessors[f], out var values))
                continue;

            foreach (int requestIndex in _requestIndexes[f])
                _states[requestIndex].Collect(values);
        }
    }

    public AggregationResult[] Finish(CancellationToken cancellationToken = default)
    {
        var results = new AggregationResult[_states.Length];
        for (int i = 0; i < _states.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results[i] = _states[i].Finish(cancellationToken);
        }
        return results;
    }
}
