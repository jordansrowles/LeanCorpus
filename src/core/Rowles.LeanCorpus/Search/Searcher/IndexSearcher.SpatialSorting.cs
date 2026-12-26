using Rowles.LeanCorpus.Search.Searcher.Internal;

namespace Rowles.LeanCorpus.Search.Searcher;

public sealed partial class IndexSearcher
{
    private bool TrySearchBestFirstSpatial(
        Query query,
        int topN,
        SortField sort,
        SearchExecutionBudget budget,
        out TopDocs result)
    {
        result = TopDocs.Empty;
        if (query is not (MatchAllDocsQuery or ConstantScoreQuery)
            || sort.Type is not (SortFieldType.GeoDistance or SortFieldType.XYDistance)
            || (sort.Type == SortFieldType.GeoDistance && sort.GeoOrigin is null)
            || (sort.Type == SortFieldType.XYDistance && sort.XYOrigin is null))
            return false;

        var globalTopN = new SortedSet<SpatialDistanceCandidate>(SpatialDistanceCandidateComparer.Instance);
        ConstantScoreQuery? constantScoreQuery = query as ConstantScoreQuery;
        int totalHits = 0;
        int peakCandidateCount = 0;
        if (budget.Checkpoint(SearchExecutionCheckpoint.BeforePrecompute))
        {
            result = budget.EmptyPartialResult();
            return true;
        }

        Dictionary<(string Field, string Term), int>? globalDFs = constantScoreQuery is null
            ? EmptyGlobalDFs
            : PrecomputeWithResourceChecks(
                constantScoreQuery.Inner,
                budget.Options,
                budget.Stopwatch,
                budget.DeadlineTicks);
        if (globalDFs is null || budget.Checkpoint(SearchExecutionCheckpoint.AfterPrecompute))
        {
            result = budget.EmptyPartialResult();
            return true;
        }

        bool partial = false;
        foreach (SegmentReader reader in _readers)
        {
            if (budget.Checkpoint(SearchExecutionCheckpoint.BeforeSegment))
            {
                partial = true;
                break;
            }

            Util.RoaringBitmap? filterBitmap = null;
            int segmentMatchCount;
            if (constantScoreQuery is null)
            {
                segmentMatchCount = reader.Info.LiveDocCount;
            }
            else
            {
                if (budget.Checkpoint(SearchExecutionCheckpoint.BeforeFilterBitmap))
                {
                    partial = true;
                    break;
                }
                filterBitmap = ExecuteFilterToBitmap(constantScoreQuery.Inner, reader, globalDFs);
                segmentMatchCount = filterBitmap.Cardinality;
                totalHits += segmentMatchCount;
                if (budget.Checkpoint(SearchExecutionCheckpoint.AfterFilterBitmap))
                {
                    partial = true;
                    break;
                }
            }

            if (constantScoreQuery is null)
                totalHits += segmentMatchCount;

            int capacity = Math.Min(topN, segmentMatchCount);
            if (capacity == 0)
            {
                if (budget.Checkpoint(SearchExecutionCheckpoint.AfterSegment))
                {
                    partial = true;
                    break;
                }
                continue;
            }

            float score = constantScoreQuery is null
                ? ((MatchAllDocsQuery)query).Boost
                : constantScoreQuery.ConstantScore * constantScoreQuery.Boost;

            // Points are read where they are only while the segment is held.
            using var segmentLease = reader.AcquireQueryLease();
            var collector = new SpatialNearestCollector(
                this,
                reader,
                sort,
                capacity,
                score,
                constantScoreQuery?.Field,
                filterBitmap,
                budget);
            SpatialFieldKind expectedKind = sort.Type == SortFieldType.GeoDistance
                ? SpatialFieldKind.GeoPoint
                : SpatialFieldKind.XYPoint;
            bool compatiblePackedField = SpatialPointFieldCompatibility.TryGetCompatiblePackedField(
                reader, sort.FieldName, expectedKind, out PackedBkdFieldMetadata metadata);

            if (compatiblePackedField)
            {
                if (budget.Checkpoint(SearchExecutionCheckpoint.BeforeSpatialTraversal))
                {
                    partial = true;
                    break;
                }
                reader.TraversePackedBkdBestFirst(sort.FieldName, ref collector, out _);
                if (!collector.ShouldStop)
                {
                    if (collector.Count < capacity)
                        collector.CollectAllDocuments(includeMissing: true);
                    else
                        collector.CollectLegacyGeoDocuments(metadata);
                }
            }
            else
            {
                collector.CollectAllDocuments(includeMissing: true);
            }

            collector.MergeInto(globalTopN, topN);
            peakCandidateCount = Math.Max(peakCandidateCount, Math.Max(collector.PeakCandidateCount, globalTopN.Count));
            RecordSortedSearchPeakCandidateCountForTesting(peakCandidateCount);
            if (collector.ShouldStop || budget.Checkpoint(SearchExecutionCheckpoint.AfterSegment))
            {
                partial = true;
                break;
            }
        }

        var sorted = new ScoreDoc[globalTopN.Count];
        int resultIndex = 0;
        foreach (SpatialDistanceCandidate candidate in globalTopN)
            sorted[resultIndex++] = new ScoreDoc(candidate.GlobalDocId, candidate.Score);
        partial |= budget.IsStopped;
        result = new TopDocs(totalHits, sorted, isPartial: partial);
        return true;
    }

