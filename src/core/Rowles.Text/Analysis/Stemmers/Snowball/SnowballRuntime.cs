// Ported from the Snowball 3.2.0 C# runtime (csharp/Snowball/Stemmer.cs).
//
// Copyright (c) 2001, Dr Martin Porter
// Copyright (c) 2002, Richard Boulton
// Copyright (c) 2015, Cesar Souza
// Copyright (c) 2018-2026, Olly Betts
// All rights reserved.
//
// Redistribution and use in source and binary forms, with or without
// modification, are permitted provided that the following conditions are met:
//
//    1. Redistributions of source code must retain the above copyright notice,
//       this list of conditions and the following disclaimer.
//    2. Redistributions in binary form must reproduce the above copyright
//       notice, this list of conditions and the following disclaimer in the
//       documentation and/or other materials provided with the distribution.
//    3. Neither the name of the Snowball project nor the names of its contributors
//       may be used to endorse or promote products derived from this software
//       without specific prior written permission.
//
// THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS"
// AND ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE
// IMPLIED WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
// DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT OWNER OR CONTRIBUTORS BE LIABLE
// FOR ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL
// DAMAGES (INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR
// SERVICES; LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER
// CAUSED AND ON ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY,
// OR TORT (INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE
// OF THIS SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace Rowles.LeanCorpus.Analysis.Stemmers.Snowball;

/// <summary>
/// The Snowball string-processing environment over a reusable character buffer. Generated algorithm
/// classes derive from this and call its operations exactly as the reference runtime's
/// <c>StringBuilder</c>-based <c>Stemmer</c> class, so their bodies stay unchanged.
/// </summary>
/// <remarks>
/// Each operation gives what the reference runtime gives. The storage differs, and so does the way to look up the
/// tables and the groups of letters, which takes most of the time (see <see cref="SnowballAmongTree"/> and
/// <see cref="SnowballGroup"/>). An instance holds per-word state and is never shared between threads: <see cref="SnowballPort"/>
/// owns one instance per algorithm per thread. The member names follow the reference runtime so
/// the generated code compiles without renaming.
/// </remarks>
[SuppressMessage("Naming", "IDE1006:Naming Styles", Justification = "Names match the Snowball runtime that generated code calls.")]
[SuppressMessage("Major Code Smell", "S100:Methods and properties should be named in PascalCase", Justification = "Names match the Snowball runtime that generated code calls.")]
[SuppressMessage("Minor Code Smell", "S2357:Fields should be private", Justification = "Generated algorithms read and write the Snowball cursor fields directly.")]
internal abstract class SnowballRuntime
{
    // Buffers above this size are released after a word so one very long token does not pin memory.
    private const int RetainedCapacity = 1024;
    private const int InitialCapacity = 64;

    private char[] _buffer = new char[InitialCapacity];
    private int _length;
    private SnowballGroup[] _groups = [];
    private readonly SnowballRecentStems _recent = new();

    /// <summary>Current position.</summary>
    protected int cursor;

    /// <summary>End of the region being processed.</summary>
    protected int limit;

    /// <summary>Start of the region being processed backwards.</summary>
    protected int limit_backward;

    /// <summary>Start of the current slice.</summary>
    protected int bra;

    /// <summary>End of the current slice.</summary>
    protected int ket;

    /// <summary>The number of the condition that <see cref="among_condition"/> tests.</summary>
    protected int af;

    /// <summary>The length of the word being stemmed (the reference runtime's <c>current.Length</c>).</summary>
    protected int CurrentLength => _length;

    /// <summary>The stemmed word after <see cref="Run"/>.</summary>
    internal ReadOnlySpan<char> Result => _buffer.AsSpan(0, _length);

    /// <summary>Loads <paramref name="word"/> and resets all runtime and algorithm state.</summary>
    internal void Load(ReadOnlySpan<char> word)
    {
        // The previous word's contents are discarded, so nothing is copied when the buffer changes.
        _length = 0;
        EnsureCapacity(word.Length);
        word.CopyTo(_buffer);
        _length = word.Length;

        // As the reference setBufferContents.
        limit_backward = bra = ket = cursor = 0;
        limit = _length;
        ResetState();
    }

    /// <summary>
    /// Releases a buffer that grew past the retained size, once the caller has copied the result, so
    /// one very long token does not stay pinned until the thread's next word.
    /// </summary>
    internal void Release()
    {
        _length = 0;
        if (_buffer.Length > RetainedCapacity)
            _buffer = new char[InitialCapacity];
    }

