using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Rowles.LeanCorpus.Analysis.Tokenisers;

/// <summary>
/// A view over UTF-16 keys sorted in ordinal order, with prefix lookup that needs no index
/// structure beyond the keys themselves.
/// </summary>
/// <remarks>
/// Key <c>i</c> is <c>Keys[Offsets[i]..Offsets[i + 1]]</c>. Because keys sharing a prefix are
/// contiguous, a <see cref="Cursor"/> narrows a range one character at a time with two binary
/// searches. The same layout is used for text lexicons built in memory and for codec sections read
/// in place, so neither needs a copy.
/// </remarks>
internal readonly ref struct LexiconKeyTable
{
    private readonly ReadOnlySpan<char> _keys;
    private readonly ReadOnlySpan<int> _offsets;

    internal LexiconKeyTable(ReadOnlySpan<char> keys, ReadOnlySpan<int> offsets)
    {
        _keys = keys;
        _offsets = offsets;
    }

    /// <summary>Creates a view over little-endian codec sections.</summary>
    internal static LexiconKeyTable FromBytes(ReadOnlySpan<byte> keys, ReadOnlySpan<byte> offsets)
        => new(MemoryMarshal.Cast<byte, char>(keys), MemoryMarshal.Cast<byte, int>(offsets));

    internal int Count => _offsets.Length - 1;

    internal ReadOnlySpan<char> GetKey(int index) => _keys[_offsets[index].._offsets[index + 1]];

    internal Cursor CreateCursor() => new(this);

    /// <summary>
    /// Checks that the offsets cover the keys monotonically and that the keys are unique and in
    /// ordinal order.
    /// </summary>
    /// <exception cref="InvalidDataException">The table is malformed.</exception>
    internal void Validate(string name)
    {
        if (_offsets.Length < 1 || _offsets[0] != 0 || _offsets[^1] != _keys.Length)
            throw new InvalidDataException($"{name} key offsets do not cover the keys.");

        for (int i = 0; i < Count; i++)
        {
            if (_offsets[i + 1] <= _offsets[i])
                throw new InvalidDataException($"{name} contains an empty or misordered key.");
            if (i > 0 && GetKey(i - 1).SequenceCompareTo(GetKey(i)) >= 0)
                throw new InvalidDataException($"{name} keys are not unique and sorted in ordinal order.");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int CharAt(int index, int depth)
    {
        int start = _offsets[index];
        return start + depth < _offsets[index + 1] ? _keys[start + depth] : -1;
    }

    private int KeyLength(int index) => _offsets[index + 1] - _offsets[index];

    /// <summary>Walks keys that start with the characters passed to <see cref="Move"/>.</summary>
    internal ref struct Cursor
    {
        private readonly LexiconKeyTable _table;
        private int _low;
        private int _high;
        private int _depth;

        internal Cursor(LexiconKeyTable table)
        {
            _table = table;
            _low = 0;
            _high = table.Count;
            _depth = 0;
        }

        /// <summary>Extends the prefix by one character.</summary>
        /// <returns><see langword="false"/> when no key starts with the extended prefix.</returns>
        internal bool Move(char value)
        {
            if (_low >= _high)
                return false;

            int depth = _depth;
            int low = _low;
            int high = _high;
            while (low < high)
            {
                int middle = low + ((high - low) >> 1);
                if (_table.CharAt(middle, depth) < value)
                    low = middle + 1;
                else
                    high = middle;
            }

            int first = low;
            high = _high;
            while (low < high)
            {
                int middle = low + ((high - low) >> 1);
                if (_table.CharAt(middle, depth) <= value)
                    low = middle + 1;
                else
                    high = middle;
            }

            if (first >= low)
            {
                _low = _high = 0;
                return false;
            }

            _low = first;
            _high = low;
            _depth = depth + 1;
            return true;
        }

        /// <summary>Gets the index of the key equal to the current prefix, if there is one.</summary>
        internal readonly bool TryGetMatch(out int index)
        {
            if (_depth > 0 && _low < _high && _table.KeyLength(_low) == _depth)
            {
                index = _low;
                return true;
            }

            index = -1;
            return false;
        }
    }
}

/// <summary>An immutable in-memory key table with one value per key, built from text lexicons.</summary>
/// <typeparam name="TValue">The value stored for each key.</typeparam>
internal sealed class LexiconWordTable<TValue>
{
    private readonly char[] _keys;
    private readonly int[] _offsets;

    private LexiconWordTable(char[] keys, int[] offsets, TValue[] values)
    {
        _keys = keys;
        _offsets = offsets;
        Values = values;
    }

    internal TValue[] Values { get; }

    internal int Count => Values.Length;

    internal LexiconKeyTable Table => new(_keys, _offsets);

    /// <summary>Returns a table with the same keys and converted values.</summary>
    internal LexiconWordTable<TResult> Map<TResult>(Func<TValue, TResult> convert)
    {
        var values = new TResult[Values.Length];
        for (int i = 0; i < values.Length; i++)
            values[i] = convert(Values[i]);
        return new LexiconWordTable<TResult>(_keys, _offsets, values);
    }

    /// <summary>Builds a table; a key that appears more than once keeps its last value.</summary>
    internal static LexiconWordTable<TValue> Build(List<KeyValuePair<string, TValue>> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var ordered = entries.ToArray();
        var order = new int[ordered.Length];
        for (int i = 0; i < order.Length; i++)
            order[i] = i;

        // Stable ordinal sort, so "last value wins" is deterministic.
        Array.Sort(order, (left, right) =>
        {
            int comparison = string.CompareOrdinal(ordered[left].Key, ordered[right].Key);
            return comparison != 0 ? comparison : left.CompareTo(right);
        });

        var keys = new List<string>(order.Length);
        var values = new List<TValue>(order.Length);
        int totalLength = 0;
        foreach (int index in order)
        {
            var (key, value) = ordered[index];
            if (keys.Count > 0 && string.Equals(keys[^1], key, StringComparison.Ordinal))
            {
                values[^1] = value;
                continue;
            }

            keys.Add(key);
            values.Add(value);
            totalLength = checked(totalLength + key.Length);
        }

        var characters = new char[totalLength];
        var offsets = new int[keys.Count + 1];
        int position = 0;
        for (int i = 0; i < keys.Count; i++)
        {
            offsets[i] = position;
            keys[i].CopyTo(characters.AsSpan(position));
            position += keys[i].Length;
        }

        offsets[keys.Count] = position;
        return new LexiconWordTable<TValue>(characters, offsets, values.ToArray());
    }
}