    private CursorSortValue ResolveSpatialDistance(int globalDocId, SortField sort)
        => TryResolveSpatialDistance(globalDocId, sort, out double distance)
            ? CursorSortValue.FromNumeric(sort.Type, distance)
            : CursorSortValue.FromNumeric(sort.Type, 0, isMissing: true);

    private SortValue ResolveSpatialSortValue(int globalDocId, SortField sort)
        => TryResolveSpatialDistance(globalDocId, sort, out double distance)
            ? SortValue.FromNumeric(distance)
            : SortValue.FromNumeric(0, isMissing: true);

    private bool TryResolveSpatialDistance(int globalDocId, SortField sort, out double distance)
    {
        distance = 0;
        int readerOrdinal = FindReaderOrdinal(globalDocId);
        if (readerOrdinal < 0)
            return false;

        SegmentReader reader = _readers[readerOrdinal];
        int localDocId = globalDocId - _docBases[readerOrdinal];
        SpatialPointFieldResolution resolution = SpatialPointFieldCompatibility.Resolve(reader, sort.FieldName);
        if (sort.Type == SortFieldType.XYDistance)
        {
            XYPoint centre = sort.XYOrigin
                ?? throw new InvalidOperationException("A Cartesian distance sort has no origin.");
            if (resolution != SpatialPointFieldResolution.XYPoint
                || !TryFindNearestXYPoint(reader, sort.FieldName, localDocId, centre, out double squared))
                return false;

            distance = Math.Sqrt(squared);
            return true;
        }

        if (resolution is not (SpatialPointFieldResolution.GeoPoint or SpatialPointFieldResolution.LegacyGeo))
            return false;

        GeoPoint origin = sort.GeoOrigin
            ?? throw new InvalidOperationException("A geographic distance sort has no origin.");
        if (resolution == SpatialPointFieldResolution.GeoPoint
            && TryFindNearestGeoPoint(reader, sort, localDocId, origin, out distance))
            return true;

        if (reader.TryGetNumericValue(sort.FieldName + "_lat", localDocId, out double legacyLatitude)
            && reader.TryGetNumericValue(sort.FieldName + "_lon", localDocId, out double legacyLongitude))
        {
            distance = GeoEncodingUtils.HaversineDistance(
                origin.Latitude, origin.Longitude, legacyLatitude, legacyLongitude);
            return true;
        }

        distance = 0;
        return false;
    }

