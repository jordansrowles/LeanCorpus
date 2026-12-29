using System.Buffers;

namespace Rowles.LeanCorpus.Search.Searcher;

public sealed partial class IndexSearcher
{
    private SortColumn BuildSortColumn(ScoreDoc[] docs, SortField field)
    {
        var column = new SortColumn(field, docs.Length);
        for (int i = 0; i < docs.Length; i++)
        {
            switch (field.Type)
            {
                case SortFieldType.Score:
                    column.NumericValues![i] = docs[i].Score;
                    break;
                case SortFieldType.DocId:
                    column.Int64Values![i] = docs[i].DocId;
                    break;
                case SortFieldType.Numeric:
                    column.NumericValues![i] = ResolveNumeric(
                        docs[i].DocId, field.FieldName, field.Selector);
                    break;
                case SortFieldType.Int64:
                    column.Int64Values![i] = ResolveInt64(
                        docs[i].DocId, field.FieldName, field.Selector);
                    break;
                case SortFieldType.String:
                    column.StringValues![i] = ResolveString(
                        docs[i].DocId, field.FieldName, field.Selector);
                    break;
                case SortFieldType.GeoDistance:
                case SortFieldType.XYDistance:
                    bool hasDistance = TryResolveSpatialDistance(docs[i].DocId, field, out double distance);
                    column.NumericValues![i] = hasDistance ? distance : 0;
                    column.MissingValues![i] = !hasDistance;
                    break;
            }
        }
        return column;
    }

    internal CursorSortValue[] CaptureCursorSortValues(ScoreDoc document, IReadOnlyList<SortField> sorts)
    {
        var values = new CursorSortValue[sorts.Count];
        for (int i = 0; i < sorts.Count; i++)
        {
            var sort = sorts[i];
            values[i] = sort.Type switch
            {
                SortFieldType.Score => CursorSortValue.FromNumeric(sort.Type, document.Score),
                SortFieldType.DocId => CursorSortValue.FromInt64(sort.Type, document.DocId),
                SortFieldType.Numeric => CursorSortValue.FromNumeric(sort.Type, ResolveNumeric(document.DocId, sort.FieldName, sort.Selector)),
                SortFieldType.Int64 => CursorSortValue.FromInt64(sort.Type, ResolveInt64(document.DocId, sort.FieldName, sort.Selector)),
                SortFieldType.String => CursorSortValue.FromString(ResolveString(document.DocId, sort.FieldName, sort.Selector)),
                SortFieldType.GeoDistance or SortFieldType.XYDistance => ResolveSpatialDistance(document.DocId, sort),
                _ => throw new NotSupportedException($"Sort type '{sort.Type}' is not cursor-compatible.")
            };
        }
        return values;
    }

    internal ScoreDoc[] SortCandidates(
        ScoreDoc[] docs,
        IReadOnlyList<SortField> sorts,
        int topN)
    {
        var columns = new SortColumn[sorts.Count];
        for (int i = 0; i < sorts.Count; i++)
            columns[i] = BuildSortColumn(docs, sorts[i]);

        var indices = new int[docs.Length];
        for (int i = 0; i < indices.Length; i++)
            indices[i] = i;
        Array.Sort(indices, (left, right) => CompareSortRows(columns, docs, left, right));

        int resultCount = Math.Min(topN, docs.Length);
        var sorted = new ScoreDoc[resultCount];
        for (int i = 0; i < resultCount; i++)
            sorted[i] = docs[indices[i]];
        return sorted;
    }

    private static int CompareSortRows(
        SortColumn[] columns,
        ScoreDoc[] docs,
        int left,
        int right)
    {
        foreach (var column in columns)
        {
            int comparison = column.Compare(left, right);
            if (comparison != 0)
                return comparison;
        }
        return docs[left].DocId.CompareTo(docs[right].DocId);
    }

