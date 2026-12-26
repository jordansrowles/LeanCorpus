using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Index.Segment;

namespace Rowles.LeanCorpus.Search.Searcher;

/// <summary>
/// Partial class containing prefix and phrase completions.
/// </summary>
public sealed partial class IndexSearcher
{
    /// <summary>
    /// Returns the top-N terms with the given prefix for auto-complete / suggest,
    /// ranked by global document frequency descending.
    /// </summary>
    /// <param name="prefix">Term prefix to complete (e.g. "hel" → "hello", "help").</param>
    /// <param name="field">Field to scan.</param>
    /// <param name="topN">Maximum number of suggestions to return.</param>
    public IReadOnlyList<(string Term, int DocFreq)> Suggest(string prefix, string field, int topN)
        => SuggestCore([prefix], field, topN, allowed: null);

    /// <summary>
    /// Analyses the input and returns prefix completions of its last word, optionally restricted to
    /// documents matching a context query.
    /// </summary>
    public IReadOnlyList<(string Term, int DocFreq)> Suggest(
        string input,
        string field,
        int topN,
        IAnalyser analyser,
        Query? contextFilter = null)
    {
        ArgumentNullException.ThrowIfNull(analyser);
        if (topN <= 0 || _readers.Count == 0)
            return [];

        var words = AnalyseSuggestionInput(input, analyser);
        if (words.Count == 0)
            return [];

        MatchedDocuments? allowed = null;
        if (contextFilter is not null)
        {
            contextFilter = RewriteQuery(contextFilter);
            ValidateQueryComposition(contextFilter);
            allowed = new MatchedDocuments(_totalDocCount);
            if (SearchCore(contextFilter, 1, allowed).TotalHits == 0)
                return [];
        }

        return SuggestCore(words[^1].Terms, field, topN, allowed);
    }

    /// <summary>Returns phrase-context completions for analysed free text.</summary>
    /// <remarks>
    /// The last word is completed with terms that follow the words before it in the index, ranked by the number of
    /// documents in which they do. After a space, the next word is suggested. Alternatives that the analyser gives for
    /// one word, and gaps that it leaves between words, are matched as they are in the index.
    /// </remarks>
    public IReadOnlyList<(string Term, int DocFreq)> SuggestNext(
        string input,
        string field,
        int topN,
        IAnalyser analyser)
    {
        ArgumentNullException.ThrowIfNull(analyser);
        if (topN <= 0 || _readers.Count == 0)
            return [];

        var words = AnalyseSuggestionInput(input, analyser);
        if (words.Count == 0)
            return [];

        bool startsNewTerm = char.IsWhiteSpace(input[^1]);
        List<string> prefixes = startsNewTerm ? [string.Empty] : words[^1].Terms;
        int nextPosition = startsNewTerm ? words[^1].Position + 1 : words[^1].Position;
        if (!startsNewTerm)
            words.RemoveAt(words.Count - 1);
        if (words.Count == 0)
            return SuggestCore(prefixes, field, topN, allowed: null);

        // The words have to stand before the suggested one, so segments without them have nothing to add.
        var contexts = new List<(SegmentReader Reader, PhraseContext Context)>();
        foreach (var reader in _readers)
        {
            var context = FindPhraseContext(reader, field, words, nextPosition);
            if (context.Documents.Count > 0)
                contexts.Add((reader, context));
        }
        if (contexts.Count == 0)
            return [];

        var best = new BestList<(string Term, int DocFreq)>(topN, CompareSuggestions);
        foreach (var candidate in SuggestCore(prefixes, field, int.MaxValue, allowed: null))
        {
            // A term cannot follow the words in more documents than it is in, and the terms come in that order.
            if (best.IsFull && best.Worst.DocFreq > candidate.DocFreq)
                break;

            string qualifiedTerm = string.Concat(field, "\x00", candidate.Term);
            int count = 0;
            foreach (var (reader, context) in contexts)
                count += context.CountFollowedBy(reader, qualifiedTerm);
            if (count > 0)
                best.Add((candidate.Term, count));
        }

        return best.ToSortedList();
    }

    private static int CompareSuggestions((string Term, int DocFreq) left, (string Term, int DocFreq) right)
    {
        int frequency = right.DocFreq.CompareTo(left.DocFreq);
        return frequency != 0 ? frequency : string.CompareOrdinal(left.Term, right.Term);
    }

    private List<(string Term, int DocFreq)> SuggestCore(
        List<string> prefixes,
        string field,
        int topN,
        MatchedDocuments? allowed)
    {
        if (topN <= 0 || _readers.Count == 0)
            return [];

        // Accumulate (term → total docFreq) across all segments
        var termFreqs = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var reader in _readers)
        {
            using var queryLease = reader.AcquireQueryLease();
            foreach (string prefix in prefixes)
            {
                // A shorter prefix has all of these terms too.
                if (prefixes.Exists(other => other.Length < prefix.Length && prefix.StartsWith(other, StringComparison.Ordinal)))
                    continue;

                foreach (var (qualifiedTerm, offset) in reader.GetTermsWithPrefix($"{field}\x00{prefix}"))
                {
                    int frequency = allowed is null && !reader.HasDeletions
                        ? reader.ReadDocFreqAtOffset(offset)
                        : CountDocuments(reader, offset, allowed);
                    if (frequency > 0)
                        System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(termFreqs, qualifiedTerm[(field.Length + 1)..], out _) += frequency;
                }
            }
        }

