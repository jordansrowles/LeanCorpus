using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Codecs.TermVectors;

namespace Rowles.LeanCorpus.Search.Highlighting;

/// <summary>
/// Extracts highlighted text snippets using pre-computed term vector offsets
/// and a <see cref="FieldQuery"/> that carries per-term phrase position constraints.
/// </summary>
/// <remarks>
/// Unlike <see cref="Highlighter"/>, this class does not re-analyse the stored
/// text when term vector offsets are available. It uses
/// <see cref="TermVectorEntry.StartOffsets"/> / <see cref="TermVectorEntry.EndOffsets"/>
/// to locate terms directly in the original text and validates phrase-position
/// constraints against the term vector's position data.
/// <para>
/// When there are no term vectors, or they lack offsets, it does the same as <see cref="Highlighter"/>. Pass the
/// analyser of the field if that should work for stemmed words too.
/// </para>
/// <inheritdoc cref="IHighlighter" path="/remarks"/>
/// </remarks>
public sealed class TermVectorHighlighter : IHighlighter
{
    private readonly string _preTag;
    private readonly string _postTag;
    private readonly Highlighter _fallback;

    /// <summary>Initialises a new <see cref="TermVectorHighlighter"/> with the given highlight tags.</summary>
    /// <param name="preTag">Opening highlight tag, e.g. "&lt;b&gt;" or "&lt;em&gt;".</param>
    /// <param name="postTag">Closing highlight tag, e.g. "&lt;/b&gt;" or "&lt;/em&gt;".</param>
    public TermVectorHighlighter(string preTag = "<b>", string postTag = "</b>")
    {
        _preTag = preTag;
        _postTag = postTag;
        _fallback = new Highlighter(preTag, postTag);
    }

    /// <summary>
    /// Initialises a new <see cref="TermVectorHighlighter"/> that analyses the text when there are no term vectors
    /// with offsets.
    /// </summary>
    /// <param name="preTag">Opening highlight tag, e.g. "&lt;b&gt;" or "&lt;em&gt;".</param>
    /// <param name="postTag">Closing highlight tag, e.g. "&lt;/b&gt;" or "&lt;/em&gt;".</param>
    /// <param name="fallbackAnalyser">The analyser of the field, or <see langword="null"/> for none. See <see cref="Highlighter"/>.</param>
    public TermVectorHighlighter(string preTag, string postTag, IAnalyser? fallbackAnalyser)
    {
        _preTag = preTag;
        _postTag = postTag;
        _fallback = new Highlighter(preTag, postTag, fallbackAnalyser);
    }