    /// <summary>The stem of <paramref name="word"/>, valid until the next call or <see cref="Release"/>.</summary>
    internal ReadOnlySpan<char> StemOf(ReadOnlySpan<char> word)
    {
        if (_recent.TryFind(word, out var stem))
            return stem;

        Load(word);
        Run();
        _recent.Keep(word, Result);
        return Result;
    }

    /// <summary>Runs the algorithm over the loaded word.</summary>
    internal void Run() => stem();

    /// <summary>Clears algorithm state kept in instance fields, so every word starts afresh.</summary>
    protected virtual void ResetState()
    {
    }

    /// <summary>
    /// Tests the condition of a matched table entry. Takes the place of the callback that the reference runtime passes
    /// to <c>find_among</c>, which would allocate for every word.
    /// </summary>
    protected virtual bool among_condition() => throw new InvalidOperationException("The algorithm has no conditions.");

    /// <summary>The generated algorithm.</summary>
    protected abstract bool stem();

    /// <summary>Tests whether the current character is in the group <paramref name="s"/>, moving forward.</summary>
    protected int in_grouping(string s, int min, int max, bool repeat)
    {
        SnowballGroup group = GroupOf(s, min, max);
        do
        {
            if (cursor >= limit)
                return -1;
            if (!group.Contains(_buffer[cursor]))
                return 1;
            cursor++;
        }
        while (repeat);

        return 0;
    }

    /// <summary>Tests whether the previous character is in the group <paramref name="s"/>, moving backward.</summary>
    protected int in_grouping_b(string s, int min, int max, bool repeat)
    {
        SnowballGroup group = GroupOf(s, min, max);
        do
        {
            if (cursor <= limit_backward)
                return -1;
            if (!group.Contains(_buffer[cursor - 1]))
                return 1;
            cursor--;
        }
        while (repeat);

        return 0;
    }

    /// <summary>Tests whether the current character is outside the group <paramref name="s"/>, moving forward.</summary>
    protected int out_grouping(string s, int min, int max, bool repeat)
    {
        SnowballGroup group = GroupOf(s, min, max);
        do
        {
            if (cursor >= limit)
                return -1;
            if (group.Contains(_buffer[cursor]))
                return 1;
            cursor++;
        }
        while (repeat);

        return 0;
    }

    /// <summary>Tests whether the previous character is outside the group <paramref name="s"/>, moving backward.</summary>
    protected int out_grouping_b(string s, int min, int max, bool repeat)
    {
        SnowballGroup group = GroupOf(s, min, max);
        do
        {
            if (cursor <= limit_backward)
                return -1;
            if (group.Contains(_buffer[cursor - 1]))
                return 1;
            cursor--;
        }
        while (repeat);

        return 0;
    }

    /// <summary>
    /// Finds the prepared form of a group. The generated code passes the same few constants every time, so they are told
    /// apart by reference.
    /// </summary>
    private SnowballGroup GroupOf(string characters, int min, int max)
    {
        foreach (SnowballGroup group in _groups)
        {
            if (group.IsFor(characters, min, max))
                return group;
        }

        var added = new SnowballGroup(characters, min, max);
        _groups = [.. _groups, added];
        return added;
    }

    /// <summary>Matches <paramref name="s"/> at the cursor and moves past it.</summary>
    protected bool eq_s(string s)
    {
        if (limit - cursor < s.Length)
            return false;

        for (int i = 0; i != s.Length; i++)
        {
            if (_buffer[cursor + i] != s[i])
                return false;
        }

        cursor += s.Length;
        return true;
    }

    /// <summary>Matches <paramref name="s"/> before the cursor and moves back over it.</summary>
    protected bool eq_s_b(string s) => eq_s_b(s.AsSpan());

    /// <summary>Matches the contents of <paramref name="s"/> before the cursor and moves back over it.</summary>
    protected bool eq_s_b(SnowballSlice s) => eq_s_b(s.Span);

    private bool eq_s_b(ReadOnlySpan<char> s)
    {
        if (cursor - limit_backward < s.Length)
            return false;

        for (int i = 0; i != s.Length; i++)
        {
            if (_buffer[cursor - s.Length + i] != s[i])
                return false;
        }

        cursor -= s.Length;
        return true;
    }

    /// <summary>Finds the longest entry of <paramref name="v"/> at the cursor, moving forward.</summary>
    protected int find_among(SnowballAmong[] v)
    {
        int c = cursor;
        int i = v[0].TreeOf(v, backward: false).FindForward(_buffer.AsSpan(c, Math.Max(0, limit - c)));
        while (i >= 0)
        {
            SnowballAmong w = v[i];
            cursor = c + w.SearchString.Length;
            if (w.Condition == 0)
                return w.Result;

            af = w.Condition;
            if (among_condition())
            {
                cursor = c + w.SearchString.Length;
                return w.Result;
            }

            i = w.MatchIndex;
        }

        return 0;
    }

