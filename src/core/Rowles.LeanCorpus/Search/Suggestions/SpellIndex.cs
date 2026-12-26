using System.Buffers;

namespace Rowles.LeanCorpus.Search.Suggestions;

/// <summary>
/// The sorted terms of a field, for spelling correction.
/// Build once via <see cref="Build"/>, then call <see cref="Suggest"/> per query.
/// </summary>
/// <remarks>
/// A lookup finds every term within the edit distance. Terms that start alike share the work for that start, and all
/// terms with a start that is already too different are passed over at once, so it looks at a small part of the terms.
/// Larger edit distances take longer.
/// </remarks>
public sealed class SpellIndex
{
    private readonly string[] _terms;
    private readonly int[] _docFreqs;
    private readonly int _longestTerm;

    private SpellIndex(string[] terms, int[] docFreqs)
    {
        Array.Sort(terms, docFreqs, StringComparer.Ordinal);
        _terms = terms;
        _docFreqs = docFreqs;
        _longestTerm = terms.Length == 0 ? 0 : terms.Max(static term => term.Length);
    }

    /// <summary>
    /// Builds a <see cref="SpellIndex"/> for the given field by extracting all unique
    /// terms from the segment readers and sorting them.
    /// Call once and reuse for multiple <see cref="Suggest"/> calls.
    /// </summary>
    public static SpellIndex Build(Searcher.IndexSearcher searcher, string field)
    {
        ArgumentNullException.ThrowIfNull(searcher);
        ArgumentException.ThrowIfNullOrEmpty(field);

        var fieldPrefix = string.Concat(field, "\x00");

        // Aggregate unique terms and doc frequencies across all segments.
        var termDocFreqs = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var reader in searcher.GetSegmentReaders())
        {
            var allTerms = reader.GetAllTermsForField(fieldPrefix);
            foreach (var (qualifiedTerm, offset) in allTerms)
            {
                var bareTerm = qualifiedTerm[(field.Length + 1)..];
                int df = reader.HasDeletions ? CountLiveDocuments(reader, offset) : reader.ReadDocFreqAtOffset(offset);
                if (df == 0)
                    continue;

                if (termDocFreqs.TryGetValue(bareTerm, out int existing))
                    termDocFreqs[bareTerm] = existing + df;
                else
                    termDocFreqs[bareTerm] = df;
            }
        }

        // Materialise into arrays.
        var terms = new string[termDocFreqs.Count];
        var docFreqs = new int[termDocFreqs.Count];
        int ordinal = 0;
        foreach (var (term, df) in termDocFreqs)
        {
            terms[ordinal] = term;
            docFreqs[ordinal] = df;
            ordinal++;
        }

