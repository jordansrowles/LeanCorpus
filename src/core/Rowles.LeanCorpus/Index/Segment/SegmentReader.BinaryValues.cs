using Rowles.LeanCorpus.Codecs.DocValues;

namespace Rowles.LeanCorpus.Index.Segment;

public sealed partial class SegmentReader
{
    /// <summary>Binary payloads may be borrowed only while the originating reader state is pinned.</summary>
    internal readonly ref struct BinaryValues
    {
        private readonly SegmentReader? _reader;
        private readonly SegmentReaderState? _state;
        private readonly BinaryDocValuesColumn? _column;
        private readonly IReadOnlyList<byte[]>? _owned;
        private readonly int _start;

        internal BinaryValues(SegmentReader reader, SegmentReaderState state, BinaryDocValuesColumn column, int docId)
        {
            _reader = reader;
            _state = state;
            _column = column;
            Count = column.GetValueRange(docId, out _start);
        }

        internal BinaryValues(IReadOnlyList<byte[]> values)
        {
            _owned = values;
            Count = values.Count;
        }

        public int Count { get; }

        public ReadOnlySpan<byte> this[int index]
        {
            get
            {
                ArgumentOutOfRangeException.ThrowIfNegative(index);
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
                if (_column is null)
                    return _owned![index];
                if (!_reader!.TryGetFastState(out var state) || !ReferenceEquals(state, _state))
                    throw new InvalidOperationException("Borrowed DocValues require the original segment state to remain pinned.");
                return _column.BorrowValue(_start + index);
            }
        }

        public Enumerator GetEnumerator() => new(this);

        internal ref struct Enumerator(BinaryValues values)
        {
            private readonly BinaryValues _values = values;
            private int _index = -1;
            public bool MoveNext() => ++_index < _values.Count;
            public ReadOnlySpan<byte> Current => _values[_index];
        }
    }

    internal bool TryGetBinaryView(string field, int docId, out BinaryValues values)
    {
        if (TryGetFastState(out var state))
        {
            values = state.TryGetBinaryDocValuesColumn(field, out var column)
                ? new BinaryValues(this, state, column, docId)
                : default;
            return values.Count > 0;
        }

        bool found = TryGetBinaryDocValues(field, docId, out var owned);
        values = new BinaryValues(owned);
        return found;
    }
}