    private static void FillSortValues(
        IndexSearcher searcher,
        ScoreDoc scoreDoc,
        SortField[] sorts,
        Span<SortValue> destination)
    {
        for (int i = 0; i < sorts.Length; i++)
        {
            SortField sort = sorts[i];
            if (sort.MissingFirst)
            {
                destination[i] = sort.Type switch
                {
                    SortFieldType.Numeric => searcher.FindNumeric(scoreDoc.DocId, sort.FieldName, sort.Selector) is { } number
                        ? SortValue.FromNumeric(number) : SortValue.None,
                    SortFieldType.Int64 => searcher.FindInt64(scoreDoc.DocId, sort.FieldName, sort.Selector) is { } integer
                        ? SortValue.FromInt64(integer) : SortValue.None,
                    _ => searcher.FindString(scoreDoc.DocId, sort.FieldName, sort.Selector) is { } text
                        ? SortValue.FromString(text) : SortValue.None,
                };
                continue;
            }

            destination[i] = sort.Type switch
            {
                SortFieldType.Score => SortValue.FromNumeric(scoreDoc.Score),
                SortFieldType.DocId => SortValue.FromInt64(scoreDoc.DocId),
                SortFieldType.Numeric => SortValue.FromNumeric(
                    searcher.ResolveNumeric(scoreDoc.DocId, sort.FieldName, sort.Selector)),
                SortFieldType.Int64 => SortValue.FromInt64(
                    searcher.ResolveInt64(scoreDoc.DocId, sort.FieldName, sort.Selector)),
                SortFieldType.String => SortValue.FromString(
                    searcher.ResolveString(scoreDoc.DocId, sort.FieldName, sort.Selector)),
                SortFieldType.GeoDistance or SortFieldType.XYDistance =>
                    searcher.ResolveSpatialSortValue(scoreDoc.DocId, sort),
                _ => default
            };
        }
    }

    private static int CompareSortValues(
        SortField[] sorts,
        ReadOnlySpan<SortValue> left,
        int leftDocId,
        ReadOnlySpan<SortValue> right,
        int rightDocId,
        bool includeDocumentIdTieBreak = true)
    {
        for (int i = 0; i < sorts.Length; i++)
        {
            int comparison = CompareSortValue(sorts[i], left[i], right[i]);
            if (comparison != 0)
                return comparison;
        }

        return includeDocumentIdTieBreak ? leftDocId.CompareTo(rightDocId) : 0;
    }

    private static int CompareSortValue(SortField sort, SortValue left, SortValue right)
    {
        if (sort.Type is SortFieldType.GeoDistance or SortFieldType.XYDistance
            && left.Missing != right.Missing)
            return left.Missing ? 1 : -1;

        int comparison = left.Missing != right.Missing
            ? right.Missing.CompareTo(left.Missing)
            : left.CompareTo(right, sort.Type);
        return sort.Descending ? -comparison : comparison;
    }

    private sealed class SortColumn
    {
        private readonly SortField _field;
        internal double[]? NumericValues { get; }
        internal long[]? Int64Values { get; }
        internal string[]? StringValues { get; }
        internal bool[]? MissingValues { get; }

        internal SortColumn(SortField field, int count)
        {
            _field = field;
            if (field.Type is SortFieldType.Score or SortFieldType.Numeric or SortFieldType.GeoDistance or SortFieldType.XYDistance)
                NumericValues = new double[count];
            else if (field.Type is SortFieldType.DocId or SortFieldType.Int64)
                Int64Values = new long[count];
            else
                StringValues = new string[count];
            if (field.Type is SortFieldType.GeoDistance or SortFieldType.XYDistance)
                MissingValues = new bool[count];
        }

        internal int Compare(int left, int right)
            => CompareSortValue(_field, GetValue(left), GetValue(right));

        private SortValue GetValue(int index) => _field.Type switch
        {
            SortFieldType.Score or SortFieldType.Numeric => SortValue.FromNumeric(NumericValues![index]),
            SortFieldType.GeoDistance or SortFieldType.XYDistance =>
                SortValue.FromNumeric(NumericValues![index], MissingValues![index]),
            SortFieldType.DocId or SortFieldType.Int64 => SortValue.FromInt64(Int64Values![index]),
            SortFieldType.String => SortValue.FromString(StringValues![index]),
            _ => default
        };
    }

