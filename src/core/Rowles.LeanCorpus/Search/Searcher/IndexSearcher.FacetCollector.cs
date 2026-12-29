using Rowles.LeanCorpus.Index.Indexer;

namespace Rowles.LeanCorpus.Search.Searcher;

public sealed partial class IndexSearcher
{
    private sealed class FacetsSideCollector : ISideCollector
    {
        private readonly IFacetRequest[] _facetRequests;
        private readonly FacetsCollector _facetsCollector;
        private readonly NumericFieldAccessor[] _numericAccessors;
        private readonly NumericSegmentAccessor[] _numericSegmentAccessors;
        private readonly NumericRangeExecutionPlan?[] _numericRangePlans;
        private readonly Int64RangeExecutionPlan?[] _int64RangePlans;
        private readonly Dictionary<string, FlatFacetOrdinalPlan> _flatOrdinalPlans = new(StringComparer.Ordinal);
        private readonly Dictionary<Index.Segment.SegmentReader, int> _readerIndexes = new(ReferenceEqualityComparer.Instance);
        private readonly CancellationToken _cancellationToken;

        public FacetsSideCollector(
            string[] facetFields,
            IReadOnlyList<Index.Segment.SegmentReader> readers,
            int maxExactFacetBuckets,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(facetFields);
            var distinctFields = facetFields.Distinct(StringComparer.Ordinal).ToArray();
            _facetRequests = distinctFields.Select(field => (IFacetRequest)new FacetRequest(field)).ToArray();
            _facetsCollector = new FacetsCollector(
                _facetRequests,
                includeEmptyResults: false,
                maxExactBuckets: maxExactFacetBuckets);
            RequireFacetUsage(_facetRequests, readers);
            _numericAccessors = ResolveNumericAccessors(_facetRequests, readers);
            _numericSegmentAccessors = new NumericSegmentAccessor[_facetRequests.Length];
            (_numericRangePlans, _int64RangePlans) = BuildRangePlans(_facetRequests);
            _cancellationToken = cancellationToken;
            InitialiseStringFacetPlans(readers);
        }

        public FacetsSideCollector(
            IReadOnlyList<IFacetRequest> facetRequests,
            IReadOnlyList<Index.Segment.SegmentReader> readers,
            int maxExactFacetBuckets,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(facetRequests);
            _facetRequests = facetRequests.ToArray();
            _facetsCollector = new FacetsCollector(facetRequests, maxExactBuckets: maxExactFacetBuckets);
            RequireFacetUsage(_facetRequests, readers);
            _numericAccessors = ResolveNumericAccessors(_facetRequests, readers);
            _numericSegmentAccessors = new NumericSegmentAccessor[_facetRequests.Length];
            (_numericRangePlans, _int64RangePlans) = BuildRangePlans(_facetRequests);
            _cancellationToken = cancellationToken;
            InitialiseStringFacetPlans(readers);
            RegisterRangeBuckets();
        }

        /// <summary>
        /// Range and date facets read numeric doc values, which Sort or Facet declares; value facets need
        /// Facet.
        /// </summary>
        private static void RequireFacetUsage(IFacetRequest[] requests, IReadOnlyList<Index.Segment.SegmentReader> readers)
        {
            foreach (var request in requests)
            {
                FieldUsage accepted = request is NumericRangeFacetRequest or Int64RangeFacetRequest
                    or DateRangeFacetRequest or DateHistogramFacetRequest
                    ? FieldUsage.Sort | FieldUsage.Facet
                    : FieldUsage.Facet;
                FieldUsageGuard.Require(readers, request.Field, accepted, "facet");
            }
        }

        private void InitialiseStringFacetPlans(IReadOnlyList<Index.Segment.SegmentReader> readers)
        {
            for (int readerIndex = 0; readerIndex < readers.Count; readerIndex++)
                _readerIndexes[readers[readerIndex]] = readerIndex;

            var fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var request in _facetRequests)
            {
                if (request is not (NumericRangeFacetRequest or Int64RangeFacetRequest or DateRangeFacetRequest or DateHistogramFacetRequest))
                    fields.Add(request.Field);
            }

