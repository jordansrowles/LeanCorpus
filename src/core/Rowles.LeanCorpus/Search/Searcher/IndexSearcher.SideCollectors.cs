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
}
