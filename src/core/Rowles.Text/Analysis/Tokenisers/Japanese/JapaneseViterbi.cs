using System.Runtime.CompilerServices;
using System.Globalization;
using System.Text;

namespace Rowles.LeanCorpus.Analysis.Tokenisers.Japanese;

/// <summary>
/// The least-cost lattice search shared by the Japanese and Korean tokenisers.
/// </summary>
internal static class JapaneseViterbi
{
    private const int MaximumUnknownWordLength = 1024;

    [ThreadStatic]
    private static Scratch? _threadScratch;

    internal static void Tokenise(
        ReadOnlySpan<char> input,
        JapaneseDictionary dictionary,
        ISpanTokenSink sink)
        => Tokenise(input, 0, dictionary.Lattice, sink, JapaneseTokeniser.JapaneseType, decompound: false);

    /// <summary>Tokenises <paramref name="input"/>, reporting offsets relative to <paramref name="offset"/>.</summary>
    internal static void Tokenise(
        ReadOnlySpan<char> input,
        int offset,
        LatticeDictionary dictionary,
        ISpanTokenSink sink,
        string tokenType,
        bool decompound)
    {
        var scratch = _threadScratch ??= new Scratch();
        scratch.Reset(input.Length + 1);
        int bos = scratch.AddNode(new Node(0, 0, 0, 0, -1, -1, false, 0, -1));
        scratch.Heads[0] = bos;

        var characterDefinition = dictionary.CharacterDefinition;
        bool version1 = dictionary.Version == JapaneseLanguageCodec.Version1;
        for (int position = 0; position < input.Length; position++)
        {
            if (scratch.Heads[position] < 0)
                continue;

            bool anyKnown = version1
                ? AddKnownWordsFst(input, position, dictionary, scratch)
                : AddKnownWordsKeys(input, position, dictionary, scratch);

            char first = input[position];
            bool supplementary = char.IsHighSurrogate(first)
                && position + 1 < input.Length
                && char.IsLowSurrogate(input[position + 1]);
            byte characterClass = supplementary
                ? characterDefinition.DefaultClass
                : characterDefinition.GetClass(first);
            bool invoke = !supplementary && characterDefinition.IsInvoke(first);

            if (anyKnown && !invoke)
                continue;

            int groupLength = GetUnknownLength(input, position, characterClass, supplementary, characterDefinition);
            AddUnknown(input, position, groupLength, characterClass, dictionary, scratch);

            if (!version1 && !supplementary)
            {
                // MeCab also forms unknown words of 1 to LENGTH characters of the same class.
                int maximum = characterDefinition.GetLength(characterClass);
                for (int length = 1; length <= maximum && position + length <= input.Length; length++)
                {
                    if (length > 1 && (char.IsSurrogate(input[position + length - 1])
                        || characterDefinition.GetClass(input[position + length - 1]) != characterClass))
                    {
                        break;
                    }

                    if (length != groupLength)
                        AddUnknown(input, position, length, characterClass, dictionary, scratch);
                }
            }
        }

        int best = FindBestEndNode(scratch, dictionary, input.Length);
        if (best < 0)
            throw new InvalidDataException("Japanese dictionary produced no path through the input.");

        int countBack = 0;
        for (int node = best; scratch.Nodes[node].End > 0; node = scratch.Nodes[node].Previous)
        {
            scratch.EnsureBacktraceCapacity(countBack + 1);
            scratch.Backtrace[countBack++] = node;
        }

        for (int i = countBack - 1; i >= 0; i--)
        {
            ref readonly var node = ref scratch.Nodes[scratch.Backtrace[i]];
            if (node.Punctuation)
                continue;

            if (decompound && node.DecompositionKind != 0)
                EmitDecomposition(dictionary, node, offset, sink, tokenType);
            else
                sink.Add(input[node.Start..node.End], offset + node.Start, offset + node.End, tokenType);
        }
    }

    private static void EmitDecomposition(LatticeDictionary dictionary, in Node node, int offset, ISpanTokenSink sink, string tokenType)
    {
        var data = dictionary.GetDecomposition(node.Decomposition, out int count);

        // A compound splits its own surface when the components spell it; anything else keeps the
        // whole surface's offsets, as Lucene's Nori does.
        bool split = node.DecompositionKind == LatticeDictionary.CompoundFlag;
        if (split)
        {
            int total = 0;
            int position = 0;
            for (int i = 0; i < count; i++)
            {
                int length = data[position];
                total += length;
                position += 1 + length;
            }

            split = total == node.End - node.Start;
        }

        int cursor = 0;
        int start = node.Start;
        for (int i = 0; i < count; i++)
        {
            int length = data[cursor];
            var component = data.Slice(cursor + 1, length);
            cursor += 1 + length;
            if (split)
            {
                sink.Add(component, offset + start, offset + start + length, tokenType);
                start += length;
            }
            else
            {
                sink.Add(component, offset + node.Start, offset + node.End, tokenType);
            }
        }
    }