    /// <summary>
    /// Returns the best snippet from <paramref name="text"/> containing highlighted
    /// occurrences of the query terms described by <paramref name="fieldQuery"/>,
    /// using <paramref name="termVectors"/> to locate term positions and offsets.
    /// Terms and phrase constraints are resolved across all fields referenced by the query.
    /// </summary>
    /// <param name="text">The stored field text to highlight.</param>
    /// <param name="fieldQuery">Pre-flattened query with per-field term and phrase-position data.</param>
    /// <param name="termVectors">Term vector entries for the document and field.</param>
    /// <param name="maxSnippetLength">Maximum number of characters taken from the text. Tags and ellipses are added to them.</param>
    /// <returns>A snippet of <paramref name="text"/> with matching terms wrapped in highlight tags.</returns>
    public string GetBestFragment(
        string text,
        FieldQuery fieldQuery,
        IReadOnlyList<TermVectorEntry> termVectors,
        int maxSnippetLength = 200)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxSnippetLength);
        if (string.IsNullOrEmpty(text) || termVectors.Count == 0)
            return Snippet.Truncate(text, maxSnippetLength);

        // Build a combined view across all fields.
        var allTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in fieldQuery.Fields)
            allTerms.UnionWith(fieldQuery.GetTerms(field));

        if (allTerms.Count == 0)
            return Snippet.Truncate(text, maxSnippetLength);

        // Collect matches from term vectors, leaving out phrase terms that are not part of their phrase.
        (int First, int Last)? value = TermVectorValues.Find(text, termVectors);
        if (value is null)
            return _fallback.GetBestFragment(text, allTerms, fieldQuery.Patterns, maxSnippetLength);
        var matches = CollectMatches(text, termVectors, allTerms, fieldQuery, value.Value, out bool hasOffsets);
        if (!hasOffsets)
            return _fallback.GetBestFragment(text, allTerms, fieldQuery.Patterns, maxSnippetLength);

        if (matches.Count == 0)
            return Snippet.Truncate(text, maxSnippetLength);

        // Sort by character start.
        matches.Sort(static (a, b) => a.Start.CompareTo(b.Start));

        // Scan text for natural boundaries.
        var boundaries = ScanBoundaries(text);

        // Score sliding windows.
        var window = ScoreWindows(text, matches, boundaries, maxSnippetLength);

        // Build the highlighted snippet.
        return Snippet.Build(text, matches, window, _preTag, _postTag);
    }

    /// <inheritdoc />
    public string GetBestFragment(string text, Query query,
        IReadOnlyList<TermVectorEntry>? termVectors = null,
        int maxSnippetLength = 200)
    {
        if (termVectors is null || termVectors.Count == 0)
            return _fallback.GetBestFragment(text, query, termVectors, maxSnippetLength);
        var fieldQuery = new FieldQuery(query);
        return GetBestFragment(text, fieldQuery, termVectors, maxSnippetLength);
    }

    #region Step 1: Collect matches from term vectors

    private static List<(int Start, int End)> CollectMatches(
        string text,
        IReadOnlyList<TermVectorEntry> termVectors,
        HashSet<string> allTerms,
        FieldQuery fieldQuery,
        (int First, int Last) value,
        out bool hasOffsets)
    {
        var matches = new List<(int Start, int End)>();
        hasOffsets = false;
        bool isAnyPlaceKnown = false;
        bool isMatchWithoutPlace = false;
        var phrasePositions = FindPhrasePositions(termVectors, fieldQuery);
        var standalone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in fieldQuery.Fields)
            standalone.UnionWith(fieldQuery.GetTerms(field).Where(term => fieldQuery.GetPhrasePositions(field, term) is null));

        foreach (var entry in termVectors)
        {
            bool hasPlaces = entry.StartOffsets is not null && entry.EndOffsets is not null && entry.Positions is not null
                && entry.StartOffsets.Length == entry.EndOffsets.Length && entry.Positions.Length == entry.StartOffsets.Length;
            isAnyPlaceKnown |= hasPlaces;

            bool isPatternMatch = TermPattern.AnyMatches(fieldQuery.Patterns, entry.Term);
            if (!isPatternMatch && !allTerms.Contains(entry.Term))
                continue;
            if (!hasPlaces)
            {
                isMatchWithoutPlace = true;
                continue;
            }

            hasOffsets = true;

            // A term that is also searched on its own is marked everywhere.
            HashSet<int>? allowed = null;
            bool everywhere = isPatternMatch || standalone.Contains(entry.Term) || !phrasePositions.TryGetValue(entry.Term, out allowed);

            for (int p = 0; p < entry.StartOffsets!.Length; p++)
            {
                int charStart = entry.StartOffsets[p];
                int charEnd = entry.EndOffsets![p];
                if (charStart < 0 || charEnd <= charStart || charEnd > text.Length)
                    continue;
                if (entry.Positions![p] < value.First || entry.Positions[p] > value.Last)
                    continue;

                if (!everywhere && !allowed!.Contains(entry.Positions[p]))
                    continue;

                matches.Add((charStart, charEnd));
            }
        }

        // With offsets and no matching term, the search does not find this text, and nothing is to be marked.
        hasOffsets |= isAnyPlaceKnown && !isMatchWithoutPlace;
        return matches;
    }

    #endregion

    #region Step 2: Find the phrases

    /// <summary>The positions at which each phrase term is part of a whole phrase.</summary>
    private static Dictionary<string, HashSet<int>> FindPhrasePositions(
        IReadOnlyList<TermVectorEntry> termVectors, FieldQuery fieldQuery)
    {
        var found = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var phrase in fieldQuery.Phrases)
        {
            foreach (string term in phrase.Terms.SelectMany(static terms => terms))
                found.TryAdd(term, []);

            var words = CollectPhraseWords(termVectors, phrase);
            if (phrase.InOrder)
            {
                foreach (var word in FindWordsInOrder(phrase, words))
                    found[word.Term].Add(word.Position);
                continue;
            }

            AddUnorderedPhrasePositions(phrase, words, found);
        }

        return found;
    }

    private static List<PhraseWord> CollectPhraseWords(IReadOnlyList<TermVectorEntry> termVectors, FieldQuery.Phrase phrase)
    {
        // Where each word would put the start of the phrase. The words belong together when these starts are
        // the same or, for a phrase with slop, no further apart than the slop.
        var words = new List<PhraseWord>();
        for (int place = 0; place < phrase.Terms.Length; place++)
        {
            foreach (var entry in termVectors)
            {
                if (entry.Positions is null || !phrase.Terms[place].Contains(entry.Term, StringComparer.OrdinalIgnoreCase))
                    continue;
                foreach (int position in entry.Positions)
                    words.Add(new PhraseWord((long)position - phrase.Positions[place], place, position, entry.Term));
            }
        }
        return words;
    }

    private static void AddUnorderedPhrasePositions(FieldQuery.Phrase phrase, List<PhraseWord> words,
        Dictionary<string, HashSet<int>> found)
    {
        words.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        // Only a loose phrase could count one position of the text for two places: with the same term, or with two
        // terms that stand there together.
        bool mayShareWords = phrase.Slop > 0
            && words.GroupBy(static word => word.Position).Any(static at => at.Select(static word => word.Place).Distinct().Skip(1).Any());

        int first = 0;
        while (first < words.Count)
        {
            int end = first;
            while (end < words.Count && words[end].Start - words[first].Start <= phrase.Slop)
                end++;
            var window = words.GetRange(first, end - first);
            if (window.Select(static word => word.Place).Distinct().Count() == phrase.Terms.Length)
            {
                foreach (var word in window)
                {
                    if (!mayShareWords || CanFillEveryPlace(window, word, phrase.Terms.Length))
                        found[word.Term].Add(word.Position);
                }
            }

            long start = words[first].Start;
            while (first < words.Count && words[first].Start == start)
                first++;
        }
    }

    /// <summary>
    /// The words that are part of a <see cref="MultiPhraseQuery"/> match, by the rule of the search: no word stands before
    /// the one of the place before it, and the distances between them differ from the phrase by no more than the slop.
    /// </summary>
    private static IEnumerable<PhraseWord> FindWordsInOrder(FieldQuery.Phrase phrase, List<PhraseWord> words)
    {
        int places = phrase.Terms.Length;
        var byPlace = new List<PhraseWord>[places];
        for (int place = 0; place < places; place++)
            byPlace[place] = [.. words.Where(word => word.Place == place).OrderBy(static word => word.Position)];

        // The smallest difference from the phrase with which the places before, or after, each word can be filled.
        var before = Array.ConvertAll(byPlace, static at => new long[at.Count]);
        var after = Array.ConvertAll(byPlace, static at => new long[at.Count]);
        for (int place = 1; place < places; place++)
            Extend(place - 1, place, before, forward: true);
        for (int place = places - 2; place >= 0; place--)
            Extend(place + 1, place, after, forward: false);

        for (int place = 0; place < places; place++)
        {
            for (int i = 0; i < byPlace[place].Count; i++)
            {
                if (before[place][i] + after[place][i] <= phrase.Slop)
                    yield return byPlace[place][i];
            }
        }

        void Extend(int from, int to, long[][] totals, bool forward)
        {
            long expected = Math.Abs((long)phrase.Positions[to] - phrase.Positions[from]);
            int first = 0;
            for (int i = 0; i < byPlace[to].Count; i++)
            {
                // A word further off than the slop allows cannot be part of the same match.
                long position = byPlace[to][i].Position;
                long lowest = forward ? position - expected - phrase.Slop : Math.Max(position, position + expected - phrase.Slop);
                long highest = forward ? Math.Min(position, position - expected + phrase.Slop) : position + expected + phrase.Slop;
                while (first < byPlace[from].Count && byPlace[from][first].Position < lowest)
                    first++;
                long best = Unreachable;
                for (int j = first; j < byPlace[from].Count && byPlace[from][j].Position <= highest; j++)
                {
                    long distance = Math.Abs(position - byPlace[from][j].Position);
                    best = Math.Min(best, totals[from][j] + Math.Abs(distance - expected));
                }
                totals[to][i] = best;
            }
        }
    }

    /// <summary>Whether every place of a phrase can have its own word when one word is given its place.</summary>
    private static bool CanFillEveryPlace(List<PhraseWord> window, PhraseWord given, int places)
    {
        var placeOf = new Dictionary<int, int> { [given.Position] = given.Place };
        for (int place = 0; place < places; place++)
        {
            if (place != given.Place && !TryFill(place, []))
                return false;
        }
        return true;

        // Takes a free word, or one whose own place can be given another word instead.
        bool TryFill(int place, HashSet<int> tried)
        {
            foreach (var word in window)
            {
                int key = word.Position;
                if (word.Place != place || !tried.Add(key))
                    continue;
                if (!placeOf.TryGetValue(key, out int taken) || (taken != given.Place && TryFill(taken, tried)))
                {
                    placeOf[key] = place;
                    return true;
                }
            }
            return false;
        }
    }

    #endregion

    #region Step 3: Boundary scan

    /// <summary>Finds where sentences and paragraphs break.</summary>
    private static List<int> ScanBoundaries(string text)
    {
        var boundaries = new List<int>();
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '.' || c == '!' || c == '?' || c == '\n' || c == ';')
                boundaries.Add(i + 1); // boundary is after the character

            // Handle em-dash and paragraph breaks.
            if (c == '\u2014') // em dash
                boundaries.Add(i + 1);
        }

        // Always include 0 and text.Length as limits.
        boundaries.Add(0);
        boundaries.Add(text.Length);
        boundaries.Sort();
        return boundaries;
    }

    #endregion

    #region Step 4: Score windows

    private static (int Start, int End) ScoreWindows(
        string text,
        List<(int Start, int End)> matches,
        List<int> boundaries,
        int maxSnippetLength)
    {
        int bestStart = 0;
        int bestEnd = Math.Min(text.Length, maxSnippetLength);
        float bestScore = 0.0f;

        for (int i = 0; i < matches.Count; i++)
        {
            int windowStart = Snippet.WindowStart(matches[i], maxSnippetLength);
            int windowEnd = Math.Min(text.Length, windowStart + maxSnippetLength);

            float score = 0.0f;

            // Count matches within the window.
            for (int j = i; j < matches.Count; j++)
            {
                if (matches[j].Start >= windowStart && matches[j].End <= windowEnd)
                    score += 1.0f;
                else if (matches[j].Start >= windowEnd)
                    break;
            }

            // Bonus for window start near a boundary.
            int nearestBoundary = FindNearestBoundary(boundaries, windowStart);
            if (Math.Abs(nearestBoundary - windowStart) <= 5)
                score += 0.5f;

            // Penalty for breaking mid-word (prefer word-aligned windows).
            if (windowStart > 0 && !char.IsWhiteSpace(text[windowStart]) && !char.IsWhiteSpace(text[windowStart - 1]))
                score -= 0.3f;

            if (score > bestScore)
            {
                bestScore = score;
                bestStart = windowStart;
                bestEnd = windowEnd;
            }
        }

        return (bestStart, bestEnd);
    }

    private static int FindNearestBoundary(List<int> boundaries, int position)
    {
        int index = boundaries.BinarySearch(position);
        if (index < 0)
            index = ~index;

        int best = boundaries[Math.Min(index, boundaries.Count - 1)];
        if (index > 0)
        {
            int prev = boundaries[index - 1];
            if (Math.Abs(prev - position) < Math.Abs(best - position))
                best = prev;
        }
        return best;
    }

    #endregion

    // Helpers
    /// <summary>A word that can stand at one place of a phrase, and where that puts the start of the phrase.</summary>
    // More than any slop, and small enough to add up.
    private const long Unreachable = 1L << 40;

    private readonly record struct PhraseWord(long Start, int Place, int Position, string Term);
}
