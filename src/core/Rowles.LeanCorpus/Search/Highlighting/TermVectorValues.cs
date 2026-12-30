using Rowles.LeanCorpus.Codecs.TermVectors;

namespace Rowles.LeanCorpus.Search.Highlighting;

/// <summary>Tells the values of a field apart in its term vectors.</summary>
internal static class TermVectorValues
{
    /// <summary>
    /// The positions that belong to <paramref name="text"/>. A field with several values has one set of term vectors, in
    /// which positions go on from one value to the next and offsets start again. Null when no value looks like the text.
    /// </summary>
    internal static (int First, int Last)? Find(string text, IReadOnlyList<TermVectorEntry> termVectors)
    {
        var words = CollectWordsByPosition(termVectors);
        var parts = SplitValues(text, words);

        // With one value there is nothing to choose between.
        if (parts.Count <= 1)
            return (0, int.MaxValue);

        ValuePart best = parts.MaxBy(static part => part.Likeness);
        if (!best.Found)
            return null;

        // An analyser can leave a gap inside a value, for example between sentences.
        int from = parts.IndexOf(best), to = from;
        while (from > 0 && parts[from - 1].Found && parts[from - 1].End <= parts[from].Start)
            from--;
        while (to + 1 < parts.Count && parts[to + 1].Found && parts[to + 1].Start >= parts[to].End)
            to++;
        return (parts[from].First, parts[to].Last);
    }

    private static List<(int Position, int Start, int End, string Term)> CollectWordsByPosition(IReadOnlyList<TermVectorEntry> termVectors)
    {
        var words = new List<(int Position, int Start, int End, string Term)>();
        foreach (var entry in termVectors)
        {
            if (entry.StartOffsets is null || entry.EndOffsets is null || entry.Positions is null
                || entry.StartOffsets.Length != entry.EndOffsets.Length || entry.Positions.Length != entry.StartOffsets.Length)
                continue;
            for (int i = 0; i < entry.Positions.Length; i++)
                words.Add((entry.Positions[i], entry.StartOffsets[i], entry.EndOffsets[i], entry.Term));
        }

        words.Sort(static (a, b) => a.Position != b.Position ? a.Position.CompareTo(b.Position) : a.Start.CompareTo(b.Start));
        return words;
    }

    private static List<ValuePart> SplitValues(string text, List<(int Position, int Start, int End, string Term)> words)
    {
        // Positions left free between two values, and more than the characters between two words can account for.
        const int Gap = 16;
        var parts = new List<ValuePart>();
        for (int first = 0, last; first < words.Count; first = last)
        {
            int likeness = 0, end = 0;
            bool found = false;
            for (last = first; last < words.Count; last++)
            {
                var (position, start, wordEnd, term) = words[last];
                if (last > first && (long)position - words[last - 1].Position - (start - words[last - 1].Start) > Gap)
                    break;
                end = Math.Max(end, wordEnd);
                int word = start >= 0 && wordEnd > start && wordEnd <= text.Length ? Likeness(text.AsSpan(start, wordEnd - start), term) : -1;
                likeness += word;
                found |= word > 0;
            }

            parts.Add(new ValuePart(words[first].Position, words[last - 1].Position, words[first].Start, end, likeness, found));
        }
        return parts;
    }

    /// <summary>How much a piece of the text looks like a term: most when it is the term, less for a word with that stem.</summary>
    private static int Likeness(ReadOnlySpan<char> piece, string term)
    {
        if (piece.Equals(term, StringComparison.OrdinalIgnoreCase))
            return 3;
        int shorter = Math.Min(piece.Length, term.Length), common = 0;
        while (common < shorter && char.ToUpperInvariant(piece[common]) == char.ToUpperInvariant(term[common]))
            common++;
        return 2 * common > shorter ? 2 : -1;
    }

    /// <summary>Words between two gaps, and how much they look like the text at their offsets.</summary>
    private readonly record struct ValuePart(int First, int Last, int Start, int End, int Likeness, bool Found);
}