        var best = new BestList<(string Term, int DocFreq)>(topN, CompareSuggestions);
        foreach (var (term, frequency) in termFreqs)
            best.Add((term, frequency));
        return best.ToSortedList();
    }

    private static int CountDocuments(SegmentReader reader, long postingsOffset, MatchedDocuments? allowed)
    {
        using var postings = reader.GetPostingsEnumAtOffset(postingsOffset);
        int count = 0;
        while (postings.MoveNextUnchecked(out int docId, out _))
        {
            if (reader.IsLive(docId) && (allowed is null || allowed.Contains(reader.DocBase + docId)))
                count++;
        }

        return count;
    }

    /// <summary>Finds the places in a segment where the given words stand, at the distances they have in the input.</summary>
    private static PhraseContext FindPhraseContext(SegmentReader reader, string field, List<SuggestionWord> words, int nextPosition)
    {
        var context = new PhraseContext();
        using var queryLease = reader.AcquireQueryLease();
        var postings = new PostingsEnum[words.Sum(static word => word.Terms.Count)];
        int opened = 0;
        try
        {
            foreach (string term in words.SelectMany(static word => word.Terms))
                postings[opened++] = reader.GetPostingsEnumWithPositions(string.Concat(field, "\x00", term));

            var starts = new HashSet<int>();
            var starting = new HashSet<int>();
            var current = new int[postings.Length];
            Array.Fill(current, -1);
            int target = 0;
            while (true)
            {
                // Go on to the next document that has every word.
                int agreed = target;
                for (int word = 0, first = 0; word < words.Count; first += words[word++].Terms.Count)
                {
                    int nearest = int.MaxValue;
                    for (int i = first; i < first + words[word].Terms.Count; i++)
                    {
                        if (current[i] < target && current[i] != int.MaxValue)
                            current[i] = postings[i].AdvanceUnchecked(target, out int docId, out _) ? docId : int.MaxValue;
                        nearest = Math.Min(nearest, current[i]);
                    }

                    if (nearest == int.MaxValue)
                        return context;
                    agreed = Math.Max(agreed, nearest);
                }

                if (agreed > target)
                {
                    target = agreed;
                    continue;
                }

                if (reader.IsLive(target))
                {
                    for (int word = 0, first = 0; word < words.Count; first += words[word++].Terms.Count)
                    {
                        starting.Clear();
                        for (int i = first; i < first + words[word].Terms.Count; i++)
                        {
                            if (current[i] != target)
                                continue;
                            foreach (int position in postings[i].GetCurrentPositionsUnchecked())
                            {
                                if (word == 0 || starts.Contains(position - words[word].Position))
                                    starting.Add(position - words[word].Position);
                            }
                        }

                        (starts, starting) = (starting, starts);
                    }

                    context.Add(target, starts, nextPosition);
                }

                target++;
            }
        }
        finally
        {
            for (int i = 0; i < opened; i++)
                postings[i].Dispose();
        }
    }

    private static List<SuggestionWord> AnalyseSuggestionInput(string input, IAnalyser analyser)
    {
        var words = new List<SuggestionWord>();
        analyser.Analyse(input.AsSpan(), new SuggestionTokenSink(words));
        return words;
    }

    /// <summary>A word of the input: the terms that the analyser gives for it, and its position.</summary>
    private readonly record struct SuggestionWord(int Position, List<string> Terms);

    private sealed class SuggestionTokenSink(List<SuggestionWord> words) : ISpanTokenSink
    {
        public void Add(
            ReadOnlySpan<char> text,
            int startOffset,
            int endOffset,
            string type = Token.DefaultType,
            int positionIncrement = 1,
            byte[]? payload = null)
        {
            if (words.Count == 0 || positionIncrement > 0)
                words.Add(new SuggestionWord(words.Count == 0 ? 0 : words[^1].Position + positionIncrement, []));
            string term = text.ToString();
            if (!words[^1].Terms.Contains(term))
                words[^1].Terms.Add(term);
        }
    }

    /// <summary>The documents of a segment that have the words of the input, and where the next word would be.</summary>
    private sealed class PhraseContext
    {
        private readonly List<int> _ends = [];
        private readonly List<int> _positions = [];

        internal List<int> Documents { get; } = [];

        internal void Add(int docId, HashSet<int> starts, int nextPosition)
        {
            if (starts.Count == 0)
                return;

            int first = _positions.Count;
            foreach (int start in starts)
                _positions.Add(start + nextPosition);
            _positions.Sort(first, _positions.Count - first, null);
            Documents.Add(docId);
            _ends.Add(_positions.Count);
        }

        /// <summary>Counts the documents in which a term stands in one of these places.</summary>
        internal int CountFollowedBy(SegmentReader reader, string qualifiedTerm)
        {
            using var queryLease = reader.AcquireQueryLease();
            using var postings = reader.GetPostingsEnumWithPositions(qualifiedTerm);
            int count = 0;
            int index = 0;
            while (index < Documents.Count && postings.AdvanceUnchecked(Documents[index], out int docId, out _))
            {
                if (docId != Documents[index])
                {
                    index = Documents.BinarySearch(index, Documents.Count - index, docId, null);
                    if (index < 0)
                    {
                        index = ~index;
                        continue;
                    }
                }

                int first = index == 0 ? 0 : _ends[index - 1];
                foreach (int position in postings.GetCurrentPositionsUnchecked())
                {
                    if (_positions.BinarySearch(first, _ends[index] - first, position, null) >= 0)
                    {
                        count++;
                        break;
                    }
                }

                index++;
            }

            return count;
        }
    }
}