    private static void AddUnknown(
        ReadOnlySpan<char> input,
        int position,
        int length,
        byte characterClass,
        LatticeDictionary dictionary,
        Scratch scratch)
    {
        int end = position + length;
        bool punctuation = IsPunctuation(input[position..end]);
        dictionary.GetUnknownRange(characterClass, out int start, out int count);
        for (int i = 0; i < count; i++)
            AddCandidate(scratch, dictionary, position, end, dictionary.GetUnknownEntry(start + i), punctuation);
    }

    private static bool AddKnownWordsFst(
        ReadOnlySpan<char> input,
        int start,
        LatticeDictionary dictionary,
        Scratch scratch)
    {
        var cursor = dictionary.CreateFstCursor();
        bool any = false;
        Span<byte> utf8 = stackalloc byte[4];

        for (int position = start; position < input.Length;)
        {
            int codePoint = CjkUnicode.DecodeCodePoint(input, position, out int charsConsumed);
            int byteCount = EncodeUtf8(codePoint, utf8);
            for (int i = 0; i < byteCount; i++)
            {
                if (!cursor.Move(utf8[i]))
                    return any;
            }

            position += charsConsumed;
            if (!cursor.TryGetOutput(out long rawSourceId))
                continue;
            if ((ulong)rawSourceId > int.MaxValue)
                throw new InvalidDataException("Japanese FST source id is too large.");

            AddKnownEntries(input, start, position, (int)rawSourceId, dictionary, scratch);
            any = true;
        }

        return any;
    }

    private static bool AddKnownWordsKeys(
        ReadOnlySpan<char> input,
        int start,
        LatticeDictionary dictionary,
        Scratch scratch)
    {
        var cursor = dictionary.KnownKeys.CreateCursor();
        bool any = false;
        for (int position = start; position < input.Length; position++)
        {
            if (!cursor.Move(input[position]))
                break;
            if (!cursor.TryGetMatch(out int sourceId))
                continue;

            // A word never ends inside a surrogate pair.
            if (position + 1 < input.Length && char.IsLowSurrogate(input[position + 1]) && char.IsHighSurrogate(input[position]))
                continue;

            AddKnownEntries(input, start, position + 1, sourceId, dictionary, scratch);
            any = true;
        }

        return any;
    }

    private static void AddKnownEntries(
        ReadOnlySpan<char> input,
        int start,
        int end,
        int sourceId,
        LatticeDictionary dictionary,
        Scratch scratch)
    {
        dictionary.GetKnownRange(sourceId, out int entryStart, out int entryCount);
        bool punctuation = IsPunctuation(input[start..end]);
        for (int i = 0; i < entryCount; i++)
            AddCandidate(scratch, dictionary, start, end, dictionary.GetKnownEntry(entryStart + i), punctuation);
    }

    private static void AddCandidate(
        Scratch scratch,
        LatticeDictionary dictionary,
        int start,
        int end,
        LatticeEntry entry,
        bool punctuation)
    {
        int bestPrevious = -1;
        long bestCost = long.MaxValue;
        for (int node = scratch.Heads[start]; node >= 0; node = scratch.Nodes[node].NextAtPosition)
        {
            ref readonly var previous = ref scratch.Nodes[node];
            long cost = (long)previous.Cost
                + dictionary.GetConnectionCost(previous.RightId, entry.LeftId)
                + entry.WordCost;
            if (cost < bestCost)
            {
                bestCost = cost;
                bestPrevious = node;
            }
        }

        if (bestPrevious < 0)
            return;

        int boundedCost = bestCost > int.MaxValue
            ? int.MaxValue
            : bestCost < int.MinValue
                ? int.MinValue
                : (int)bestCost;
        int index = scratch.AddNode(new Node(
            boundedCost,
            entry.RightId,
            start,
            end,
            bestPrevious,
            scratch.Heads[end],
            punctuation,
            entry.DecompositionKind,
            entry.Decomposition));
        scratch.Heads[end] = index;
    }

