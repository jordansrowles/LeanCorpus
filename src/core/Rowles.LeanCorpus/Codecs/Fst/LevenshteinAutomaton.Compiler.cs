using System.Runtime.InteropServices;
using System.Text;

namespace Rowles.LeanCorpus.Codecs.Fst;

public sealed partial class LevenshteinAutomaton
{
    /// <summary>
    /// Finds every state the automaton needs. A state is a row of the edit distance table: for each start of the term,
    /// the edits between it and the word so far. Only starts about as long as the word can be within the allowed edits,
    /// so a state keeps the length of the first of those, and the edits from there on. It also keeps where the last letter
    /// can be the first of two swapped ones, and the edits if the next letter is the other.
    /// </summary>
    private sealed class Compiler
    {
        // No letter has this value.
        private const int AnyOtherLetter = -1;

        private readonly int[] _term;
        private readonly int _tooMany;
        private readonly int _width;
        private readonly int _size;

        // A state takes one number for the first length, then one for the edits at each length, and then one for the edits
        // of a swap at each length: the length counts the first of the two letters.
        private readonly List<int> _states = [];
        private readonly Dictionary<int, int> _newestByHash = [];
        private readonly List<int> _olderWithSameHash = [];
        private readonly int[] _next;
        private readonly int[] _nextSwaps;

        private readonly Rows _letterRows = new();
        private readonly Rows _startRows = new();
        private readonly List<int> _bytesToGo = [];
        private readonly List<(int Letter, int Target)> _special = [];
        private readonly List<(int From, int To, int BytesRead)> _starts = [];

        internal Compiler(int[] term, int maxEdits)
        {
            _term = term;
            _tooMany = checked(maxEdits + 1);
            _width = (int)Math.Min((2L * maxEdits) + 1, term.Length + 1L);
            _size = 1 + (2 * _width);
            _next = new int[_width + 1];
            _nextSwaps = new int[_width + 1];
        }

        internal int StateCount { get; private set; }

        /// <summary>For each state, the edits between the term and a word that ends there.</summary>
        internal List<int> Distances { get; } = [];

        /// <summary>For each state, the smallest number of edits in it. No longer word has fewer.</summary>
        internal List<int> FewestEdits { get; } = [];

        internal void Compile()
        {
            // An empty word is as many edits from a start of the term as that start has letters.
            for (int i = 0; i < _next.Length; i++)
                _next[i] = i < _width ? Math.Min(i, _tooMany) : _tooMany;
            Array.Fill(_nextSwaps, _tooMany);
            FindOrAddState(first: 0);

            for (int state = 0; state < StateCount; state++) // NOSONAR: S2583, the loop itself adds states.
            {
                int other = Step(state, AnyOtherLetter);
                FindSpecialLetters(state, other);
                AddRows(other);
            }
        }

        /// <summary>Joins the rows, and gives every state its final number.</summary>
        internal (int[] Offsets, byte[] Bytes, int[] Targets, int[] OtherTargets) BuildTables()
        {
            int byteCount = _letterRows.Bytes.Count;
            int[] offsets = [0, .. _letterRows.Ends, .. _startRows.Ends.Select(end => end + byteCount)];
            byte[] bytes = [.. _letterRows.Bytes, .. _startRows.Bytes];
            int[] targets = [.. _letterRows.Targets, .. _startRows.Targets];
            int[] otherTargets = [.. _letterRows.OtherTargets, .. _startRows.OtherTargets];

            foreach (ref int target in targets.AsSpan())
            {
                if (target < Dead)
                    target = checked((4 * StateCount) + FromStartNumber(target));
            }

            for (int i = 0; i < _bytesToGo.Count; i++)
            {
                if (otherTargets[StateCount + i] >= 0)
                    otherTargets[StateCount + i] += _bytesToGo[i] * StateCount;
            }

            return (offsets, bytes, targets, otherTargets);
        }

        /// <summary>
        /// Finds the letters that lead somewhere else from this state than other letters do, in order. They are among the
        /// next two letters of the starts that are still within the edits. The second of them can begin a swap. The letter that
        /// completes one is a next letter as well: the start before the two swapped letters is still within the edits.
        /// </summary>
        private void FindSpecialLetters(int state, int other)
        {
            _special.Clear();
            int row = state * _size;
            int first = _states[row];
            for (int i = 0; i < _width; i++)
            {
                if (_states[row + 1 + i] == _tooMany)
                    continue;
                AddIfSpecial(state, first + i, other);
                AddIfSpecial(state, first + i + 1, other);
            }

            // The bytes of UTF-8 have the same order as the letters.
            _special.Sort(static (a, b) => a.Letter.CompareTo(b.Letter));
        }

        private void AddIfSpecial(int state, int position, int other)
        {
            if (position >= _term.Length || IsSpecial(_term[position]))
                return;
            int target = Step(state, _term[position]);
            if (target != other)
                _special.Add((_term[position], target));
        }