        return new SpellIndex(terms, docFreqs);
    }

    private static int CountLiveDocuments(Index.Segment.SegmentReader reader, long postingsOffset)
    {
        using var postings = reader.GetPostingsEnumAtOffset(postingsOffset);
        int count = 0;
        while (postings.MoveNextUnchecked(out int docId, out _))
        {
            if (reader.IsLive(docId))
                count++;
        }
        return count;
    }

    /// <summary>
    /// Builds a <see cref="SpellIndex"/> for the given field from pre-collected
    /// term/docFreq pairs. Useful for testing without an <see cref="Searcher.IndexSearcher"/>.
    /// </summary>
    internal static SpellIndex BuildFromTerms(IEnumerable<(string Term, int DocFreq)> termDocFreqs)
    {
        var list = termDocFreqs.ToList();
        var terms = new string[list.Count];
        var docFreqs = new int[list.Count];
        for (int i = 0; i < list.Count; i++)
        {
            terms[i] = list[i].Term;
            docFreqs[i] = list[i].DocFreq;
        }

        return new SpellIndex(terms, docFreqs);
    }

    /// <summary>Suggests the best corrections among all terms within the edit distance of the query term.</summary>
    public List<Suggestion> Suggest(string queryTerm, int maxEdits = 2, int topN = 5)
    {
        ArgumentException.ThrowIfNullOrEmpty(queryTerm);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(topN);

        if (_terms.Length == 0 || maxEdits <= 0)
            return [];

        // No two terms are further apart than the length of the longest.
        maxEdits = Math.Min(maxEdits, Math.Max(queryTerm.Length, _longestTerm));
        var best = new BestList<Suggestion>(topN, static (a, b) =>
        {
            int order = b.Score.CompareTo(a.Score);
            if (order == 0)
                order = a.EditDistance.CompareTo(b.EditDistance);
            return order != 0 ? order : string.CompareOrdinal(a.Term, b.Term);
        });

        int rows = Math.Min(_longestTerm, queryTerm.Length + maxEdits) + 1;
        if ((long)rows * (queryTerm.Length + 1) <= MaximumTableSize)
            FindBySharedStarts(queryTerm, maxEdits, rows, best);
        else
            FindOneByOne(queryTerm, maxEdits, best);
        return best.ToSortedList();
    }

    /// <summary>The number of unique terms in this index.</summary>
    public int TermCount => _terms.Length;

    // Enough for words of about 250 characters. Longer ones are compared with each term in turn.
    private const int MaximumTableSize = 1 << 16;

    /// <summary>
    /// Compares all terms with the query in one pass over the sorted terms. Row n of the table has the edits between the
    /// first n characters of a term and each start of the query, so terms that start alike share those rows.
    /// </summary>
    private void FindBySharedStarts(string queryTerm, int maxEdits, int rows, BestList<Suggestion> best)
    {
        int width = queryTerm.Length + 1;
        int tooMany = maxEdits + 1;
        int[] table = ArrayPool<int>.Shared.Rent(rows * width);
        try
        {
            for (int column = 0; column < width; column++)
                table[column] = Math.Min(column, tooMany);

            // The characters whose rows are in the table.
            ReadOnlySpan<char> done = default;
            int index = 0;
            while (index < _terms.Length)
            {
                ReadOnlySpan<char> term = _terms[index];
                int length = term.CommonPrefixLength(done);
                int end = Math.Min(term.Length, rows - 1);
                bool isTooDifferent = false;
                while (length < end && !isTooDifferent)
                {
                    length++;
                    isTooDifferent = FillRow(table.AsSpan((length - 1) * width, width), table.AsSpan(length * width, width),
                        queryTerm, term[length - 1], length, maxEdits) > maxEdits;
                }

                done = term[..length];
                if (isTooDifferent || term.Length > end)
                {
                    index = SkipTermsStartingWith(done, index);
                    continue;
                }

                int distance = table[(length * width) + queryTerm.Length];
                if (distance <= maxEdits && Math.Abs(term.Length - queryTerm.Length) <= maxEdits)
                    AddCandidate(index, queryTerm, distance, best);
                index++;
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(table);
        }
    }

    /// <summary>Fills one row, as far as it can stay within the edits, and returns its smallest number.</summary>
    private static int FillRow(ReadOnlySpan<int> above, Span<int> row, string queryTerm, char character, int number, int maxEdits)
    {
        int tooMany = maxEdits + 1;
        int first = Math.Max(1, number - maxEdits);
        int last = Math.Min(queryTerm.Length, number + maxEdits);
        row[first - 1] = first == 1 ? Math.Min(number, tooMany) : tooMany;
        int smallest = row[first - 1];
        for (int column = first; column <= last; column++)
        {
            int edits = above[column - 1] + (queryTerm[column - 1] == character ? 0 : 1);
            edits = Math.Min(edits, Math.Min(above[column], row[column - 1]) + 1);
            row[column] = Math.Min(edits, tooMany);
            smallest = Math.Min(smallest, edits);
        }

        // The next row reads one column further.
        if (last < queryTerm.Length)
            row[last + 1] = tooMany;
        return smallest;
    }

    /// <summary>The first term after an index that does not start in the given way.</summary>
    private int SkipTermsStartingWith(ReadOnlySpan<char> start, int index)
    {
        int step = 1;
        while (index + step < _terms.Length && _terms[index + step].AsSpan().StartsWith(start, StringComparison.Ordinal))
        {
            index += step;
            step *= 2;
        }

        int end = Math.Min(index + step, _terms.Length);
        while (index + 1 < end)
        {
            int middle = index + ((end - index) / 2);
            if (_terms[middle].AsSpan().StartsWith(start, StringComparison.Ordinal))
                index = middle;
            else
                end = middle;
        }

        return end;
    }

    private void FindOneByOne(string queryTerm, int maxEdits, BestList<Suggestion> best)
    {
        for (int i = 0; i < _terms.Length; i++)
        {
            if (Math.Abs(_terms[i].Length - queryTerm.Length) > maxEdits)
                continue;
            int distance = LevenshteinDistance.ComputeBounded(queryTerm, _terms[i], maxEdits);
            if (distance <= maxEdits)
                AddCandidate(i, queryTerm, distance, best);
        }
    }

    private void AddCandidate(int index, string queryTerm, int distance, BestList<Suggestion> best)
    {
        if (!string.Equals(_terms[index], queryTerm, StringComparison.Ordinal))
            best.Add(new Suggestion(_terms[index], distance, _docFreqs[index], _docFreqs[index] / (1f + distance)));
    }
}