            foreach (string field in fields)
            {
                bool hasColumn = false;
                bool fieldPresent = false;
                string? incompatibleSegment = null;
                foreach (var reader in readers)
                {
                    bool readerHasSorted = reader.GetSortedDocValueTermsView(field) is not null;
                    bool readerHasSortedSet = reader.GetSortedSetDocValueTermsView(field) is not null;
                    hasColumn |= readerHasSorted || readerHasSortedSet;
                    bool readerHasBinary = reader.HasBinaryDocValues(field);
                    bool readerHasField = reader.Info.FieldNames.Contains(field, StringComparer.Ordinal);
                    fieldPresent |= readerHasField;
                    if (!readerHasSorted && !readerHasSortedSet && (readerHasBinary || readerHasField))
                    {
                        incompatibleSegment ??= reader.Info.SegmentId;
                    }
                }

                if (incompatibleSegment is not null)
                    throw new InvalidOperationException(
                        $"Facet field '{field}' requires Sorted or SortedSet DocValues; segment '{incompatibleSegment}' contains an incompatible representation.");
                if (!hasColumn && fieldPresent)
                    throw new InvalidOperationException($"Facet field '{field}' requires Sorted or SortedSet DocValues.");

                // Which columns exist can differ between segments, and between the documents of a merged one. A document
                // is read from the set when it has values there, and otherwise from the single-value column.
                var sourceTerms = new List<IReadOnlyList<string>>(readers.Count);
                var setSources = new int[readers.Count];
                var singleSources = new int[readers.Count];
                for (int i = 0; i < readers.Count; i++)
                {
                    setSources[i] = singleSources[i] = -1;
                    if (readers[i].GetSortedSetDocValueTermsView(field) is { } setTerms)
                    {
                        setSources[i] = sourceTerms.Count;
                        sourceTerms.Add(setTerms);
                        if (!readers[i].HasSingleValuesOutsideSet(field))
                            continue;
                    }

                    if (readers[i].GetSortedDocValueTermsView(field) is { } singleTerms)
                    {
                        singleSources[i] = sourceTerms.Count;
                        sourceTerms.Add(singleTerms);
                    }
                }

                var plan = new FlatFacetOrdinalPlan(OrdinalMap.Build(sourceTerms), setSources, singleSources);
                _flatOrdinalPlans.Add(field, plan);
                for (int i = 0; i < _facetRequests.Length; i++)
                {
                    if (_facetRequests[i] is FacetRequest
                        && string.Equals(_facetRequests[i].Field, field, StringComparison.Ordinal))
                        _facetsCollector.ConfigureOrdinalFlat(i, plan.OrdinalMap);
                }
            }
        }

        private static NumericFieldAccessor[] ResolveNumericAccessors(
            IReadOnlyList<IFacetRequest> requests,
            IReadOnlyList<Index.Segment.SegmentReader> readers)
        {
            var accessors = new NumericFieldAccessor[requests.Count];
            for (int i = 0; i < requests.Count; i++)
            {
                if (requests[i] is NumericRangeFacetRequest
                    or Int64RangeFacetRequest
                    or DateRangeFacetRequest
                    or DateHistogramFacetRequest)
                {
                    accessors[i] = NumericFieldValues.ResolveFieldAccessor(requests[i].Field, readers);
                    bool fieldExists = false;
                    foreach (var reader in readers)
                    {
                        if (reader.HasNumericField(requests[i].Field))
                        {
                            fieldExists = true;
                            break;
                        }
                    }

                    if (fieldExists
                        && requests[i] is Int64RangeFacetRequest or DateRangeFacetRequest or DateHistogramFacetRequest
                        && !accessors[i].IsInt64)
                    {
                        throw new InvalidOperationException(
                            $"Facet field '{requests[i].Field}' requires Int64 DocValues for {requests[i].GetType().Name}.");
                    }
                }
            }

            return accessors;
        }

        private static (NumericRangeExecutionPlan?[] Numeric, Int64RangeExecutionPlan?[] Int64) BuildRangePlans(
            IReadOnlyList<IFacetRequest> requests)
        {
            var numeric = new NumericRangeExecutionPlan?[requests.Count];
            var int64 = new Int64RangeExecutionPlan?[requests.Count];
            for (int i = 0; i < requests.Count; i++)
            {
                switch (requests[i])
                {
                    case NumericRangeFacetRequest request:
                        numeric[i] = new NumericRangeExecutionPlan(request.Ranges);
                        break;
                    case Int64RangeFacetRequest request:
                        int64[i] = new Int64RangeExecutionPlan(request.Ranges);
                        break;
                    case DateRangeFacetRequest request:
                        int64[i] = new Int64RangeExecutionPlan(request.EncodedRanges);
                        break;
                }
            }
            return (numeric, int64);
        }