    /// <summary>Finds the longest entry of <paramref name="v"/> ending at the cursor, moving backward.</summary>
    protected int find_among_b(SnowballAmong[] v)
    {
        int c = cursor;
        int i = v[0].TreeOf(v, backward: true).FindBackward(_buffer.AsSpan(limit_backward, Math.Max(0, c - limit_backward)));
        while (i >= 0)
        {
            SnowballAmong w = v[i];
            cursor = c - w.SearchString.Length;
            if (w.Condition == 0)
                return w.Result;

            af = w.Condition;
            if (among_condition())
            {
                cursor = c - w.SearchString.Length;
                return w.Result;
            }

            i = w.MatchIndex;
        }

        return 0;
    }

    /// <summary>Replaces <c>[c_bra, c_ket)</c> with <paramref name="s"/> and adjusts the limit and cursor.</summary>
    protected int replace_s(int c_bra, int c_ket, ReadOnlySpan<char> s)
    {
        int adjustment = s.Length - (c_ket - c_bra);
        Replace(c_bra, c_ket, s);
        limit += adjustment;
        if (cursor >= c_ket)
            cursor += adjustment;
        else if (cursor > c_bra)
            cursor = c_bra;
        return adjustment;
    }

    /// <summary>Checks that the slice is within the buffer.</summary>
    protected void slice_check()
    {
        Debug.Assert(bra >= 0);
        Debug.Assert(bra <= ket);
        Debug.Assert(ket <= limit);
        Debug.Assert(limit <= _length);
    }

    /// <summary>Replaces the slice with <paramref name="s"/>.</summary>
    protected void slice_from(string s)
    {
        slice_check();
        replace_s(bra, ket, s);
        ket = bra + s.Length;
    }

    /// <summary>Deletes the slice.</summary>
    protected void slice_del() => slice_from(string.Empty);

    /// <summary>Inserts <paramref name="s"/> in place of <c>[c_bra, c_ket)</c>, keeping the slice in step.</summary>
    protected void insert(int c_bra, int c_ket, string s) => insert(c_bra, c_ket, s.AsSpan());

    /// <summary>Inserts the contents of <paramref name="s"/> in place of <c>[c_bra, c_ket)</c>, keeping the slice in step.</summary>
    protected void insert(int c_bra, int c_ket, SnowballSlice s) => insert(c_bra, c_ket, s.Span);

    private void insert(int c_bra, int c_ket, ReadOnlySpan<char> s)
    {
        int adjustment = replace_s(c_bra, c_ket, s);
        if (c_bra <= bra) bra += adjustment;
        if (c_bra <= ket) ket += adjustment;
    }

    /// <summary>Copies the slice into <paramref name="s"/>.</summary>
    protected void slice_to(SnowballSlice s)
    {
        slice_check();
        s.Set(_buffer.AsSpan(bra, ket - bra));
    }

    private void Replace(int start, int end, ReadOnlySpan<char> text)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfLessThan(end, start);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(end, _length);

        int newLength = _length - (end - start) + text.Length;
        EnsureCapacity(newLength);
        int tail = _length - end;
        if (tail > 0)
            Array.Copy(_buffer, end, _buffer, start + text.Length, tail);
        text.CopyTo(_buffer.AsSpan(start));
        _length = newLength;
    }

    private void EnsureCapacity(int required)
    {
        if (required <= _buffer.Length)
            return;
        int capacity = Math.Max(required, _buffer.Length * 2);
        var grown = new char[capacity];
        _buffer.AsSpan(0, _length).CopyTo(grown);
        _buffer = grown;
    }
}

/// <summary>An entry of a Snowball <c>among</c> table. Immutable and shared by all instances.</summary>
internal sealed class SnowballAmong(string searchString, int matchIndex, int result, int condition = 0)
{
    /// <summary>The string to match.</summary>
    public string SearchString { get; } = searchString;

    /// <summary>The index of the longest entry that is a prefix (or suffix) of this one, or -1.</summary>
    public int MatchIndex { get; } = matchIndex;

    /// <summary>The value returned when this entry matches.</summary>
    public int Result { get; } = result;

    /// <summary>The number of the condition that must hold as well, or 0 for none.</summary>
    public int Condition { get; } = condition;

    private SnowballAmongTree? _tree;