    private sealed class ScoreAfterCollectorStrategy : ITopNCollectorStrategy, IParallelTopNCollectorStrategy
    {
        private readonly ScoreDoc _after;
        private TopNCollector _collector;
        private int _totalHits;

        internal ScoreAfterCollectorStrategy(ScoreDoc after, int topN)
        {
            _after = after;
            _collector = new TopNCollector(topN);
        }

        public int TotalHits => _totalHits;
        public int Capacity => _collector.Capacity;
        public bool IsFull => _collector.IsFull;
        public float MinScore => _collector.MinScore;

        public void Collect(int docId, float score)
        {
            _totalHits++;
            if (score < _after.Score || (score == _after.Score && docId > _after.DocId)) // NOSONAR: S1244, the cursor holds a score exactly as it was returned.
                _collector.Collect(docId, score);
        }

        public TopDocs ToTopDocs()
        {
            var page = _collector.ToTopDocs();
            return new TopDocs(_totalHits, page.ScoreDocs);
        }

        public void Reset()
        {
            _totalHits = 0;
            _collector.Reset();
        }

        public ITopNCollectorStrategy CreateWorker()
            => new ScoreAfterCollectorStrategy(_after, _collector.Capacity);

        public void MergeWorker(ITopNCollectorStrategy worker)
        {
            var scoreWorker = (ScoreAfterCollectorStrategy)worker;
            _totalHits += scoreWorker._totalHits;
            foreach (var scoreDoc in scoreWorker._collector.ToTopDocs().ScoreDocs)
                _collector.Collect(scoreDoc.DocId, scoreDoc.Score);
        }
    }

    private sealed class FieldSortCollectorStrategy : ITopNCollectorStrategy, IParallelTopNCollectorStrategy
    {
        private readonly IndexSearcher _searcher;
        private readonly SortField[] _sorts;
        private readonly ScoreDoc[] _heap;
        private readonly SortValue[] _heapValues;
        private readonly SortValue[] _candidateValues;
        private int _size;
        private int _totalHits;

        internal FieldSortCollectorStrategy(
            IndexSearcher searcher,
            int topN,
            IReadOnlyList<SortField> sorts)
        {
            _searcher = searcher;
            _sorts = sorts.ToArray();
            _heap = new ScoreDoc[topN];
            _heapValues = new SortValue[checked(topN * sorts.Count)];
            _candidateValues = new SortValue[sorts.Count];
        }

        public int TotalHits => _totalHits;
        public int Capacity => _heap.Length;
        public bool IsFull => _size == _heap.Length;
        public float MinScore => float.NegativeInfinity;
        internal int PeakCandidateCount { get; private set; }

        public void Collect(int docId, float score)
        {
            _totalHits++;
            var candidate = new ScoreDoc(docId, score);
            FillSortValues(_searcher, candidate, _sorts, _candidateValues);
            AddCandidate(candidate, _candidateValues);
        }

        public ITopNCollectorStrategy CreateWorker()
            => new FieldSortCollectorStrategy(_searcher, _heap.Length, _sorts);

        public void MergeWorker(ITopNCollectorStrategy worker)
        {
            var fieldWorker = (FieldSortCollectorStrategy)worker;
            _totalHits += fieldWorker._totalHits;
            PeakCandidateCount = Math.Max(PeakCandidateCount, fieldWorker.PeakCandidateCount);
            for (int i = 0; i < fieldWorker._size; i++)
            {
                ReadOnlySpan<SortValue> values = fieldWorker._heapValues.AsSpan(
                    i * _sorts.Length,
                    _sorts.Length);
                AddCandidate(fieldWorker._heap[i], values);
            }
        }