    private static bool TryFindNearestGeoPoint(
        SegmentReader reader, SortField sort, int documentId, GeoPoint origin, out double nearest)
    {
        nearest = double.PositiveInfinity;
        Span<byte> buffer = stackalloc byte[GeoPointDocValues.ValueLength];
        foreach (ReadOnlySpan<byte> value in new PointValues(reader, sort.GeoPointValuesField, documentId, buffer))
        {
            if (!GeoPointDocValues.TryDecode(value, out double latitude, out double longitude))
                throw new InvalidDataException($"Geo point DocValues for field '{sort.FieldName}' are malformed.");
            double candidate = GeoEncodingUtils.HaversineDistance(origin.Latitude, origin.Longitude, latitude, longitude);
            if (candidate < nearest)
                nearest = candidate;
        }

        return double.IsFinite(nearest);
    }

    /// <summary>Finds the squared distance from <paramref name="origin"/> to the nearest point of a document.</summary>
    private static bool TryFindNearestXYPoint(
        SegmentReader reader, string field, int documentId, XYPoint origin, out double nearestSquared)
    {
        nearestSquared = double.PositiveInfinity;
        Span<byte> buffer = stackalloc byte[2 * PackedBkdConfig.FixedBytesPerDimension];
        foreach (ReadOnlySpan<byte> value in new PointValues(reader, field, documentId, buffer))
        {
            if (value.Length != 2 * PackedBkdConfig.FixedBytesPerDimension)
                throw new InvalidDataException($"XY point DocValues for field '{field}' are malformed.");
            double dx = (double)XYEncodingUtils.Decode(value) - origin.X;
            double dy = (double)XYEncodingUtils.Decode(value[PackedBkdConfig.FixedBytesPerDimension..]) - origin.Y;
            double squared = dx * dx + dy * dy;
            if (squared < nearestSquared)
                nearestSquared = squared;
        }

        return double.IsFinite(nearestSquared);
    }

    /// <summary>
    /// The packed points of one document, read one at a time into a buffer while the calling thread holds the
    /// segment, and copied otherwise.
    /// </summary>
    private ref struct PointValues
    {
        private readonly BinaryDocValuesColumn? _column;
        private readonly IReadOnlyList<byte[]> _copies;
        private readonly Span<byte> _buffer;
        private readonly int _first;
        private readonly int _count;
        private int _index;

        public PointValues(SegmentReader reader, string field, int documentId, Span<byte> buffer)
        {
            _buffer = buffer;
            _copies = [];
            _index = -1;
            if (reader.TryGetBinaryDocValuesColumnIfPinned(field, out _column, out bool pinned))
                _count = _column!.GetValueRange(documentId, out _first);
            else if (!pinned && reader.TryGetBinaryDocValues(field, documentId, out _copies))
                _count = _copies.Count;
        }

        public readonly PointValues GetEnumerator() => this;

        public bool MoveNext() => ++_index < _count;

        // A value that does not fit the buffer is malformed, and an empty value is refused by every caller.
        public readonly ReadOnlySpan<byte> Current
        {
            get
            {
                if (_column is null)
                    return _copies[_index];
                int length = _column.CopyValue(_first + _index, _buffer);
                return length <= _buffer.Length ? _buffer[..length] : default;
            }
        }
    }

    private sealed class SpatialNearestCollector : IPackedBkdBestFirstVisitor
    {
        private readonly IndexSearcher _searcher;
        private readonly SegmentReader _reader;
        private readonly SortField _sort;
        private readonly int _capacity;
        private readonly float _score;
        private readonly string? _scoreField;
        private readonly Util.RoaringBitmap? _filterBitmap;
        private readonly SearchExecutionBudget _budget;
        private readonly SortedSet<SpatialDistanceCandidate> _ordered = new(SpatialDistanceCandidateComparer.Instance);
        private readonly Dictionary<int, SpatialDistanceCandidate> _byGlobalDoc = new();
        private int _peakCandidateCount;
        private long _exactDistanceCalculations;
        private long _filterCandidatesRejected;
        private long _candidateUpdates;

