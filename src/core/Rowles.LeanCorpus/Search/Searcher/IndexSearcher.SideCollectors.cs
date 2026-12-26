namespace Rowles.LeanCorpus.Search.Searcher;

public sealed partial class IndexSearcher
{
    private sealed class AggregationSideCollector : ISideCollector
    {
        private readonly NumericAggregationCollector _collector;

        private readonly CancellationToken _cancellationToken;

        public AggregationSideCollector(
            AggregationRequest[] requests,
            IReadOnlyList<Index.Segment.SegmentReader> readers,
            CancellationToken cancellationToken = default)
        {
            _collector = NumericAggregator.CreateCollector(requests, readers);
            _cancellationToken = cancellationToken;
        }

        public void Collect(int globalDocId, float score, Index.Segment.SegmentReader reader, int localDocId)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            _collector.Collect(reader, localDocId);
        }

        public AggregationResult[] GetResults() => _collector.Finish(_cancellationToken);
    }

    private sealed class HeterogeneousAggregationSideCollector : ISideCollector
    {
        private readonly NumericAggregationCollector? _numericCollector;
        private readonly int[] _numericResultIndexes;
        private readonly ISpatialAggregationState[] _spatialStates;
        private readonly SpatialDocumentValues _spatialDocument = new();
        private readonly int[] _spatialResultIndexes;
        private readonly int _resultCount;
        private readonly CancellationToken _cancellationToken;

        internal HeterogeneousAggregationSideCollector(
            IReadOnlyList<ISearchAggregationRequest> requests,
            IReadOnlyList<Index.Segment.SegmentReader> readers,
            CancellationToken cancellationToken)
        {
            _cancellationToken = cancellationToken;
            _resultCount = requests.Count;
            var names = new HashSet<string>(StringComparer.Ordinal);
            var numericRequests = new List<AggregationRequest>();
            var numericIndexes = new List<int>();
            var spatialStates = new List<ISpatialAggregationState>();
            var spatialIndexes = new List<int>();
            var validatedFields = new HashSet<(string Field, bool AllowShapes)>();

            for (int i = 0; i < requests.Count; i++)
            {
                ISearchAggregationRequest request = requests[i]
                    ?? throw new ArgumentException("Aggregation requests must not contain null values.", nameof(requests));
                string name = SpatialAggregationRequestValidation.ValidateName(request.Name, nameof(requests));
                FieldNameValidator.Validate(request.Field, nameof(requests));
                if (!names.Add(name))
                    throw new ArgumentException($"Aggregation name '{name}' is repeated.", nameof(requests));

                switch (request)
                {
                    case AggregationRequest numeric:
                        numeric.Validate();
                        numericRequests.Add(numeric);
                        numericIndexes.Add(i);
                        break;
                    case GeoDistanceAggregationRequest distance:
                        ValidateField(distance.Field, allowShapes: false);
                        spatialStates.Add(new GeoDistanceAggregationState(distance));
                        spatialIndexes.Add(i);
                        break;
                    case GeoCentroidAggregationRequest centroid:
                        ValidateField(centroid.Field, allowShapes: true);
                        spatialStates.Add(new GeoCentroidAggregationState(centroid));
                        spatialIndexes.Add(i);
                        break;
                    case GeoBoundsAggregationRequest bounds:
                        ValidateField(bounds.Field, allowShapes: true);
                        spatialStates.Add(new GeoBoundsAggregationState(bounds));
                        spatialIndexes.Add(i);
                        break;
                    default:
                        throw new ArgumentException(
                            $"Aggregation request type '{request.GetType().FullName}' is not supported by this searcher.",
                            nameof(requests));
                }
            }

            _numericCollector = numericRequests.Count == 0
                ? null
                : NumericAggregator.CreateCollector(numericRequests.ToArray(), readers);
            _numericResultIndexes = numericIndexes.ToArray();
            _spatialStates = spatialStates.ToArray();
            _spatialResultIndexes = spatialIndexes.ToArray();

            void ValidateField(string field, bool allowShapes)
            {
                if (validatedFields.Add((field, allowShapes)))
                    SpatialAggregationValidation.ValidateGeoField(field, readers, allowShapes);
            }
        }

        public void Collect(int globalDocId, float score, Index.Segment.SegmentReader reader, int localDocId)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            _numericCollector?.Collect(reader, localDocId);
            if (_spatialStates.Length == 0)
                return;

            // Every spatial state reads the document through one shared, decode-once view.
            _spatialDocument.MoveTo(reader, localDocId);
            for (int i = 0; i < _spatialStates.Length; i++)
                _spatialStates[i].Collect(_spatialDocument);
        }

        internal IReadOnlyList<ISearchAggregationResult> GetResults(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ISearchAggregationResult[] results = new ISearchAggregationResult[_resultCount];
            if (_numericCollector is not null)
            {
                AggregationResult[] numericResults = _numericCollector.Finish(cancellationToken);
                for (int i = 0; i < numericResults.Length; i++)
                    results[_numericResultIndexes[i]] = numericResults[i];
            }

            for (int i = 0; i < _spatialStates.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                results[_spatialResultIndexes[i]] = _spatialStates[i].Finish();
            }
            return Array.AsReadOnly(results);
        }
    }

    private sealed class ExcludingSideCollector(ISideCollector? inner, int excludedGlobalDocId) : ISideCollector
    {
        public bool SourceMatched { get; private set; }

        public void Collect(int globalDocId, float score, Index.Segment.SegmentReader reader, int localDocId)
        {
            if (globalDocId == excludedGlobalDocId)
                SourceMatched = true;
            else
                inner?.Collect(globalDocId, score, reader, localDocId);
        }
    }

    private sealed class CollapseSideCollector : ISideCollector
    {
        private readonly CollapseField _collapse;
        private readonly int _topN;
        private readonly Dictionary<string, ScoreDoc> _bestPerGroup = new(StringComparer.Ordinal);
        private ScoreDoc? _bestWithoutValue;

        public CollapseSideCollector(CollapseField collapse, int topN)
        {
            _collapse = collapse;
            _topN = topN;
        }

        public void Collect(int globalDocId, float score, Index.Segment.SegmentReader reader, int localDocId)
        {
            string? groupValue = ResolveCollapseValue(reader, _collapse.FieldName, localDocId);
            ScoreDoc? existing = groupValue is null ? _bestWithoutValue : _bestPerGroup.TryGetValue(groupValue, out var best) ? best : null;
            bool replace = existing is not { } current
                || (_collapse.Mode == CollapseMode.TopScore ? score > current.Score : score < current.Score);
            if (!replace)
                return;

            if (groupValue is null)
                _bestWithoutValue = new ScoreDoc(globalDocId, score);
            else
                _bestPerGroup[groupValue] = new ScoreDoc(globalDocId, score);
        }

        public TopDocs ToTopDocs()
        {
            ScoreDoc[] groups = _bestWithoutValue is { } withoutValue ? [.. _bestPerGroup.Values, withoutValue] : [.. _bestPerGroup.Values];
            return new TopDocs(groups.Length, [.. groups.OrderByDescending(static hit => hit.Score).ThenBy(static hit => hit.DocId).Take(_topN)]);
        }
    }

    private sealed class DrillSidewaysSideCollector : ISideCollector
    {
        private readonly IFacetRequest[] _requests;
        private readonly SelectionGroup[] _selectionGroups;
        private readonly FacetsSideCollector? _allMatching;
        private readonly List<int> _unselectedIndexes = [];
        private readonly Dictionary<string, (FacetsSideCollector Collector, List<int> Indexes)> _selected = new(StringComparer.Ordinal);
        private readonly CancellationToken _cancellationToken;

        public DrillSidewaysSideCollector(DrillDownQuery query, IReadOnlyList<IFacetRequest> requests,
            IReadOnlyList<Index.Segment.SegmentReader> readers, int maxExactFacetBuckets,
            CancellationToken cancellationToken)
        {
            _requests = requests.ToArray();
            _cancellationToken = cancellationToken;
            _selectionGroups = query.Selections
                .GroupBy(static selection => selection.Field, StringComparer.Ordinal)
                .Select(static group => new SelectionGroup(
                    group.Key,
                    group.Select(static selection => selection.IndexedValue)))
                .ToArray();
            var selectedFields = _selectionGroups
                .Select(static group => group.Field)
                .ToHashSet(StringComparer.Ordinal);
            var unselected = new List<IFacetRequest>();
            for (int i = 0; i < _requests.Length; i++)
            {
                if (!selectedFields.Contains(_requests[i].Field))
                {
                    unselected.Add(_requests[i]);
                    _unselectedIndexes.Add(i);
                }
            }
            _allMatching = unselected.Count == 0 ? null : new FacetsSideCollector(unselected, readers, maxExactFacetBuckets, cancellationToken);
            foreach (var field in selectedFields)
            {
                var indexes = new List<int>();
                var grouped = new List<IFacetRequest>();
                for (int i = 0; i < _requests.Length; i++)
                    if (_requests[i].Field == field) { indexes.Add(i); grouped.Add(_requests[i]); }
                    _selected.Add(field, (new FacetsSideCollector(grouped, readers, maxExactFacetBuckets, cancellationToken), indexes));
            }
        }

        public void Collect(int globalDocId, float score, Index.Segment.SegmentReader reader, int localDocId)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            string? failed = null;
            int failures = 0;
            foreach (var group in _selectionGroups)
            {
                if (group.Matches(reader, localDocId)) continue;
                failed = group.Field;
                failures++;
            }

            if (failures == 0)
            {
                _allMatching?.Collect(globalDocId, score, reader, localDocId);
            }

            foreach (var (field, entry) in _selected)
            {
                if (failures == 0 || (failures == 1 && field == failed))
                    entry.Collector.Collect(globalDocId, score, reader, localDocId);
            }
        }

        private sealed class SelectionGroup(string field, IEnumerable<string> indexedValues)
        {
            private readonly HashSet<string> _indexedValues = indexedValues.ToHashSet(StringComparer.Ordinal);

            public string Field { get; } = field;

            public bool Matches(Index.Segment.SegmentReader reader, int localDocId)
            {
                if (reader.TryGetSortedSetDocValues(Field, localDocId, out var values))
                {
                    foreach (var value in values)
                    {
                        if (_indexedValues.Contains(value))
                            return true;
                    }
                    return false;
                }

                return reader.TryGetSortedDocValue(Field, localDocId, out var sortedValue)
                    && _indexedValues.Contains(sortedValue);
            }
        }

        public IReadOnlyList<FacetResult> GetFacets()
        {
            var results = new FacetResult[_requests.Length];
            if (_allMatching is not null)
            {
                var regular = _allMatching.GetResults(_cancellationToken);
                for (int i = 0; i < _unselectedIndexes.Count; i++)
                    results[_unselectedIndexes[i]] = regular[i];
            }
            foreach (var entry in _selected.Values)
            {
                var sideways = entry.Collector.GetResults(_cancellationToken);
                for (int i = 0; i < entry.Indexes.Count; i++)
                    results[entry.Indexes[i]] = sideways[i];
            }
            return results;
        }
    }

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
            _numericAccessors = ResolveNumericAccessors(_facetRequests, readers);
            _numericSegmentAccessors = new NumericSegmentAccessor[_facetRequests.Length];
            (_numericRangePlans, _int64RangePlans) = BuildRangePlans(_facetRequests);
            _cancellationToken = cancellationToken;
            InitialiseStringFacetPlans(readers);
            RegisterRangeBuckets();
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
                if (values.Int64Values is not null)
                {
                    foreach (long value in values.Int64Values)
                        CollectNumericRangeValue(requestIndex, request, globalDocId, value);
                }
                else
                {
                    CollectNumericRangeValue(requestIndex, request, globalDocId, values.Int64Value);
                }
            }
            else if (values.DoubleValues is not null)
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

            if (values.Int64Values is not null)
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

            if (values.Int64Values is not null)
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

            if (values.Int64Values is not null)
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
            if (reader.TryGetSortedSetDocValues(request.Field, localDocId, out var setValues))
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