        public TopDocs ToTopDocs()
        {
            if (_size == 0)
                return new TopDocs(_totalHits, []);

            if (_size < _heap.Length)
                BuildWorstHeap();

            int remaining = _size;
            var results = new ScoreDoc[remaining];
            while (remaining > 0)
            {
                results[remaining - 1] = _heap[0];
                remaining--;
                if (remaining == 0)
                    break;

                _heap[0] = _heap[remaining];
                CopySlot(remaining, 0);
                SiftDown(0, remaining);
            }

            _size = 0;
            return new TopDocs(_totalHits, results);
        }

        public void Reset()
        {
            _size = 0;
            _totalHits = 0;
            PeakCandidateCount = 0;
        }

        private void AddCandidate(ScoreDoc candidate, ReadOnlySpan<SortValue> values)
        {
            if (_size < _heap.Length)
            {
                _heap[_size] = candidate;
                CopyValues(values, _size);
                _size++;
                PeakCandidateCount = Math.Max(PeakCandidateCount, _size);
                _searcher.RecordSortedSearchPeakCandidateCountForTesting(_size);
                if (_size == _heap.Length)
                    BuildWorstHeap();
                return;
            }

            if (CompareCandidateToSlot(candidate.DocId, values, 0) >= 0)
                return;

            _heap[0] = candidate;
            CopyValues(values, 0);
            SiftDown(0, _size);
        }

        private int CompareCandidateToSlot(int candidateDocId, ReadOnlySpan<SortValue> candidateValues, int slot)
        {
            int offset = slot * _sorts.Length;
            return CompareSortValues(
                _sorts,
                candidateValues,
                candidateDocId,
                _heapValues.AsSpan(offset, _sorts.Length),
                _heap[slot].DocId);
        }

        private int CompareSlots(int left, int right)
        {
            int leftOffset = left * _sorts.Length;
            int rightOffset = right * _sorts.Length;
            return CompareSortValues(
                _sorts,
                _heapValues.AsSpan(leftOffset, _sorts.Length),
                _heap[left].DocId,
                _heapValues.AsSpan(rightOffset, _sorts.Length),
                _heap[right].DocId);
        }

        private void CopyValues(ReadOnlySpan<SortValue> source, int slot)
            => source.CopyTo(_heapValues.AsSpan(slot * _sorts.Length, _sorts.Length));

        private void CopySlot(int source, int destination)
            => _heapValues.AsSpan(source * _sorts.Length, _sorts.Length).CopyTo(
                _heapValues.AsSpan(destination * _sorts.Length, _sorts.Length));

        private void BuildWorstHeap()
        {
            for (int i = _size / 2 - 1; i >= 0; i--)
                SiftDown(i, _size);
        }

        private void SiftDown(int index, int size)
        {
            while (true)
            {
                int worst = index;
                int left = (index * 2) + 1;
                int right = left + 1;
                if (left < size && CompareSlots(left, worst) > 0)
                    worst = left;
                if (right < size && CompareSlots(right, worst) > 0)
                    worst = right;
                if (worst == index)
                    return;

                (_heap[index], _heap[worst]) = (_heap[worst], _heap[index]);
                SwapValues(index, worst);
                index = worst;
            }
        }

        private void SwapValues(int left, int right)
        {
            int leftOffset = left * _sorts.Length;
            int rightOffset = right * _sorts.Length;
            for (int i = 0; i < _sorts.Length; i++)
                (_heapValues[leftOffset + i], _heapValues[rightOffset + i]) =
                    (_heapValues[rightOffset + i], _heapValues[leftOffset + i]);
        }
    }

    private sealed class FieldAfterCollectorStrategy : ITopNCollectorStrategy, IParallelTopNCollectorStrategy
    {
        private readonly IndexSearcher _searcher;
        private readonly SortField[] _sorts;
        private readonly ScoreDoc[] _heap;
        private readonly SortValue[] _heapValues;
        private readonly SortValue[] _candidateValues;
        private readonly SortValue[] _afterValues;
        private readonly ScoreDoc _after;
        private readonly SearchAfterValue[]? _explicitAfterValues;
        private int _size;
        private int _totalHits;