        internal SpatialNearestCollector(
            IndexSearcher searcher,
            SegmentReader reader,
            SortField sort,
            int capacity,
            float score,
            string? scoreField,
            Util.RoaringBitmap? filterBitmap,
            SearchExecutionBudget budget)
        {
            _searcher = searcher;
            _reader = reader;
            _sort = sort;
            _capacity = capacity;
            _score = score;
            _scoreField = scoreField;
            _filterBitmap = filterBitmap;
            _budget = budget;
        }

        internal int Count => _ordered.Count;

        public int CurrentCandidateCount => _ordered.Count;

        public int PeakCandidateCount => _peakCandidateCount;

        public long ExactDistanceCalculations => _exactDistanceCalculations;

        public long FilterCandidatesRejected => _filterCandidatesRejected;

        public long CandidateUpdates => _candidateUpdates;

        public bool ShouldStop => _budget.IsStopped;

        public bool HasFullCandidateSet => _ordered.Count >= _capacity;

        public double WorstCandidateDistance
        {
            get
            {
                SpatialDistanceCandidate worst = _ordered.Max!;
                return _sort.Type == SortFieldType.XYDistance
                    ? worst.Distance * worst.Distance
                    : worst.Distance;
            }
        }

        public double GetLowerBoundDistance(
            uint minimumX,
            uint maximumX,
            uint minimumY,
            uint maximumY)
        {
            if (_sort.Type == SortFieldType.GeoDistance)
            {
                GeoPoint origin = _sort.GeoOrigin!.Value;
                return SpatialDistanceLowerBound.GeoMetres(
                    origin.Latitude,
                    origin.Longitude,
                    minimumX,
                    maximumX,
                    minimumY,
                    maximumY);
            }

            XYPoint xyOrigin = _sort.XYOrigin!.Value;
            return SpatialDistanceLowerBound.XYSquared(
                xyOrigin.X,
                xyOrigin.Y,
                minimumX,
                maximumX,
                minimumY,
                maximumY);
        }

        public void Visit(int documentId, ReadOnlySpan<byte> packedValue)
        {
            if (ShouldStop || !_reader.IsLive(documentId))
                return;
            if (_filterBitmap is not null && !_filterBitmap.Contains(documentId))
            {
                _filterCandidatesRejected++;
                return;
            }
            AddDocument(_reader.DocBase + documentId, includeMissing: false);
        }

        internal void CollectAllDocuments(bool includeMissing)
        {
            for (int localDocId = 0; localDocId < _reader.MaxDoc && !ShouldStop; localDocId++)
            {
                if (!_reader.IsLive(localDocId)
                    || (_filterBitmap is not null && !_filterBitmap.Contains(localDocId)))
                    continue;
                AddDocument(_reader.DocBase + localDocId, includeMissing);
            }
        }

        internal void CollectLegacyGeoDocuments(PackedBkdFieldMetadata metadata)
        {
            if (_sort.Type != SortFieldType.GeoDistance)
                return;
            if (metadata.DocumentCount == _reader.MaxDoc)
                return;

            string latitudeField = _sort.FieldName + "_lat";
            string longitudeField = _sort.FieldName + "_lon";
            if (!_reader.TryGetNumericDocValuesPresence(latitudeField, out var latitudePresence)
                || !_reader.TryGetNumericDocValuesPresence(longitudeField, out var longitudePresence))
                return;

            int latitudeDocumentCount = latitudePresence?.Cardinality ?? _reader.MaxDoc;
            int longitudeDocumentCount = longitudePresence?.Cardinality ?? _reader.MaxDoc;
            if (latitudeDocumentCount <= metadata.DocumentCount
                || longitudeDocumentCount <= metadata.DocumentCount)
                return;

            Util.RoaringBitmap? legacyCandidates = latitudePresence is null
                ? longitudePresence
                : longitudePresence is null
                    ? latitudePresence
                    : Util.RoaringBitmap.And(latitudePresence, longitudePresence);
            if (legacyCandidates is not null && legacyCandidates.Cardinality <= metadata.DocumentCount)
                return;

            string exactField = GeoPointDocValues.GetFieldName(_sort.FieldName);
            if (legacyCandidates is null)
            {
                for (int localDocId = 0; localDocId < _reader.MaxDoc && !ShouldStop; localDocId++)
                    CollectLegacyGeoDocument(localDocId, exactField);
                return;
            }

            foreach (int localDocId in legacyCandidates)
            {
                if (ShouldStop)
                    break;

                CollectLegacyGeoDocument(localDocId, exactField);
            }
        }

