using System.Runtime.InteropServices;
using System.Text;

namespace Rowles.LeanCorpus.Codecs.Fst;

public sealed partial class LevenshteinAutomaton
{
    /// <summary>
    /// Finds every state the automaton needs. A state is a row of the edit distance table: for each start of the term,
    /// the edits between it and the word so far. Only starts about as long as the word can be within the allowed edits,
    /// so a state keeps the length of the first of those, and the edits from there on.
    /// </summary>
    private sealed class Compiler
    {
        // No letter has this value.
        private const int AnyOtherLetter = -1;

        private readonly int[] _term;
        private readonly int _tooMany;
        private readonly int _width;

        // A state takes one number for the first length, then one for the edits at each length.
        private readonly List<int> _states = [];
        private readonly Dictionary<int, int> _newestByHash = [];
        private readonly List<int> _olderWithSameHash = [];
        private readonly int[] _next;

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
            _next = new int[_width + 1];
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
        /// next letters of the starts that are still within the edits.
        /// </summary>
        private void FindSpecialLetters(int state, int other)
        {
            _special.Clear();
            int row = state * (_width + 1);
            int first = _states[row];
            for (int i = 0; i < _width && first + i < _term.Length; i++)
            {
                int letter = _term[first + i];
                if (_states[row + 1 + i] == _tooMany || IsSpecial(letter))
                    continue;
                int target = Step(state, letter);
                if (target != other)
                    _special.Add((letter, target));
            }

            // The bytes of UTF-8 have the same order as the letters.
            _special.Sort(static (a, b) => a.Letter.CompareTo(b.Letter));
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
            var row = CollectionsMarshal.AsSpan(_states).Slice(state * (_width + 1), _width + 1);
            int first = row[0];
            ReadOnlySpan<int> edits = row[1..];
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
                    }
                }

                _next[i] = best;
                if (firstLive < 0 && best < _tooMany)
                    firstLive = i;
            }

            if (firstLive < 0)
                return Dead;
            if (firstLive > 0)
            {
                _next.AsSpan(firstLive).CopyTo(_next);
                _next.AsSpan(_next.Length - firstLive).Fill(_tooMany);
            }

            return FindOrAddState(first + firstLive);
        }

        private int FindOrAddState(int first)
        {
            ReadOnlySpan<int> edits = _next.AsSpan(0, _width);
            var hash = new HashCode();
            hash.Add(first);
            hash.AddBytes(MemoryMarshal.AsBytes(edits));
            ref int newest = ref CollectionsMarshal.GetValueRefOrAddDefault(_newestByHash, hash.ToHashCode(), out bool exists);
            int older = exists ? newest : Dead;
            var states = CollectionsMarshal.AsSpan(_states);
            for (int state = older; state >= 0; state = _olderWithSameHash[state])
            {
                var row = states.Slice(state * (_width + 1), _width + 1);
                if (row[0] == first && row[1..].SequenceEqual(edits))
                    return state;
            }

            newest = StateCount++;
            _olderWithSameHash.Add(older);
            _states.Add(first);
            _states.AddRange(edits);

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