        internal FieldAfterCollectorStrategy(
            IndexSearcher searcher,
            ScoreDoc after,
            int topN,
            SortField[] sorts)
        {
            _searcher = searcher;
            _after = after;
            _sorts = sorts.ToArray();
            _heap = new ScoreDoc[topN];
            _heapValues = new SortValue[checked(topN * sorts.Length)];
            _candidateValues = new SortValue[sorts.Length];
            _afterValues = new SortValue[sorts.Length];
            FillValues(after, _afterValues);
        }

        internal FieldAfterCollectorStrategy(
            IndexSearcher searcher,
            IReadOnlyList<SearchAfterValue> afterValues,
            int topN,
            IReadOnlyList<SortField> sorts)
        {
            _searcher = searcher;
            _sorts = sorts.ToArray();
            _explicitAfterValues = afterValues.ToArray();
            _after = default;
            _heap = new ScoreDoc[topN];
            _heapValues = new SortValue[checked(topN * sorts.Count)];
            _candidateValues = new SortValue[sorts.Count];
            _afterValues = new SortValue[sorts.Count];
            for (int i = 0; i < _sorts.Length; i++)
            {
                SearchAfterValue value = _explicitAfterValues[i];
                _afterValues[i] = value.Type switch
                {
                    SortFieldType.Score or SortFieldType.Numeric => SortValue.FromNumeric(value.NumericValue),
                    SortFieldType.GeoDistance or SortFieldType.XYDistance => SortValue.FromNumeric(value.NumericValue, value.IsMissing),
                    SortFieldType.DocId or SortFieldType.Int64 => SortValue.FromInt64(value.Int64Value),
                    SortFieldType.String => SortValue.FromString(value.StringValue!),
                    _ => throw new ArgumentException($"Sort type '{value.Type}' is not cursor-compatible.", nameof(afterValues))
                };
            }
        }

        public int TotalHits => _totalHits;
        public int Capacity => _heap.Length;
        public bool IsFull => _size == _heap.Length;
        public float MinScore => float.NegativeInfinity;

        public void Collect(int docId, float score)
        {
            _totalHits++;
            AddCandidate(new ScoreDoc(docId, score));
        }

        private void AddCandidate(ScoreDoc candidate)
        {
            FillValues(candidate, _candidateValues);
            if (Compare(
                    _candidateValues,
                    candidate.DocId,
                    _afterValues,
                    _after.DocId,
                    includeDocumentIdTieBreak: _explicitAfterValues is null) <= 0)
            {
                return;
            }

            if (_size < _heap.Length)
            {
                _heap[_size] = candidate;
                CopyValues(_candidateValues, _size);
                _size++;
                if (_size == _heap.Length)
                    BuildWorstHeap();
                return;
            }

            if (CompareCandidateToSlot(candidate.DocId, 0) >= 0)
                return;

            _heap[0] = candidate;
            CopyValues(_candidateValues, 0);
            SiftDown(0);
        }

        public ITopNCollectorStrategy CreateWorker()
            => _explicitAfterValues is null
                ? new FieldAfterCollectorStrategy(_searcher, _after, _heap.Length, _sorts)
                : new FieldAfterCollectorStrategy(_searcher, _explicitAfterValues, _heap.Length, _sorts);

        public void MergeWorker(ITopNCollectorStrategy worker)
        {
            var fieldWorker = (FieldAfterCollectorStrategy)worker;
            _totalHits += fieldWorker._totalHits;
            foreach (var scoreDoc in fieldWorker.ToTopDocs().ScoreDocs)
                AddCandidate(scoreDoc);
        }