        private void CollectLegacyGeoDocument(int localDocId, string exactField)
        {
            if (!_reader.IsLive(localDocId))
                return;
            if (_filterBitmap is not null && !_filterBitmap.Contains(localDocId))
            {
                _filterCandidatesRejected++;
                return;
            }
            if (_reader.HasBinaryDocValue(exactField, localDocId))
                return;

            AddDocument(_reader.DocBase + localDocId, includeMissing: false);
        }

        internal void MergeInto(SortedSet<SpatialDistanceCandidate> globalTopN, int topN)
        {
            foreach (SpatialDistanceCandidate candidate in _ordered)
            {
                if (globalTopN.Count < topN)
                {
                    globalTopN.Add(candidate);
                    continue;
                }

                SpatialDistanceCandidate worst = globalTopN.Max!;
                if (SpatialDistanceCandidateComparer.Instance.Compare(candidate, worst) >= 0)
                    continue;
                globalTopN.Remove(worst);
                globalTopN.Add(candidate);
            }
        }

        private void AddDocument(int globalDocId, bool includeMissing)
        {
            if (_searcher.TryResolveSpatialDistance(globalDocId, _sort, out double distance))
            {
                _exactDistanceCalculations++;
                float score = _scoreField is null
                    ? _score
                    : ApplyFieldBoost(_reader, globalDocId - _reader.DocBase, _scoreField, _score);
                AddCandidate(new SpatialDistanceCandidate(globalDocId, distance, score, IsMissing: false));
            }
            else if (includeMissing)
            {
                float score = _scoreField is null
                    ? _score
                    : ApplyFieldBoost(_reader, globalDocId - _reader.DocBase, _scoreField, _score);
                AddCandidate(new SpatialDistanceCandidate(globalDocId, 0, score, IsMissing: true));
            }
        }

        private void AddCandidate(SpatialDistanceCandidate candidate)
        {
            if (_byGlobalDoc.TryGetValue(candidate.GlobalDocId, out SpatialDistanceCandidate existing))
            {
                if (SpatialDistanceCandidateComparer.Instance.Compare(candidate, existing) >= 0)
                    return;
                _ordered.Remove(existing);
                _byGlobalDoc.Remove(existing.GlobalDocId);
            }

            if (_ordered.Count >= _capacity)
            {
                SpatialDistanceCandidate worst = _ordered.Max!;
                if (SpatialDistanceCandidateComparer.Instance.Compare(candidate, worst) >= 0)
                    return;
                _ordered.Remove(worst);
                _byGlobalDoc.Remove(worst.GlobalDocId);
            }

            _ordered.Add(candidate);
            _byGlobalDoc[candidate.GlobalDocId] = candidate;
            _candidateUpdates++;
            _peakCandidateCount = Math.Max(_peakCandidateCount, _ordered.Count);
        }
    }

    private readonly record struct SpatialDistanceCandidate(int GlobalDocId, double Distance, float Score, bool IsMissing);

    private sealed class SpatialDistanceCandidateComparer : IComparer<SpatialDistanceCandidate>
    {
        internal static readonly SpatialDistanceCandidateComparer Instance = new();

        public int Compare(SpatialDistanceCandidate left, SpatialDistanceCandidate right)
        {
            if (left.GlobalDocId == right.GlobalDocId)
                return 0;
            int missing = left.IsMissing.CompareTo(right.IsMissing);
            if (missing != 0)
                return missing;
            if (!left.IsMissing)
            {
                int distance = left.Distance.CompareTo(right.Distance);
                if (distance != 0)
                    return distance;
            }
            return left.GlobalDocId.CompareTo(right.GlobalDocId);
        }
    }
}
