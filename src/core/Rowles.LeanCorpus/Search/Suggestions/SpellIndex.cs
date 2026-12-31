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

    // Terms with a letter that takes two characters, such as an emoji. The pass over all terms compares characters, so
    // these few are compared on their own.
    private readonly int[] _termsWithSurrogates;

    private SpellIndex(string[] terms, int[] docFreqs)
    {
        Array.Sort(terms, docFreqs, StringComparer.Ordinal);
        _terms = terms;
        _docFreqs = docFreqs;
        _longestTerm = terms.Length == 0 ? 0 : terms.Max(static term => term.Length);
        _termsWithSurrogates = [.. Enumerable.Range(0, terms.Length).Where(i => LevenshteinDistance.HasSurrogates(terms[i]))];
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

        return BuildFromTerms(searcher.CountTerms(field, [string.Empty], allowed: null)
            .Select(term => (term.Key[(field.Length + 1)..], term.Value)));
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
        if ((long)rows * (queryTerm.Length + 1) <= MaximumTableSize && !LevenshteinDistance.HasSurrogates(queryTerm))
        {
            FindBySharedStarts(queryTerm, maxEdits, rows, best);
            foreach (int index in _termsWithSurrogates)
                Compare(index, queryTerm, maxEdits, best);
        }
        else
        {
            for (int index = 0; index < _terms.Length; index++)
                Compare(index, queryTerm, maxEdits, best);
        }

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
                int fewest = 0;
                while (length < end && fewest < maxEdits)
                {
                    length++;
                    FillRow(table, queryTerm, term, length, maxEdits, out fewest);
                }

                done = term[..length];
                if (fewest >= maxEdits || term.Length > end)
                {
                    int next = SkipTermsStartingWith(done, index);
                    if (fewest == maxEdits)
                        AddTermsEndingAsQuery(table, length, index, next, queryTerm, maxEdits, best);
                    index = next;
                    continue;
                }

                int distance = table[(length * width) + queryTerm.Length];
                if (distance <= maxEdits && Math.Abs(term.Length - queryTerm.Length) <= maxEdits && !LevenshteinDistance.HasSurrogates(term))
                    AddCandidate(index, queryTerm, distance, best);
                index++;
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(table);
        }
    }

    /// <summary>Fills the row of the first characters of a term, as far as it can stay within the edits, and finds its smallest number.</summary>
    private static void FillRow(int[] table, string queryTerm, ReadOnlySpan<char> term, int number, int maxEdits, out int smallest)
    {
        int width = queryTerm.Length + 1;
        var row = table.AsSpan(number * width, width);
        ReadOnlySpan<int> above = table.AsSpan((number - 1) * width, width);
        ReadOnlySpan<int> twoAbove = number > 1 ? table.AsSpan((number - 2) * width, width) : default;
        char character = term[number - 1];
        int tooMany = maxEdits + 1;
        int first = Math.Max(1, number - maxEdits);
        int last = Math.Min(queryTerm.Length, number + maxEdits);
        row[first - 1] = first == 1 ? Math.Min(number, tooMany) : tooMany;
        smallest = row[first - 1];
        for (int column = first; column <= last; column++)
        {
            int edits = above[column - 1] + (queryTerm[column - 1] == character ? 0 : 1);
            edits = Math.Min(edits, Math.Min(above[column], row[column - 1]) + 1);
            if (number > 1 && column > 1 && queryTerm[column - 2] == character && queryTerm[column - 1] == term[number - 2])
                edits = Math.Min(edits, twoAbove[column - 2] + 1);
            row[column] = Math.Min(edits, tooMany);
            smallest = Math.Min(smallest, edits);
        }

        // The next row reads one column further.
        if (last < queryTerm.Length)
            row[last + 1] = tooMany;
    }

    /// <summary>
    /// Adds the terms that a start leads to once it has used up all the edits. The rest of such a term is the rest of the
    /// query, from a column with that many edits. If the last character of the start is the first of two swapped ones, the
    /// other one comes in between.
    /// </summary>
    private void AddTermsEndingAsQuery(
        int[] table, int length, int start, int end, string queryTerm, int maxEdits, BestList<Suggestion> best)
    {
        int width = queryTerm.Length + 1;
        ReadOnlySpan<int> row = table.AsSpan(length * width, width);
        ReadOnlySpan<int> above = table.AsSpan((length - 1) * width, width);
        char lastCharacter = _terms[start][length - 1];
        int last = Math.Min(queryTerm.Length, length + maxEdits);
        for (int column = Math.Max(0, length - maxEdits); column <= last; column++)
        {
            if (row[column] == maxEdits)
                AddTerm(length, start, end, queryTerm.AsSpan(column), queryTerm, maxEdits, best);
            if (column > 0 && column < queryTerm.Length && above[column - 1] == maxEdits - 1
                && queryTerm[column] == lastCharacter && queryTerm[column - 1] != lastCharacter)
            {
                string rest = string.Concat(queryTerm.AsSpan(column - 1, 1), queryTerm.AsSpan(column + 1));
                AddTerm(length, start, end, rest, queryTerm, maxEdits, best);
            }
        }
    }

    /// <summary>Adds the term that goes on in the given way after its first characters, which the terms between the indexes share.</summary>
    private void AddTerm(int length, int start, int end, ReadOnlySpan<char> rest, string queryTerm, int maxEdits, BestList<Suggestion> best)
    {
        int low = start, high = end;
        while (low < high)
        {
            int middle = low + ((high - low) / 2);
            if (_terms[middle].AsSpan(length).SequenceCompareTo(rest) < 0)
                low = middle + 1;
            else
                high = middle;
        }

        if (low < end && _terms[low].AsSpan(length).SequenceEqual(rest) && !LevenshteinDistance.HasSurrogates(_terms[low]))
            AddCandidate(low, queryTerm, maxEdits, best);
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

    private void Compare(int index, string queryTerm, int maxEdits, BestList<Suggestion> best)
    {
        // A letter takes one or two characters.
        if (Math.Abs(_terms[index].Length - queryTerm.Length) > 2L * maxEdits)
            return;
        int distance = LevenshteinDistance.ComputeBounded(queryTerm, _terms[index], maxEdits);
        if (distance <= maxEdits)
            AddCandidate(index, queryTerm, distance, best);
    }

    private void AddCandidate(int index, string queryTerm, int distance, BestList<Suggestion> best)
    {
        if (!string.Equals(_terms[index], queryTerm, StringComparison.Ordinal))
            best.Add(new Suggestion(_terms[index], distance, _docFreqs[index], _docFreqs[index] / (1f + distance)));
    }
}
