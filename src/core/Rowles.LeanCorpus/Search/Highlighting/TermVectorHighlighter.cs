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
/// When term vectors lack offsets (degraded mode), it falls back to the standard
/// <see cref="Highlighter"/> using a <see cref="StandardAnalyser"/>.
/// </para>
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
    /// Returns the best snippet from <paramref name="text"/> containing highlighted
    /// occurrences of the query terms described by <paramref name="fieldQuery"/>,
    /// using <paramref name="termVectors"/> to locate term positions and offsets.
    /// Terms and phrase constraints are resolved across all fields referenced by the query.
    /// </summary>
    /// <param name="text">The stored field text to highlight.</param>
    /// <param name="fieldQuery">Pre-flattened query with per-field term and phrase-position data.</param>
    /// <param name="termVectors">Term vector entries for the document and field.</param>
    /// <param name="maxSnippetLength">Maximum character length of the returned snippet.</param>
    /// <returns>A snippet of <paramref name="text"/> with matching terms wrapped in highlight tags.</returns>
    public string GetBestFragment(
        string text,
        FieldQuery fieldQuery,
        IReadOnlyList<TermVectorEntry> termVectors,
        int maxSnippetLength = 200)
    {
        if (string.IsNullOrEmpty(text) || termVectors.Count == 0)
            return Truncate(text, maxSnippetLength);

        // Build a combined view across all fields.
        var allTerms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in fieldQuery.Fields)
            allTerms.UnionWith(fieldQuery.GetTerms(field));

        if (allTerms.Count == 0)
            return Truncate(text, maxSnippetLength);

        // Collect matches from term vectors, leaving out phrase terms that are not part of their phrase.
        (int First, int Last)? value = TermVectorValues.Find(text, termVectors);
        if (value is null)
            return Fallback(text, allTerms, maxSnippetLength);
        var matches = CollectMatches(text, termVectors, allTerms, fieldQuery, value.Value, out bool hasOffsets);
        if (!hasOffsets)
            return Fallback(text, allTerms, maxSnippetLength);

        if (matches.Count == 0)
            return Truncate(text, maxSnippetLength);

        // Sort by character start.
        matches.Sort(static (a, b) => a.CharStart.CompareTo(b.CharStart));

        // Scan text for natural boundaries.
        var boundaries = ScanBoundaries(text);

        // Score sliding windows.
        (int bestStart, int bestEnd) = ScoreWindows(text, matches, boundaries, maxSnippetLength);

        // Build the highlighted snippet.
        return BuildSnippet(text, matches, bestStart, bestEnd);
    }

    /// <inheritdoc />
    public string GetBestFragment(string text, Query query,
        IReadOnlyList<TermVectorEntry>? termVectors = null,
        int maxSnippetLength = 200)
    {
        if (termVectors is null || termVectors.Count == 0)
            return _fallback.GetBestFragment(text, Highlighter.ExtractTerms(query), maxSnippetLength);
        var fieldQuery = new FieldQuery(query);
        return GetBestFragment(text, fieldQuery, termVectors, maxSnippetLength);
    }

    // -- Step 1: Collect matches from term vectors --

    private static List<Match> CollectMatches(
        string text,
        IReadOnlyList<TermVectorEntry> termVectors,
        HashSet<string> allTerms,
        FieldQuery fieldQuery,
        (int First, int Last) value,
        out bool hasOffsets)
    {
        var matches = new List<Match>();
        hasOffsets = false;
        var phrasePositions = FindPhrasePositions(termVectors, fieldQuery);
        var standalone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in fieldQuery.Fields)
            standalone.UnionWith(fieldQuery.GetTerms(field).Where(term => fieldQuery.GetPhrasePositions(field, term) is null));

        foreach (var entry in termVectors)
        {
            if (!allTerms.Contains(entry.Term))
                continue;

            if (entry.StartOffsets is null || entry.EndOffsets is null)
                continue;
            if (entry.StartOffsets.Length != entry.EndOffsets.Length)
                continue;
            if (entry.Positions is null || entry.Positions.Length != entry.StartOffsets.Length)
                continue;

            hasOffsets = true;

            // A term that is also searched on its own is marked everywhere.
            HashSet<int>? allowed = null;
            bool everywhere = standalone.Contains(entry.Term) || !phrasePositions.TryGetValue(entry.Term, out allowed);

            for (int p = 0; p < entry.StartOffsets.Length; p++)
            {
                int charStart = entry.StartOffsets[p];
                int charEnd = entry.EndOffsets[p];
                if (charStart < 0 || charEnd <= charStart || charEnd > text.Length)
                    continue;
                if (entry.Positions[p] < value.First || entry.Positions[p] > value.Last)
                    continue;

                if (!everywhere && !allowed!.Contains(entry.Positions[p]))
                    continue;

                matches.Add(new Match(charStart, charEnd));
            }
        }

        return matches;
    }

    // -- Step 2: Find the phrases --

    /// <summary>The positions at which each phrase term is part of a whole phrase.</summary>
    private static Dictionary<string, HashSet<int>> FindPhrasePositions(
        IReadOnlyList<TermVectorEntry> termVectors, FieldQuery fieldQuery)
    {
        var found = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var phrase in fieldQuery.Phrases)
        {
            foreach (string term in phrase.Terms.SelectMany(static terms => terms))
                found.TryAdd(term, []);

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
            words.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            // Only a loose phrase that repeats a term could count one word of the text for two places.
            bool mayShareWords = phrase.Slop > 0
                && phrase.Terms.Sum(static terms => terms.Length)
                    > phrase.Terms.SelectMany(static terms => terms).Distinct(StringComparer.OrdinalIgnoreCase).Count();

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

        return found;
    }

    /// <summary>Whether every place of a phrase can have its own word when one word is given its place.</summary>
    private static bool CanFillEveryPlace(List<PhraseWord> window, PhraseWord given, int places)
    {
        var placeOf = new Dictionary<(int Position, string Term), int> { [(given.Position, given.Term)] = given.Place };
        for (int place = 0; place < places; place++)
        {
            if (place != given.Place && !TryFill(place, []))
                return false;
        }
        return true;

        // Takes a free word, or one whose own place can be given another word instead.
        bool TryFill(int place, HashSet<(int Position, string Term)> tried)
        {
            foreach (var word in window)
            {
                var key = (word.Position, word.Term);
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

    // -- Step 3: Boundary scan --

    /// <summary>
    /// Boundary characters where natural sentence/paragraph breaks occur.
    /// </summary>
    private static readonly char[] BoundaryChars =
        ['.', '!', '?', '\n', ';'];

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

    // -- Step 4: Score windows --

    private (int bestStart, int bestEnd) ScoreWindows(
        string text,
        List<Match> matches,
        List<int> boundaries,
        int maxSnippetLength)
    {
        int bestStart = 0;
        int bestEnd = Math.Min(text.Length, maxSnippetLength);
        float bestScore = 0.0f;

        for (int i = 0; i < matches.Count; i++)
        {
            int windowStart = Math.Max(0, matches[i].CharStart - maxSnippetLength / 4);
            int windowEnd = Math.Min(text.Length, windowStart + maxSnippetLength);

            float score = 0.0f;

            // Count matches within the window.
            for (int j = i; j < matches.Count; j++)
            {
                if (matches[j].CharStart >= windowStart && matches[j].CharEnd <= windowEnd)
                    score += 1.0f;
                else if (matches[j].CharStart >= windowEnd)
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

    // -- Step 5: Build snippet --

    private string BuildSnippet(string text, List<Match> matches, int bestStart, int bestEnd)
    {
        var sb = new System.Text.StringBuilder(
            bestEnd - bestStart + matches.Count * (_preTag.Length + _postTag.Length) + 6);

        if (bestStart > 0)
            sb.Append("...");

        int lastEnd = bestStart;
        foreach (var m in matches)
        {
            if (m.CharEnd <= bestStart)
                continue;
            if (m.CharStart >= bestEnd)
                break;
            if (m.CharStart < bestStart || m.CharEnd > bestEnd || m.CharStart < lastEnd)
                continue;

            sb.Append(text, lastEnd, m.CharStart - lastEnd);
            sb.Append(_preTag);
            sb.Append(text, m.CharStart, m.CharEnd - m.CharStart);
            sb.Append(_postTag);
            lastEnd = m.CharEnd;
        }

        sb.Append(text, lastEnd, bestEnd - lastEnd);
        if (bestEnd < text.Length)
            sb.Append("...");

        return sb.ToString();
    }

    // -- Fallback: re-analyse using StandardAnalyser --

    private string Fallback(string text, HashSet<string> terms, int maxSnippetLength)
    {
        return _fallback.GetBestFragment(text, terms, maxSnippetLength);
    }

    // -- helpers --

    private readonly record struct Match(int CharStart, int CharEnd);

    /// <summary>A word that can stand at one place of a phrase, and where that puts the start of the phrase.</summary>
    private readonly record struct PhraseWord(long Start, int Place, int Position, string Term);

    private static string Truncate(string text, int maxLength)
    {
        if (text.Length <= maxLength) return text;
        return text[..maxLength] + "...";
    }
}