    private static int FindBestEndNode(
        Scratch scratch,
        LatticeDictionary dictionary,
        int end)
    {
        int best = -1;
        long bestCost = long.MaxValue;
        for (int node = scratch.Heads[end]; node >= 0; node = scratch.Nodes[node].NextAtPosition)
        {
            ref readonly var current = ref scratch.Nodes[node];
            long cost = (long)current.Cost + dictionary.GetConnectionCost(current.RightId, 0);
            if (cost < bestCost)
            {
                bestCost = cost;
                best = node;
            }
        }
        return best;
    }

    private static int GetUnknownLength(
        ReadOnlySpan<char> input,
        int start,
        byte characterClass,
        bool supplementary,
        CharacterDefinition characterDefinition)
    {
        int firstLength = supplementary ? 2 : 1;
        if (supplementary || !characterDefinition.IsGroup(input[start]))
            return firstLength;

        bool punctuation = IsPunctuation(input.Slice(start, firstLength));
        int length = firstLength;
        while (start + length < input.Length && length < MaximumUnknownWordLength)
        {
            char next = input[start + length];
            if (char.IsSurrogate(next)
                || characterDefinition.GetClass(next) != characterClass
                || IsPunctuation(input.Slice(start + length, 1)) != punctuation)
            {
                break;
            }

            length++;
        }
        return length;
    }

    internal static bool IsPunctuation(ReadOnlySpan<char> value)
    {
        for (int index = 0; index < value.Length;)
        {
            bool valid = UnicodeTokenisation.TryDecodeRuneAt(value, index, out Rune rune, out int width);
            if (valid && (Rune.IsWhiteSpace(rune) || Rune.GetUnicodeCategory(rune) is
                UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or
                UnicodeCategory.ConnectorPunctuation or UnicodeCategory.DashPunctuation or UnicodeCategory.OpenPunctuation or
                UnicodeCategory.ClosePunctuation or UnicodeCategory.InitialQuotePunctuation or UnicodeCategory.FinalQuotePunctuation or
                UnicodeCategory.OtherPunctuation))
                return true;
            index += width;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int EncodeUtf8(int codePoint, Span<byte> destination)
    {
        if (codePoint <= 0x7F)
        {
            destination[0] = (byte)codePoint;
            return 1;
        }
        if (codePoint <= 0x7FF)
        {
            destination[0] = (byte)(0xC0 | (codePoint >> 6));
            destination[1] = (byte)(0x80 | (codePoint & 0x3F));
            return 2;
        }
        if (codePoint <= 0xFFFF)
        {
            destination[0] = (byte)(0xE0 | (codePoint >> 12));
            destination[1] = (byte)(0x80 | ((codePoint >> 6) & 0x3F));
            destination[2] = (byte)(0x80 | (codePoint & 0x3F));
            return 3;
        }

        destination[0] = (byte)(0xF0 | (codePoint >> 18));
        destination[1] = (byte)(0x80 | ((codePoint >> 12) & 0x3F));
        destination[2] = (byte)(0x80 | ((codePoint >> 6) & 0x3F));
        destination[3] = (byte)(0x80 | (codePoint & 0x3F));
        return 4;
    }

    private sealed class Scratch
    {
        internal int[] Heads = [];
        internal Node[] Nodes = [];
        internal int[] Backtrace = [];
        private int _nodeCount;

        internal void Reset(int positionCount)
        {
            if (Heads.Length < positionCount)
                Heads = new int[Grow(Heads.Length, positionCount)];
            Array.Fill(Heads, -1, 0, positionCount);
            _nodeCount = 0;
        }

        internal int AddNode(in Node node)
        {
            if (Nodes.Length == _nodeCount)
                Array.Resize(ref Nodes, Grow(Nodes.Length, _nodeCount + 1));

            int index = _nodeCount++;
            Nodes[index] = node;
            return index;
        }

        internal void EnsureBacktraceCapacity(int required)
        {
            if (Backtrace.Length < required)
                Array.Resize(ref Backtrace, Grow(Backtrace.Length, required));
        }

        private static int Grow(int current, int required)
        {
            int size = Math.Max(current, 32);
            while (size < required)
                size = checked(size * 2);
            return size;
        }
    }

    private readonly record struct Node(
        int Cost,
        int RightId,
        int Start,
        int End,
        int Previous,
        int NextAtPosition,
        bool Punctuation,
        int DecompositionKind,
        int Decomposition);
}