    /// <summary>
    /// The tree for a table, kept by its first entry. Two threads may both build it, with the same result. The generated
    /// code reads each table in one direction only.
    /// </summary>
    public SnowballAmongTree TreeOf(SnowballAmong[] table, bool backward)
    {
        SnowballAmongTree tree = Volatile.Read(ref _tree) ?? Build(table, backward);
        Debug.Assert(tree.Backward == backward);
        return tree;
    }

    private SnowballAmongTree Build(SnowballAmong[] table, bool backward)
    {
        var tree = new SnowballAmongTree(table, backward);
        Volatile.Write(ref _tree, tree);
        return tree;
    }
}

/// <summary>
/// The strings of an <c>among</c> table as a tree of letters, from the first letter on, or from the last one when the
/// table is read backwards. Most words leave it at the first letter.
/// </summary>
internal sealed class SnowballAmongTree
{
    private const int None = -1;

    // The children of a node are next to each other, and the letter of each is at the same index.
    private readonly Node[] _nodes;
    private readonly char[] _letters;

    // The children of the root, by letter. 0 is the root itself, so it means there is none.
    private readonly ushort[] _first;
    private readonly char _firstLetter;

    public SnowballAmongTree(SnowballAmong[] table, bool backward)
    {
        Backward = backward;
        int size = 1;
        foreach (SnowballAmong entry in table)
            size += entry.SearchString.Length;

        // First a tree in which each node points to a child and to a sibling, where 0 means there is none.
        var letters = new char[size];
        var child = new int[size];
        var sibling = new int[size];
        var entries = new int[size];
        Array.Fill(entries, None);
        int count = 1;
        for (int index = 0; index < table.Length; index++)
        {
            string text = table[index].SearchString;
            int node = 0;
            for (int read = 0; read < text.Length; read++)
            {
                char letter = text[backward ? text.Length - 1 - read : read];
                int found = child[node];
                while (found != 0 && letters[found] != letter)
                    found = sibling[found];
                if (found == 0)
                {
                    found = count++;
                    letters[found] = letter;
                    sibling[found] = child[node];
                    child[node] = found;
                }

                node = found;
            }

            entries[node] = index;
        }

        // Then the same nodes in an order that puts children next to each other.
        _nodes = new Node[count];
        _letters = new char[count];
        var order = new int[count];
        int next = 1;
        for (int i = 0; i < count; i++)
        {
            int children = next;
            for (int found = child[order[i]]; found != 0; found = sibling[found])
            {
                _letters[next] = letters[found];
                order[next++] = found;
            }

            _nodes[i] = new Node(children, next - children, entries[order[i]]);
        }

        ReadOnlySpan<char> starts = _letters.AsSpan(_nodes[0].Children, _nodes[0].Count);
        _first = [];
        if (starts.IsEmpty)
            return;

        char last = starts[0];
        _firstLetter = starts[0];
        foreach (char letter in starts)
        {
            _firstLetter = (char)Math.Min(_firstLetter, letter);
            last = (char)Math.Max(last, letter);
        }

        _first = new ushort[last - _firstLetter + 1];
        for (int i = 0; i < starts.Length; i++)
            _first[starts[i] - _firstLetter] = checked((ushort)(_nodes[0].Children + i));
    }

    public bool Backward { get; }

    /// <summary>The index of the longest entry that <paramref name="text"/> starts with, or -1.</summary>
    public int FindForward(ReadOnlySpan<char> text)
    {
        int found = _nodes[0].Entry;
        int node = text.IsEmpty ? 0 : First(text[0]);
        for (int read = 1; node != 0; read++)
        {
            ref readonly Node current = ref _nodes[node];
            if (current.Entry != None)
                found = current.Entry;
            node = read < text.Length ? Next(current, text[read]) : 0;
        }

        return found;
    }

    /// <summary>The index of the longest entry that <paramref name="text"/> ends with, or -1.</summary>
    public int FindBackward(ReadOnlySpan<char> text)
    {
        int found = _nodes[0].Entry;
        int node = text.IsEmpty ? 0 : First(text[^1]);
        for (int left = text.Length - 2; node != 0; left--)
        {
            ref readonly Node current = ref _nodes[node];
            if (current.Entry != None)
                found = current.Entry;
            node = left >= 0 ? Next(current, text[left]) : 0;
        }

        return found;
    }

    private int First(char letter)
    {
        int index = letter - _firstLetter;
        return (uint)index < (uint)_first.Length ? _first[index] : 0;
    }