        private bool IsSpecial(int letter)
        {
            foreach (var special in _special)
            {
                if (special.Letter == letter)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Writes the row of one state, and a row for each start of a special letter: its first byte, or its first two or three.
        /// </summary>
        private void AddRows(int other)
        {
            _starts.Clear();
            int firstStart = _startRows.Ends.Count;
            AddRow(_letterRows, (0, _special.Count, 0), firstStart, other);
            for (int i = 0; i < _starts.Count; i++) // NOSONAR: S2583, the loop itself adds starts.
            {
                var start = _starts[i];
                AddRow(_startRows, start, firstStart, other);
                _bytesToGo.Add(new Rune(_special[start.From].Letter).Utf8SequenceLength - start.BytesRead - 1);
            }
        }

        /// <summary>Writes where the next byte leads, for special letters that share the bytes before it.</summary>
        private void AddRow(Rows rows, (int From, int To, int BytesRead) letters, int firstStart, int other)
        {
            Span<byte> utf8 = stackalloc byte[4];
            for (int i = letters.From; i < letters.To; i++)
            {
                int length = new Rune(_special[i].Letter).EncodeToUtf8(utf8);
                byte value = utf8[letters.BytesRead];
                if (length == letters.BytesRead + 1)
                {
                    rows.Add(value, _special[i].Target);
                    continue;
                }

                int next = i + 1;
                while (next < letters.To && new Rune(_special[next].Letter).EncodeToUtf8(utf8) == length && utf8[letters.BytesRead] == value)
                    next++;
                rows.Add(value, FromStartNumber(firstStart + _starts.Count));
                _starts.Add((i, next, letters.BytesRead + 1));
                i = next - 1;
            }

            rows.End(other);
        }

        /// <summary>
        /// Turns the number of a start into a number below <see cref="Dead"/>, or back. Until every state is known, that
        /// keeps starts apart from states.
        /// </summary>
        private static int FromStartNumber(int number) => Dead - 1 - number;

        /// <summary>Returns the state after one more letter, or <see cref="Dead"/>.</summary>
        private int Step(int state, int letter)
        {
            var row = CollectionsMarshal.AsSpan(_states).Slice(state * _size, _size);
            int first = row[0];
            ReadOnlySpan<int> edits = row.Slice(1, _width);
            ReadOnlySpan<int> swaps = row[(1 + _width)..];
            int firstLive = -1;
            for (int i = 0; i < _next.Length; i++)
            {
                int best = _tooMany;
                if (first + i <= _term.Length)
                {
                    if (i < _width)
                        best = Math.Min(best, edits[i] + 1);
                    if (i > 0)
                    {
                        best = Math.Min(best, _next[i - 1] + 1);
                        best = Math.Min(best, edits[i - 1] + (_term[first + i - 1] == letter ? 0 : 1));
                        if (swaps[i - 1] < best && _term[first + i - 2] == letter)
                            best = swaps[i - 1];
                    }
                }

                _next[i] = best;
                _nextSwaps[i] = _tooMany;
                if (firstLive < 0 && best < _tooMany)
                    firstLive = i;
            }

            if (firstLive < 0)
                return Dead;

            // The letter can be the second of the next two in the term, which are then swapped if the first one follows.
            // That takes one edit more than now, and no more than changing the letter, so it is within the edits there.
            for (int i = 0; i < _width; i++)
            {
                int second = first + i + 1;
                if (second < _term.Length && _term[second] == letter && _term[second - 1] != letter)
                    _nextSwaps[i + 1] = Math.Min(edits[i] + 1, _tooMany);
            }

            MoveToFront(_next, firstLive);
            MoveToFront(_nextSwaps, firstLive);
            return FindOrAddState(first + firstLive);
        }

        private void MoveToFront(Span<int> values, int first)
        {
            values[first..].CopyTo(values);
            values[^first..].Fill(_tooMany);
        }

        private int FindOrAddState(int first)
        {
            ReadOnlySpan<int> edits = _next.AsSpan(0, _width);
            ReadOnlySpan<int> swaps = _nextSwaps.AsSpan(0, _width);
            var hash = new HashCode();
            hash.Add(first);
            hash.AddBytes(MemoryMarshal.AsBytes(edits));
            hash.AddBytes(MemoryMarshal.AsBytes(swaps));
            ref int newest = ref CollectionsMarshal.GetValueRefOrAddDefault(_newestByHash, hash.ToHashCode(), out bool exists);
            int older = exists ? newest : Dead;
            var states = CollectionsMarshal.AsSpan(_states);
            for (int state = older; state >= 0; state = _olderWithSameHash[state])
            {
                var row = states.Slice(state * _size, _size);
                if (row[0] == first && row.Slice(1, _width).SequenceEqual(edits) && row[(1 + _width)..].SequenceEqual(swaps))
                    return state;
            }

            newest = StateCount++;
            _olderWithSameHash.Add(older);
            _states.Add(first);
            _states.AddRange(edits);
            _states.AddRange(swaps);

            int whole = _term.Length - first;
            int fewest = _tooMany;
            foreach (int value in edits)
                fewest = Math.Min(fewest, value);
            Distances.Add(whole < _width ? edits[whole] : _tooMany);
            FewestEdits.Add(fewest);
            return newest;
        }
    }

    /// <summary>Rows of bytes and where they lead, one after the other.</summary>
    private sealed class Rows
    {
        internal List<int> Ends { get; } = [];
        internal List<byte> Bytes { get; } = [];
        internal List<int> Targets { get; } = [];
        internal List<int> OtherTargets { get; } = [];

        internal void Add(byte value, int target)
        {
            Bytes.Add(value);
            Targets.Add(target);
        }

        internal void End(int otherTarget)
        {
            Ends.Add(Bytes.Count);
            OtherTargets.Add(otherTarget);
        }
    }
}