        public TopDocs ToTopDocs()
        {
            if (_size == 0)
                return new TopDocs(_totalHits, []);

            if (_size < _heap.Length)
                BuildWorstHeap();

            int remaining = _size;
            var results = new ScoreDoc[remaining];
            while (remaining > 0)
            {
                results[remaining - 1] = _heap[0];
                remaining--;
                if (remaining == 0)
                    break;

                _heap[0] = _heap[remaining];
                CopySlot(remaining, 0);
                SiftDown(0, remaining);
            }

            _size = 0;
            return new TopDocs(_totalHits, results);
        }

        public void Reset()
        {
            _size = 0;
            _totalHits = 0;
        }

        private void FillValues(ScoreDoc scoreDoc, SortValue[] destination)
            => FillSortValues(_searcher, scoreDoc, _sorts, destination);

        private int CompareCandidateToSlot(int candidateDocId, int slot)
        {
            int offset = slot * _sorts.Length;
            return Compare(
                _candidateValues,
                candidateDocId,
                _heapValues.AsSpan(offset, _sorts.Length),
                _heap[slot].DocId);
        }

        private int CompareSlots(int left, int right)
        {
            int leftOffset = left * _sorts.Length;
            int rightOffset = right * _sorts.Length;
            return Compare(
                _heapValues.AsSpan(leftOffset, _sorts.Length),
                _heap[left].DocId,
                _heapValues.AsSpan(rightOffset, _sorts.Length),
                _heap[right].DocId);
        }

        private int Compare(
            ReadOnlySpan<SortValue> left,
            int leftDocId,
            ReadOnlySpan<SortValue> right,
            int rightDocId,
            bool includeDocumentIdTieBreak = true)
            => CompareSortValues(
                _sorts,
                left,
                leftDocId,
                right,
                rightDocId,
                includeDocumentIdTieBreak);

        private void CopyValues(ReadOnlySpan<SortValue> source, int slot)
            => source.CopyTo(_heapValues.AsSpan(slot * _sorts.Length, _sorts.Length));

        private void CopySlot(int source, int destination)
        {
            _heapValues.AsSpan(source * _sorts.Length, _sorts.Length).CopyTo(
                _heapValues.AsSpan(destination * _sorts.Length, _sorts.Length));
        }

        private void BuildWorstHeap()
        {
            for (int i = _size / 2 - 1; i >= 0; i--)
                SiftDown(i);
        }

        private void SiftDown(int index)
            => SiftDown(index, _size);

        private void SiftDown(int index, int size)
        {
            while (true)
            {
                int worst = index;
                int left = (index * 2) + 1;
                int right = left + 1;
                if (left < size && CompareSlots(left, worst) > 0)
                    worst = left;
                if (right < size && CompareSlots(right, worst) > 0)
                    worst = right;
                if (worst == index)
                    return;

                (_heap[index], _heap[worst]) = (_heap[worst], _heap[index]);
                SwapValues(index, worst);
                index = worst;
            }
        }

        private void SwapValues(int left, int right)
        {
            int leftOffset = left * _sorts.Length;
            int rightOffset = right * _sorts.Length;
            for (int i = 0; i < _sorts.Length; i++)
            {
                (_heapValues[leftOffset + i], _heapValues[rightOffset + i]) =
                    (_heapValues[rightOffset + i], _heapValues[leftOffset + i]);
            }
        }
    }

    private readonly record struct SortValue(double Numeric, long Int64, string? String, bool Missing = false)
    {
        internal static SortValue None => new(0, 0, null, Missing: true);
        internal static SortValue FromNumeric(double value, bool isMissing = false) => new(value, 0, null, isMissing);
        internal static SortValue FromInt64(long value) => new(0, value, null);
        internal static SortValue FromString(string value) => new(0, 0, value);

        internal int CompareTo(SortValue other, SortFieldType type) => type switch
        {
            SortFieldType.Score or SortFieldType.Numeric or SortFieldType.GeoDistance or SortFieldType.XYDistance
                => Numeric.CompareTo(other.Numeric),
            SortFieldType.DocId or SortFieldType.Int64 => Int64.CompareTo(other.Int64),
            SortFieldType.String => string.CompareOrdinal(String, other.String),
            _ => 0
        };
    }
}