        private void RegisterRangeBuckets()
        {
            for (int i = 0; i < _facetRequests.Length; i++)
            {
                var request = _facetRequests[i];
                switch (request)
                {
                    case NumericRangeFacetRequest numeric:
                        foreach (var range in numeric.Ranges)
                            _facetsCollector.RegisterBucket(i, range.Label);
                        break;
                    case Int64RangeFacetRequest int64:
                        foreach (var range in int64.Ranges)
                            _facetsCollector.RegisterBucket(i, range.Label);
                        break;
                    case DateRangeFacetRequest date:
                        foreach (var range in date.Ranges)
                            _facetsCollector.RegisterBucket(i, range.Label);
                        break;
                }
            }
        }

        public void Collect(int globalDocId, float score, Index.Segment.SegmentReader reader, int localDocId)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            for (int i = 0; i < _facetRequests.Length; i++)
            {
                var request = _facetRequests[i];
                bool hasValue = request switch
                {
                    HierarchicalFacetRequest hierarchical =>
                        CollectHierarchy(i, hierarchical, globalDocId, reader, localDocId),
                    NumericRangeFacetRequest numeric =>
                        CollectNumericRange(i, numeric, _numericAccessors[i], globalDocId, reader, localDocId),
                    Int64RangeFacetRequest int64 =>
                        CollectInt64Range(i, int64, _numericAccessors[i], globalDocId, reader, localDocId),
                    DateRangeFacetRequest date =>
                        CollectDateRange(i, date, _numericAccessors[i], globalDocId, reader, localDocId),
                    DateHistogramFacetRequest histogram =>
                        CollectDateHistogram(i, histogram, _numericAccessors[i], globalDocId, reader, localDocId),
                    _ => CollectFlat(i, request.Field, globalDocId, reader, localDocId)
                };

                if (!hasValue)
                    _facetsCollector.CollectMissing(i, globalDocId);
            }
        }

        private bool CollectNumericRange(int requestIndex,
            NumericRangeFacetRequest request,
            NumericFieldAccessor accessor,
            int globalDocId,
            Index.Segment.SegmentReader reader,
            int localDocId)
        {
            if (!_numericSegmentAccessors[requestIndex].TryRead(reader, request.Field, localDocId, accessor, out var values))
                return false;

            if (values.IsInt64)
            {
                if (values.Int64Values.Count > 0)
                {
                    foreach (long value in values.Int64Values)
                        CollectNumericRangeValue(requestIndex, request, globalDocId, value);
                }
                else
                {
                    CollectNumericRangeValue(requestIndex, request, globalDocId, values.Int64Value);
                }
            }
            else if (values.DoubleValues.Count > 0)
            {
                foreach (double value in values.DoubleValues)
                    CollectNumericRangeValue(requestIndex, request, globalDocId, value);
            }
            else
            {
                CollectNumericRangeValue(requestIndex, request, globalDocId, values.DoubleValue);
            }

            return true;
        }

        private void CollectNumericRangeValue(int requestIndex,
            NumericRangeFacetRequest request,
            int globalDocId,
            long value)
        {
            int matched = _numericRangePlans[requestIndex]!.Find(value);
            if (matched >= 0)
                _facetsCollector.CollectDocumentValue(requestIndex, globalDocId, request.Ranges[matched].Label);
            else if (!_numericRangePlans[requestIndex]!.IsNonOverlapping)
            {
                int checks = 0;
                foreach (int index in _numericRangePlans[requestIndex]!.FindOverlapping(value))
                {
                    if ((checks++ & 31) == 0)
                        _cancellationToken.ThrowIfCancellationRequested();
                    _facetsCollector.CollectDocumentValue(requestIndex, globalDocId, request.Ranges[index].Label);
                }
            }
        }

        private void CollectNumericRangeValue(int requestIndex,
            NumericRangeFacetRequest request,
            int globalDocId,
            double value)
        {
            int matched = _numericRangePlans[requestIndex]!.Find(value);
            if (matched >= 0)
                _facetsCollector.CollectDocumentValue(requestIndex, globalDocId, request.Ranges[matched].Label);
            else if (!_numericRangePlans[requestIndex]!.IsNonOverlapping)
            {
                int checks = 0;
                foreach (int index in _numericRangePlans[requestIndex]!.FindOverlapping(value))
                {
                    if ((checks++ & 31) == 0)
                        _cancellationToken.ThrowIfCancellationRequested();
                    _facetsCollector.CollectDocumentValue(requestIndex, globalDocId, request.Ranges[index].Label);
                }
            }
        }

        private bool CollectInt64Range(int requestIndex,
            Int64RangeFacetRequest request,
            NumericFieldAccessor accessor,
            int globalDocId,
            Index.Segment.SegmentReader reader,
            int localDocId)
        {
            if (!_numericSegmentAccessors[requestIndex].TryRead(reader, request.Field, localDocId, accessor, out var values))
                return false;

            if (!values.IsInt64)
                throw new InvalidOperationException($"Int64 range facet field '{request.Field}' has an incompatible numeric representation.");

            if (values.Int64Values.Count > 0)
            {
                foreach (long value in values.Int64Values)
                    CollectInt64RangeValue(requestIndex, request, globalDocId, value);
            }
            else
            {
                CollectInt64RangeValue(requestIndex, request, globalDocId, values.Int64Value);
            }

            return true;
        }

        private void CollectInt64RangeValue(int requestIndex,
            Int64RangeFacetRequest request,
            int globalDocId,
            long value)
        {
            int matched = _int64RangePlans[requestIndex]!.Find(value);
            if (matched >= 0)
                _facetsCollector.CollectDocumentValue(requestIndex, globalDocId, request.Ranges[matched].Label);
            else if (!_int64RangePlans[requestIndex]!.IsNonOverlapping)
            {
                int checks = 0;
                foreach (int index in _int64RangePlans[requestIndex]!.FindOverlapping(value))
                {
                    if ((checks++ & 31) == 0)
                        _cancellationToken.ThrowIfCancellationRequested();
                    _facetsCollector.CollectDocumentValue(requestIndex, globalDocId, request.Ranges[index].Label);
                }
            }
        }

        private bool CollectDateRange(int requestIndex,
            DateRangeFacetRequest request,
            NumericFieldAccessor accessor,
            int globalDocId,
            Index.Segment.SegmentReader reader,
            int localDocId)
        {
            if (!_numericSegmentAccessors[requestIndex].TryRead(reader, request.Field, localDocId, accessor, out var values))
                return false;

            if (!values.IsInt64)
                throw new InvalidOperationException($"Date range facet field '{request.Field}' has an incompatible numeric representation.");

            if (values.Int64Values.Count > 0)
            {
                foreach (long value in values.Int64Values)
                    CollectDateRangeValue(requestIndex, request, globalDocId, value);
            }
            else
            {
                CollectDateRangeValue(requestIndex, request, globalDocId, values.Int64Value);
            }

            return true;
        }

        private void CollectDateRangeValue(int requestIndex,
            DateRangeFacetRequest request,
            int globalDocId,
            long value)
        {
            int matched = _int64RangePlans[requestIndex]!.Find(value);
            if (matched >= 0)
                _facetsCollector.CollectDocumentValue(requestIndex, globalDocId, request.Ranges[matched].Label);
            else if (!_int64RangePlans[requestIndex]!.IsNonOverlapping)
            {
                int checks = 0;
                foreach (int index in _int64RangePlans[requestIndex]!.FindOverlapping(value))
                {
                    if ((checks++ & 31) == 0)
                        _cancellationToken.ThrowIfCancellationRequested();
                    _facetsCollector.CollectDocumentValue(requestIndex, globalDocId, request.Ranges[index].Label);
                }
            }
        }

        private bool CollectDateHistogram(int requestIndex,
            DateHistogramFacetRequest request,
            NumericFieldAccessor accessor,
            int globalDocId,
            Index.Segment.SegmentReader reader,
            int localDocId)
        {
            if (!_numericSegmentAccessors[requestIndex].TryRead(reader, request.Field, localDocId, accessor, out var values))
                return false;

            if (!values.IsInt64)
                throw new InvalidOperationException($"Date histogram facet field '{request.Field}' has an incompatible numeric representation.");

            if (values.Int64Values.Count > 0)
            {
                foreach (long value in values.Int64Values)
                    CollectDateHistogramValue(requestIndex, request, globalDocId, value);
            }
            else
            {
                CollectDateHistogramValue(requestIndex, request, globalDocId, values.Int64Value);
            }

            return true;
        }

        private void CollectDateHistogramValue(int requestIndex, DateHistogramFacetRequest request, int globalDocId, long value)
        {
            var (start, end) = request.Interval.GetBucket(value);
            _facetsCollector.CollectDateHistogramBucket(requestIndex, globalDocId, start, end);
        }

        private bool CollectFlat(
            int requestIndex,
            string facetField,
            int globalDocId,
            Index.Segment.SegmentReader reader,
            int localDocId)
        {
            var plan = _flatOrdinalPlans[facetField];
            int readerIndex = _readerIndexes[reader];
            int setSource = plan.SetSources[readerIndex];
            int singleSource = plan.SingleSources[readerIndex];
            bool hasValue = false;
            if (setSource >= 0)
            {
                // Under the segment query pin the ordinals are read in place; otherwise the
                // copying facade read is used.
                if (reader.TryGetPinnedSortedSetDocOrdinals(facetField, localDocId, out var pinnedOrdinals, out bool pinned))
                {
                    int lastOrdinal = -1;
                    foreach (int localOrdinal in pinnedOrdinals)
                    {
                        int globalOrdinal = plan.OrdinalMap.GetGlobalOrdinal(setSource, localOrdinal);
                        if (globalOrdinal != lastOrdinal)
                        {
                            _facetsCollector.CollectFlatDocumentOrdinal(requestIndex, globalOrdinal);
                            lastOrdinal = globalOrdinal;
                            hasValue = true;
                        }
                    }
                }
                else if (!pinned && reader.TryGetSortedSetDocOrdinals(facetField, localDocId, out var setOrdinals))
                {
                    int lastOrdinal = -1;
                    foreach (int localOrdinal in setOrdinals)
                    {
                        int globalOrdinal = plan.OrdinalMap.GetGlobalOrdinal(setSource, localOrdinal);
                        if (globalOrdinal != lastOrdinal)
                        {
                            _facetsCollector.CollectFlatDocumentOrdinal(requestIndex, globalOrdinal);
                            lastOrdinal = globalOrdinal;
                            hasValue = true;
                        }
                    }
                }
            }

            if (!hasValue && singleSource >= 0 && reader.TryGetSortedDocOrdinal(facetField, localDocId, out int singleOrdinal))
            {
                int globalOrdinal = plan.OrdinalMap.GetGlobalOrdinal(singleSource, singleOrdinal);
                _facetsCollector.CollectFlatDocumentOrdinal(requestIndex, globalOrdinal);
                hasValue = true;
            }
            return hasValue;
        }

        private bool CollectHierarchy(
            int requestIndex,
            HierarchicalFacetRequest request,
            int globalDocId,
            Index.Segment.SegmentReader reader,
            int localDocId)
        {
            bool hasHierarchyValue = false;
            if (reader.TryGetSortedSetView(request.Field, localDocId, out var setValues))
            {
                foreach (var value in setValues)
                {
                    if (value is null)
                        continue;

                    hasHierarchyValue |= CollectHierarchyValue(requestIndex, request, globalDocId, value);
                }
            }
            else if (reader.TryGetSortedDocValue(request.Field, localDocId, out string value))
            {
                hasHierarchyValue = CollectHierarchyValue(requestIndex, request, globalDocId, value);
            }
            return hasHierarchyValue;
        }

        private bool CollectHierarchyValue(
            int requestIndex,
            HierarchicalFacetRequest request,
            int globalDocId,
            string encodedValue)
        {
            if (!FacetPathEncoder.IsEncodedPath(encodedValue))
                return false;

            if (FacetPathEncoder.TryGetImmediateChild(encodedValue, request.ParentPath, out string? child))
                _facetsCollector.CollectDocumentValue(requestIndex, globalDocId, child!);

            return true;
        }

        public IReadOnlyList<FacetResult> GetResults() => GetResults(_cancellationToken);

        public IReadOnlyList<FacetResult> GetResults(CancellationToken cancellationToken)
            => _facetsCollector.GetResults(cancellationToken);

        /// <summary>Where each segment's columns are in the ordinal map, or -1 when a column is not read.</summary>
        private sealed record FlatFacetOrdinalPlan(OrdinalMap OrdinalMap, int[] SetSources, int[] SingleSources);
    }
}
