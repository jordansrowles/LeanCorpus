using System.Runtime.InteropServices;

namespace Rowles.LeanCorpus.Analysis.Folding;

/// <summary>
/// The result of a folding for every single character, looked up in two steps. A text with a character that depends
/// on the ones around it goes through <see cref="FoldingRules"/> instead.
/// </summary>
internal sealed class FoldingTable
{
    private const int BlockBits = 7;
    private const int BlockSize = 1 << BlockBits;

    // What a table entry says. Higher values are places in the list of replacements.
    private const ushort Unchanged = 0;
    private const ushort InContext = 1;
    private const ushort Mark = 2;
    private const ushort FirstReplacement = 3;
    private const ushort Removed = FirstReplacement;

    [ThreadStatic]
    private static List<int>? t_letters;

    [ThreadStatic]
    private static List<int>? t_folded;

    private readonly FoldingRules _rules;
    private readonly ushort[] _blocks = new ushort[0x110000 >> BlockBits];
    private readonly ushort[] _entries;
    private readonly string[] _replacements;

    public FoldingTable(FoldingRules rules)
    {
        _rules = rules;
        var entries = new List<ushort>(new ushort[BlockSize]);
        var replacements = new Dictionary<string, int>(StringComparer.Ordinal) { [string.Empty] = 0 };
        foreach (int character in UnicodeFolding.GetContextual())
        {
            ushort entry = Unchanged;
            if (rules.IsAlwaysRemoved(character))
                entry = Removed;
            else if (rules.DependsOnContext(character))
                entry = InContext;
            else if (UnicodeFolding.CombiningClass(character) != 0)
                entry = Mark;
            Set(entries, character, entry);
        }
        if (rules.IsAlwaysRemoved(FoldingRules.Tatweel))
            Set(entries, FoldingRules.Tatweel, Removed);

        var input = new List<int>(1);
        var output = new List<int>();
        foreach (int character in rules.GetChanging())
        {
            input.Clear();
            input.Add(character);
            output.Clear();
            rules.Fold(input, output);
            Set(entries, character, Describe(character, output, replacements));
        }
        _entries = [.. entries];
        _replacements = new string[replacements.Count];
        foreach (var (text, place) in replacements)
            _replacements[place] = text;
    }

    private void Set(List<ushort> entries, int character, ushort entry)
    {
        ref ushort block = ref _blocks[character >> BlockBits];
        if (block == 0)
        {
            if (entry == Unchanged)
                return;
            block = (ushort)(entries.Count >> BlockBits);
            CollectionsMarshal.SetCount(entries, entries.Count + BlockSize);
            CollectionsMarshal.AsSpan(entries)[^BlockSize..].Clear();
        }
        entries[(block << BlockBits) + (character & (BlockSize - 1))] = entry;
    }

    /// <summary>Appends the folded text and returns true, or returns false when the text stays as it is.</summary>
    public bool TryFold(ReadOnlySpan<char> text, scoped ref FoldingBuffer output)
    {
        int position = text.IndexOfAnyExceptInRange('\0', '\x7F');
        if (position < 0)
            return false;

        int copied = 0;
        bool afterMark = false;
        while (position < text.Length)
        {
            int character = ReadCharacter(text, position, out int width);
            ushort entry = character < 0 ? Unchanged : _entries[(_blocks[character >> BlockBits] << BlockBits) + (character & (BlockSize - 1))];
            // Two marks after each other may be in the wrong order.
            if (entry == InContext || (entry == Mark && afterMark))
                return TryFoldInContext(text, ref output);
            afterMark = entry == Mark || (afterMark && entry == Removed);
            if (entry >= FirstReplacement)
            {
                output.Append(text[copied..position]);
                output.Append(_replacements[entry - FirstReplacement]);
                copied = position + width;
            }
            position += width;
        }
        if (copied == 0)
            return false;
        output.Append(text[copied..]);
        // A text of vowel marks only stays, because an empty word would match other empty words.
        return output.Length > 0;
    }

    private bool TryFoldInContext(ReadOnlySpan<char> text, scoped ref FoldingBuffer output)
    {
        output.Clear();
        List<int> letters = t_letters ??= [];
        List<int> folded = t_folded ??= [];
        letters.Clear();
        folded.Clear();
        for (int position = 0; position <= text.Length;)
        {
            int width = 1;
            int character = position < text.Length ? ReadCharacter(text, position, out width) : -1;
            if (character >= 0)
            {
                letters.Add(character);
                position += width;
                continue;
            }
            // Half of a surrogate pair is kept, and the text on each side is folded by itself.
            _rules.Fold(letters, folded);
            foreach (int letter in folded)
                output.AppendCodePoint(letter);
            letters.Clear();
            folded.Clear();
            if (position < text.Length)
                output.Append(text[position]);
            position++;
        }
        return output.Length > 0 && !output.Written.SequenceEqual(text);
    }

    /// <summary>The character at a position, or -1 for half of a surrogate pair.</summary>
    internal static int ReadCharacter(ReadOnlySpan<char> text, int position, out int width)
    {
        char first = text[position];
        width = 1;
        if (!char.IsSurrogate(first))
            return first;
        if (!char.IsHighSurrogate(first) || position + 1 == text.Length || !char.IsLowSurrogate(text[position + 1]))
            return -1;
        width = 2;
        return char.ConvertToUtf32(first, text[position + 1]);
    }

    private static ushort Describe(int character, List<int> output, Dictionary<string, int> replacements)
    {
        if (output.Count == 1 && output[0] == character)
            return Unchanged;

        // What follows may have to join or change places with the end of the replacement, or the other way round.
        var text = new FoldingBuffer(stackalloc char[32]);
        foreach (int letter in output)
        {
            if (UnicodeFolding.IsJoining(letter) || UnicodeFolding.CombiningClass(letter) != 0)
                return InContext;
            text.AppendCodePoint(letter);
        }
        string replacement = text.Written.ToString();
        text.Dispose();
        if (!replacements.TryGetValue(replacement, out int place))
            replacements.Add(replacement, place = replacements.Count);
        return (ushort)(FirstReplacement + place);
    }
}