    private int Next(in Node node, char letter)
    {
        int index = _letters.AsSpan(node.Children, node.Count).IndexOf(letter);
        return index < 0 ? 0 : node.Children + index;
    }

    /// <summary>A letter of the tree.</summary>
    /// <param name="Children">Where its children begin.</param>
    /// <param name="Count">How many children it has.</param>
    /// <param name="Entry">The entry of the table that ends here, or -1.</param>
    private readonly record struct Node(int Children, int Count, int Entry);
}

/// <summary>
/// Remembers the stems of words that were just seen. A text uses few different words, and running the algorithm takes
/// far longer than looking a word up. A stem depends on nothing but its word, so this never changes a result.
/// </summary>
internal sealed class SnowballRecentStems
{
    // Two thirds of the words in an encyclopedia are found with this many, for 256 KB on each thread that stems a lot.
    internal const int Slots = 4_096;

    // A slot has the two lengths and then the two texts. Longer words are rare, and are not kept.
    internal const int MaxLength = 15;
    private const int SlotSize = 2 + (2 * MaxLength);

    // A thread that only prepares a query stems a few words, and does not need the memory.
    internal const int WordsBeforeUse = 256;

    private char[]? _slots;
    private int _seen;
    private int _slot;

    /// <summary>Finds the stem of <paramref name="word"/>, and otherwise the place for <see cref="Keep"/>.</summary>
    public bool TryFind(ReadOnlySpan<char> word, out ReadOnlySpan<char> stem)
    {
        stem = default;
        _slot = -1;
        if (word.Length is 0 or > MaxLength || (_slots is null && !Begin()))
            return false;

        uint hash = (uint)word.Length;
        foreach (char letter in word)
            hash = (hash ^ letter) * 0x9E3779B1;
        _slot = (int)((hash ^ (hash >> 15)) % Slots) * SlotSize;
        ReadOnlySpan<char> slot = _slots.AsSpan(_slot, SlotSize);
        if (slot[0] != word.Length || !slot.Slice(2, word.Length).SequenceEqual(word))
            return false;

        stem = slot.Slice(2 + MaxLength, slot[1]);
        return true;
    }

    /// <summary>Keeps the stem of the word that was looked for last, in place of another word.</summary>
    public void Keep(ReadOnlySpan<char> word, ReadOnlySpan<char> stem)
    {
        if (_slot < 0 || stem.Length > MaxLength)
            return;

        Span<char> slot = _slots.AsSpan(_slot, SlotSize);
        slot[0] = (char)word.Length;
        slot[1] = (char)stem.Length;
        word.CopyTo(slot[2..]);
        stem.CopyTo(slot[(2 + MaxLength)..]);
    }

    private bool Begin()
    {
        if (++_seen <= WordsBeforeUse)
            return false;
        _slots = new char[Slots * SlotSize];
        return true;
    }
}

/// <summary>A group of letters, such as the vowels, with one bit for each letter.</summary>
internal sealed class SnowballGroup
{
    private readonly string _characters;
    private readonly int _min;
    private readonly int _max;
    private readonly ulong[] _bits;

    public SnowballGroup(string characters, int min, int max)
    {
        _characters = characters;
        _min = min;
        _max = max;
        _bits = new ulong[((max - min) >> 6) + 1];
        foreach (char letter in characters)
        {
            // The reference runtime checks the range first, so a letter outside it is not in the group.
            if (letter >= min && letter <= max)
                _bits[(letter - min) >> 6] |= 1UL << (letter - min);
        }
    }

    public bool IsFor(string characters, int min, int max) => ReferenceEquals(_characters, characters) && _min == min && _max == max;

    public bool Contains(char letter)
    {
        int index = letter - _min;
        return (uint)(index >> 6) < (uint)_bits.Length && (_bits[index >> 6] >> index & 1) != 0;
    }
}

/// <summary>
/// A reusable character buffer for a Snowball string variable, replacing the reference
/// runtime's <c>StringBuilder</c> so slices can be saved and reinserted without allocating.
/// </summary>
internal sealed class SnowballSlice
{
    private char[] _chars = new char[16];
    private int _length;

    /// <summary>The current contents.</summary>
    public ReadOnlySpan<char> Span => _chars.AsSpan(0, _length);

    /// <summary>Replaces the contents with <paramref name="value"/>.</summary>
    public void Set(ReadOnlySpan<char> value)
    {
        if (value.Length > _chars.Length)
            _chars = new char[Math.Max(value.Length, _chars.Length * 2)];
        value.CopyTo(_chars);
        _length = value.Length;
    }

    /// <summary>Empties the buffer.</summary>
    public void Clear() => _length = 0;
}
