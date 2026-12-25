namespace Rowles.LeanCorpus.Search.Searcher;

/// <summary>
/// Partial class containing span and interval query execution logic.
/// </summary>
public sealed partial class IndexSearcher
{
    private void ExecuteGeneralSpanQuery(
        SpanQuery query,
        SegmentReader reader,
        ref TopNCollector collector)
        => CollectSpanDocuments(CollectSpans(query, reader), query, reader, ref collector);

    private void ExecuteIntervalsQuery(IntervalsQuery query, SegmentReader reader, ref TopNCollector collector)
        => CollectSpanDocuments(CollectIntervals(query.Source, reader), query, reader, ref collector);

    /// <summary>Collects each document with a span once. Every match has the same score, apart from field boosts.</summary>
    private static void CollectSpanDocuments(List<Span> spans, Query query, SegmentReader reader, ref TopNCollector collector)
    {
        if (spans.Count == 0)
            return;

        var seen = EnsureScratch(ref t_patternSeen, reader.MaxDoc);
        var docIds = EnsureScratch(ref t_patternDocIds, reader.MaxDoc);
        int docCount = 0;
        int docBase = reader.DocBase;
        try
        {
            foreach (var span in spans)
            {
                if (seen[span.DocId])
                    continue;

                seen[span.DocId] = true;
                docIds[docCount++] = span.DocId;
                collector.Collect(
                    docBase + span.DocId,
                    ApplyFieldBoost(reader, span.DocId, query.Field, query.Boost));
            }
        }
        finally
        {
            for (int i = 0; i < docCount; i++)
            {
                seen[docIds[i]] = false;
                docIds[i] = 0;
            }
        }
    }

    private void ExecuteSpanNearQuery(SpanNearQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        if (TryExecuteSpanNearTermQuery(query, reader, excludePostings: null, query.Boost, globalDFs, ref collector))
            return;

        var matching = CollectNearSpans(query.Clauses, clause => CollectSpans(clause, reader), query.Slop, query.InOrder, documentsOnly: true);
        CollectSpanDocuments(matching, query, reader, ref collector);
    }

    private void ExecuteSpanOrQuery(SpanOrQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        if (TryExecuteSpanOrTermQuery(query, reader, globalDFs, ref collector))
            return;

        ExecuteGeneralSpanQuery(query, reader, ref collector);
    }

    private void ExecuteSpanNotQuery(SpanNotQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        if (TryExecuteSpanNotTermQuery(query, reader, globalDFs, ref collector))
            return;

        ExecuteGeneralSpanQuery(query, reader, ref collector);
    }

    /// <summary>
    /// SpanNot over a near of terms excluding a term or an OR of terms: evaluated from positions in
    /// one pass, with the near query's scoring, rejecting only spans an exclude position overlaps.
    /// </summary>
    private bool TryExecuteSpanNotTermQuery(SpanNotQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        if (query.Include is not SpanNearQuery includeNear)
            return false;
        SpanTermQuery[]? excludes = query.Exclude switch
        {
            SpanTermQuery term => [term],
            SpanOrQuery spanOr when spanOr.Clauses.All(static clause => clause is SpanTermQuery) => spanOr.Clauses.Cast<SpanTermQuery>().ToArray(),
            _ => null
        };
        if (excludes is null)
            return false;

        var excludePostings = new PostingsEnum[excludes.Length];
        int opened = 0;
        try
        {
            for (; opened < excludes.Length; opened++)
                excludePostings[opened] = reader.GetPostingsEnumWithPositions(
                    excludes[opened].CachedQualifiedTerm ??= string.Concat(excludes[opened].Field, "\x00", excludes[opened].Term));
            return TryExecuteSpanNearTermQuery(includeNear, reader, excludePostings, query.Boost, globalDFs, ref collector);
        }
        finally
        {
            for (int i = 0; i < opened; i++)
                excludePostings[i].Dispose();
        }
    }

    /// <summary>
    /// Scores a near query over term clauses from their positions. When <paramref name="excludePostings"/>
    /// is given (SpanNot over term excludes), a document matches only if one of its near spans contains
    /// no exclude position, the overlap rule of ADR048.
    /// </summary>
    private bool TryExecuteSpanNearTermQuery(SpanNearQuery query, SegmentReader reader, PostingsEnum[]? excludePostings,
        float boost, Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        int termCount = query.Clauses.Count;
        if (termCount == 0)
            return true;

        var postings = new PostingsEnum[termCount];
        try
        {
            for (int i = 0; i < termCount; i++)
            {
                if (query.Clauses[i] is not SpanTermQuery termQuery)
                    return false;

                var qualifiedTerm = termQuery.CachedQualifiedTerm ??= string.Concat(termQuery.Field, "\x00", termQuery.Term);
                postings[i] = reader.GetPostingsEnumWithPositions(qualifiedTerm);
                if (postings[i].IsExhausted)
                    return true;
            }

            int leaderIdx = 0;
            for (int i = 1; i < termCount; i++)
            {
                if (postings[i].DocFreq < postings[leaderIdx].DocFreq)
                    leaderIdx = i;
            }
            int docBase = reader.DocBase;
            reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);
            bool hasDeletions = reader.HasDeletions;
            var fieldLengths = reader.GetFieldLengthsForQuery(query.Field);
            float avgDocLength = Stats.GetAvgFieldLength(query.Field);

            // Compute scoring factors for every clause, not just the leader.
            // Each clause contributes its own IDF weight to the span score.
            var termFactors = new (float F1, float F2, float F3)[termCount];
            for (int i = 0; i < termCount; i++)
            {
                var clause = (SpanTermQuery)query.Clauses[i];
                var qt = clause.CachedQualifiedTerm!;
                int docFreq = globalDFs.GetValueOrDefault((query.Field, clause.Term), postings[i].DocFreq);
                long collectionFreq = RequiresCollectionStatistics(query.Field)
                    ? GetGlobalCollectionFreq(qt)
                    : 0;
                termFactors[i] = ComputeTermFactors(docFreq, avgDocLength, collectionFreq, query.Field);
            }

            // Each clause scores with its own in-document frequency. Using the traversal leader's
            // frequency for every clause made the score depend on which term was rarest in the
            // segment, so merging could reorder results (ADR048 segment invariance).
            var clauseTfs = new int[termCount];
            var cursors = new int[termCount];
            while (postings[leaderIdx].MoveNextUnchecked(out int docId, out int leaderTf))
            {
                if (hasDeletions && !reader.IsLive(docId))
                    continue;

                bool allMatch = true;
                clauseTfs[leaderIdx] = leaderTf;
                for (int i = 0; i < termCount; i++)
                {
                    if (i == leaderIdx) continue;
                    if (!postings[i].AdvanceUnchecked(docId, out int followerDocId, out int followerTf) ||
                        followerDocId != docId)
                    {
                        allMatch = false;
                        break;
                    }
                    clauseTfs[i] = followerTf;
                }

                if (allMatch && HasNearPositions(postings, cursors, query.Slop, query.InOrder,
                        excludePostings is null ? [] : CollectExcludePositions(excludePostings, docId)))
                {
                    int docLength = fieldLengths is not null && (uint)docId < (uint)fieldLengths.Value.Length
                        ? fieldLengths.Value.Span[docId] : 1;
                    // Sum the clauses' term scores, each from its own frequency.
                    float score = 0;
                    for (int i = 0; i < termCount; i++)
                    {
                        var (f1, f2, f3) = termFactors[i];
                        score += ScoreTerm(
                            f1, f2, f3, clauseTfs[i], docLength, query.Field);
                    }
                    if (Math.Abs(boost - 1.0f) > 1e-6f) score *= boost;
                    collector.Collect(docBase + docId, ApplyFieldBoost(fieldBoosts, docId, score));
                }
            }

            return true;
        }
        finally
        {
            for (int i = 0; i < postings.Length; i++)
                postings[i].Dispose();
        }
    }

    private bool TryExecuteSpanOrTermQuery(SpanOrQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        foreach (var clause in query.Clauses)
        {
            if (clause is not SpanTermQuery)
                return false;
        }

        var seen = EnsureScratch(ref t_patternSeen, reader.MaxDoc);
        var docIds = EnsureScratch(ref t_patternDocIds, reader.MaxDoc);
        int docCount = 0;
        int docBase = reader.DocBase;
        reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);
        bool hasDeletions = reader.HasDeletions;
        float avgDocLength = Stats.GetAvgFieldLength(query.Field);
        var fieldLengths = reader.GetFieldLengthsForQuery(query.Field);
        float boost = query.Boost;

        try
        {
            foreach (var clause in query.Clauses)
            {
                var termQuery = (SpanTermQuery)clause;
                var qualifiedTerm = termQuery.CachedQualifiedTerm ??= string.Concat(termQuery.Field, "\x00", termQuery.Term);
                using var postings = reader.GetPostingsEnum(qualifiedTerm);
                int docFreq = globalDFs.GetValueOrDefault((termQuery.Field, termQuery.Term), postings.DocFreq);
                long collectionFreq = RequiresCollectionStatistics(query.Field)
                    ? GetGlobalCollectionFreq(qualifiedTerm)
                    : 0;
                var (f1, f2, f3) = ComputeTermFactors(docFreq, avgDocLength, collectionFreq, query.Field);

                while (postings.MoveNextUnchecked(out int docId, out int frequency))
                {
                    if ((hasDeletions && !reader.IsLive(docId)) || seen[docId])
                        continue;

                    seen[docId] = true;
                    docIds[docCount++] = docId;
                    int docLength = fieldLengths is not null && (uint)docId < (uint)fieldLengths.Value.Length
                        ? fieldLengths.Value.Span[docId] : 1;
                    float score = ScoreTerm(
                        f1, f2, f3, frequency, docLength, query.Field);
                    if (Math.Abs(boost - 1.0f) > 1e-6f) score *= boost;
                    collector.Collect(docBase + docId, ApplyFieldBoost(fieldBoosts, docId, score));
                }
            }

            return true;
        }
        finally
        {
            for (int i = 0; i < docCount; i++)
            {
                seen[docIds[i]] = false;
                docIds[i] = 0;
            }
        }
    }

    /// <summary>The exclude positions of one document, in ascending order, from every exclude term.</summary>
    private static int[] CollectExcludePositions(PostingsEnum[] excludePostings, int docId)
    {
        List<int>? positions = null;
        foreach (var exclude in excludePostings)
        {
            if (exclude.IsExhausted || !exclude.AdvanceUnchecked(docId, out int excludeDocId, out _) || excludeDocId != docId)
                continue;
            positions ??= [];
            foreach (int position in exclude.GetCurrentPositionsUnchecked())
                positions.Add(position);
        }
        if (positions is null)
            return [];
        positions.Sort();
        return [.. positions];
    }

    /// <summary>
    /// Whether the terms have a span with at most <paramref name="slop"/> positions that none of them fills, and none of
    /// <paramref name="excludePositions"/>. Tries the shortest span from each start, as any longer one has more of both.
    /// </summary>
    private static bool HasNearPositions(PostingsEnum[] postings, int[] cursors, int slop, bool inOrder, int[] excludePositions)
    {
        Array.Clear(cursors);
        if (!inOrder)
        {
            return postings.Length == 2
                ? HasUnorderedNearPositions(postings[0].GetCurrentPositionsUnchecked(), postings[1].GetCurrentPositionsUnchecked(), slop, excludePositions)
                : HasUnorderedNearPositions(postings, cursors, slop, excludePositions);
        }

        foreach (int first in postings[0].GetCurrentPositionsUnchecked())
        {
            int last = first;
            for (int i = 1; i < postings.Length; i++)
            {
                var positions = postings[i].GetCurrentPositionsUnchecked();
                while (cursors[i] < positions.Length && positions[cursors[i]] <= last)
                    cursors[i]++;
                if (cursors[i] == positions.Length)
                    return false;
                last = positions[cursors[i]];
            }

            if ((long)last - first + 1 - postings.Length <= slop && !ContainsExclude(excludePositions, first, last))
                return true;
        }

        return false;
    }

    /// <summary>Two-term form of <see cref="HasUnorderedNearPositions(PostingsEnum[], int[], int, int[])"/>.</summary>
    private static bool HasUnorderedNearPositions(ReadOnlySpan<int> left, ReadOnlySpan<int> right, int slop, int[] excludePositions)
    {
        int i = 0;
        int j = 0;
        while (i < left.Length && j < right.Length)
        {
            int first = Math.Min(left[i], right[j]);
            int last = Math.Max(left[i], right[j]);
            if ((long)last - first - 1 <= slop && !ContainsExclude(excludePositions, first, last))
                return true;
            if (left[i] == first)
                i++;
            else
                j++;
        }

        return false;
    }

    private static bool HasUnorderedNearPositions(PostingsEnum[] postings, int[] cursors, int slop, int[] excludePositions)
    {
        while (true)
        {
            int firstClause = 0;
            int first = int.MaxValue;
            int last = int.MinValue;
            for (int i = 0; i < postings.Length; i++)
            {
                var positions = postings[i].GetCurrentPositionsUnchecked();
                if (cursors[i] == positions.Length)
                    return false;

                int position = positions[cursors[i]];
                last = Math.Max(last, position);
                if (position < first)
                {
                    first = position;
                    firstClause = i;
                }
            }

            if ((long)last - first + 1 - postings.Length <= slop && !ContainsExclude(excludePositions, first, last))
                return true;
            cursors[firstClause]++;
        }
    }

    private static bool ContainsExclude(int[] sortedPositions, int low, int high)
    {
        int index = Array.BinarySearch(sortedPositions, low);
        if (index < 0) index = ~index;
        return index < sortedPositions.Length && sortedPositions[index] <= high;
    }

    private List<Span> CollectSpans(SpanQuery query, SegmentReader reader)
    {
        switch (query)
        {
            case SpanTermQuery term:
                {
                    var spans = new List<Span>();
                    CollectTermSpans(reader, term.CachedQualifiedTerm ??= string.Concat(term.Field, "\x00", term.Term), spans);
                    return spans;
                }
            case SpanNearQuery near:
                return CollectNearSpans(near.Clauses, clause => CollectSpans(clause, reader), near.Slop, near.InOrder);
            case SpanOrQuery or:
                return [.. or.Clauses.SelectMany(clause => CollectSpans(clause, reader))];
            case SpanNotQuery not:
                return FilterSpans(CollectSpans(not.Include, reader), CollectSpans(not.Exclude, reader), static (include, exclude) => !exclude.Exists(other => Overlaps(include, other)));
            case SpanFirstQuery first:
                return CollectSpans(first.Match, reader).FindAll(span => span.End <= first.End);
            case SpanContainingQuery containing:
                return FilterSpans(CollectSpans(containing.Big, reader), CollectSpans(containing.Little, reader), static (big, little) => little.Exists(other => Contains(big, other)));
            case SpanWithinQuery within:
                return FilterSpans(CollectSpans(within.Little, reader), CollectSpans(within.Big, reader), static (little, big) => big.Exists(other => Contains(other, little)));
            case FieldMaskingSpanQuery masking:
                return CollectSpans(masking.MaskedQuery, reader);
            case SpanMultiTermQueryWrapper multiTerm:
                {
                    var spans = new List<Span>();
                    CollectMultiTermSpans(multiTerm, reader, spans, _config.UseFuzzyExpansionCache);
                    return spans;
                }
            default:
                return [];
        }
    }

    /// <summary>Two spans overlap when each starts before the other ends (end positions are exclusive).</summary>
    private static bool Overlaps(Span include, Span exclude)
        => exclude.Start < include.End && include.Start < exclude.End;

    private static bool Contains(Span big, Span little)
        => big.Start <= little.Start && big.End >= little.End;

    /// <summary>Keeps the spans that <paramref name="keep"/> accepts, given the other spans in the same document.</summary>
    private static List<Span> FilterSpans(List<Span> spans, List<Span> others, Func<Span, List<Span>, bool> keep)
    {
        if (spans.Count == 0)
            return spans;

        var othersByDocument = GroupSpansByDoc(others);
        return spans.FindAll(span => keep(span, othersByDocument.TryGetValue(span.DocId, out var inDocument) ? inDocument : []));
    }

    /// <summary>
    /// Takes one span from every clause, with at most <paramref name="slop"/> positions between them in total (ADR068).
    /// Spans in order don't overlap. Otherwise they may, and count for their whole length each. With
    /// <paramref name="documentsOnly"/>, each document that has a match gives one span without meaningful positions.
    /// </summary>
    private static List<Span> CollectNearSpans<T>(
        IReadOnlyList<T> clauses, Func<T, List<Span>> collect, int slop, bool inOrder, bool documentsOnly = false)
    {
        var spansByDocument = new Dictionary<int, List<Span>>[clauses.Count];
        for (int i = 0; i < clauses.Count; i++)
        {
            spansByDocument[i] = GroupSpansByDoc(collect(clauses[i]));
            if (spansByDocument[i].Count == 0)
                return [];
        }

        var results = new List<Span>();
        if (clauses.Count == 0)
            return results;

        var matches = new HashSet<(int Start, int End, long Filled)>();
        var longer = new HashSet<(int Start, int End, long Filled)>();

        var inDocument = new List<Span>[clauses.Count];
        foreach (int docId in spansByDocument[0].Keys)
        {
            if (Array.TrueForAll(spansByDocument, clause => clause.ContainsKey(docId)))
            {
                for (int i = 0; i < inDocument.Length; i++)
                    inDocument[i] = spansByDocument[i][docId];
                if (documentsOnly && HasNearMatch(inDocument, slop, inOrder) is { } hasMatch)
                {
                    if (hasMatch)
                        results.Add(new Span(docId, 0, 0));
                    continue;
                }

                CollectNearSpans(inDocument, slop, inOrder, ref matches, ref longer);
                foreach (var (start, end, _) in matches)
                    results.Add(new Span(docId, start, end));
            }
        }

        return results;
    }

    /// <summary>
    /// Tells whether one document has a match, without listing them: a long document can have one for every pair of
    /// positions. Returns <see langword="null"/> when only listing them can tell.
    /// </summary>
    private static bool? HasNearMatch(List<Span>[] clauses, int slop, bool inOrder)
        => inOrder ? HasOrderedNearMatch(clauses, slop) : HasUnorderedNearMatch(clauses, slop);

    /// <summary>Keeps, for each span of a clause, the fewest free positions in any chain of spans that ends with it.</summary>
    private static bool HasOrderedNearMatch(List<Span>[] clauses, int slop)
    {
        var chains = clauses[0].ConvertAll(static span => (End: (long)span.End, Free: 0L));
        for (int i = 1; i < clauses.Length && chains.Count != 0; i++)
        {
            chains.Sort(static (left, right) => left.End.CompareTo(right.End));
            var spans = new List<Span>(clauses[i]);
            spans.Sort(static (left, right) => left.Start.CompareTo(right.Start));

            var longer = new List<(long End, long Free)>(spans.Count);
            int next = 0;
            long best = long.MaxValue;
            foreach (var span in spans)
            {
                for (; next < chains.Count && chains[next].End <= span.Start; next++)
                    best = Math.Min(best, chains[next].Free - chains[next].End);
                if (best != long.MaxValue && best + span.Start <= slop)
                    longer.Add((span.End, best + span.Start));
            }

            chains = longer;
        }

        return chains.Count != 0;
    }

    /// <summary>
    /// From each start, takes the span of every clause that ends first. That finds a match whenever each clause has
    /// spans of one length, as words do. With several lengths, a longer span can leave fewer positions free.
    /// </summary>
    private static bool? HasUnorderedNearMatch(List<Span>[] clauses, int slop)
    {
        var sorted = new Span[clauses.Length][];
        bool oneLength = true;
        for (int i = 0; i < clauses.Length; i++)
        {
            var spans = sorted[i] = [.. clauses[i]];
            Array.Sort(spans, static (left, right) => left.Start.CompareTo(right.Start));
            int length = spans[0].End - spans[0].Start;
            oneLength &= Array.TrueForAll(spans, span => span.End - span.Start == length);
            for (int j = spans.Length - 2; j >= 0; j--)
            {
                // A later span that ends first is at least as good from every start that allows this one.
                if (spans[j + 1].End < spans[j].End)
                    spans[j] = spans[j + 1];
            }
        }

        var starts = new SortedSet<int>(clauses.SelectMany(static spans => spans.Select(static span => span.Start)));
        var next = new int[clauses.Length];
        foreach (int start in starts)
        {
            long end = long.MinValue, filled = 0;
            for (int i = 0; i < clauses.Length; i++)
            {
                while (next[i] < sorted[i].Length && sorted[i][next[i]].Start < start)
                    next[i]++;
                if (next[i] == sorted[i].Length)
                    return oneLength ? false : null;
                var span = sorted[i][next[i]];
                end = Math.Max(end, span.End);
                filled += (long)span.End - span.Start;
            }

            if (end - start - filled <= slop)
                return true;
        }

        return oneLength ? false : null;
    }

    /// <summary>Finds the matches in one document. Matches that cover the same positions are one match.</summary>
    private static void CollectNearSpans(
        List<Span>[] clauses,
        int slop,
        bool inOrder,
        ref HashSet<(int Start, int End, long Filled)> matches,
        ref HashSet<(int Start, int End, long Filled)> longer)
    {
        matches.Clear();
        foreach (var span in clauses[0])
            matches.Add((span.Start, span.End, (long)span.End - span.Start));

        // A later clause can fill at most its longest span's length of a gap, and nothing when the spans are in order.
        long[] canStillFill = inOrder ? [] : new long[clauses.Length];
        for (int i = canStillFill.Length - 2; i >= 0; i--)
            canStillFill[i] = canStillFill[i + 1] + clauses[i + 1].Max(static span => (long)span.End - span.Start);

        // Keeping each set of positions once limits the work when words are repeated, where the number of
        // combinations grows with every clause.
        for (int i = 1; i < clauses.Length; i++)
        {
            longer.Clear();
            foreach (var (start, end, filled) in matches)
            {
                foreach (var span in clauses[i])
                {
                    if (inOrder && span.Start < end)
                        continue;

                    int newStart = Math.Min(start, span.Start);
                    int newEnd = Math.Max(end, span.End);
                    long newFilled = filled + span.End - span.Start;
                    if (newEnd - newStart - newFilled - (inOrder ? 0 : canStillFill[i]) <= slop)
                        longer.Add((newStart, newEnd, newFilled));
                }
            }

            (matches, longer) = (longer, matches);
        }
    }

    private void CollectMultiTermSpans(
        SpanMultiTermQueryWrapper query,
        SegmentReader reader,
        List<Span> spans,
        bool useFuzzyExpansionCache)
    {
        string fieldPrefix = string.Concat(query.Field, "\0");
        switch (query.Match)
        {
            case PrefixQuery prefix:
                foreach (var match in reader.GetTermsWithPrefix(
                             string.Concat(fieldPrefix, prefix.Prefix)))
                {
                    CollectTermSpans(reader, match.Term, spans);
                }
                break;
            case WildcardQuery wildcard:
                foreach (var match in reader.GetTermsMatching(fieldPrefix, wildcard.Pattern))
                    CollectTermSpans(reader, match.Term, spans);
                break;
            case FuzzyQuery fuzzy:
                var fuzzyMatches = CurrentFuzzyQueryExecutionContext?.GetMatches(fuzzy, reader)
                    ?? reader.GetFuzzyMatches(
                        fieldPrefix,
                        fuzzy.Term,
                        fuzzy.MaxEdits,
                        fuzzy.MaxExpansions,
                        useFuzzyExpansionCache);
                foreach (var match in fuzzyMatches)
                {
                    CollectTermSpans(reader, match.Term, spans);
                }
                break;
            case RegexpQuery regex:
                foreach (var match in reader.GetTermsMatchingRegex(fieldPrefix, regex.CompiledRegex))
                    CollectTermSpans(reader, match.Term, spans);
                break;
            case TermRangeQuery range:
                foreach (var match in reader.GetTermsInRange(
                    fieldPrefix,
                    range.LowerTerm,
                    range.UpperTerm,
                    range.IncludeLower,
                    range.IncludeUpper))
                {
                    CollectTermSpans(reader, match.Term, spans);
                }
                break;
        }
    }

    private static void CollectTermSpans(
        SegmentReader reader,
        string qualifiedTerm,
        List<Span> spans)
    {
        using var postings = reader.GetPostingsEnumWithPositions(qualifiedTerm);
        while (postings.MoveNext())
        {
            if (!reader.IsLive(postings.DocId))
                continue;

            foreach (int position in postings.GetCurrentPositions())
                spans.Add(new Span(postings.DocId, position, position + 1));
        }
    }

    private static List<Span> CollectIntervals(IntervalsSource source, SegmentReader reader)
    {
        switch (source)
        {
            case IntervalsTermSource term:
                {
                    var spans = new List<Span>();
                    CollectTermSpans(reader, term.CachedQualifiedTerm ??= string.Concat(term.Field, "\x00", term.Term), spans);
                    return spans;
                }
            case IntervalsPhraseSource phrase:
                return CollectNearSpans(
                    phrase.Terms,
                    term =>
                    {
                        var spans = new List<Span>();
                        CollectTermSpans(reader, string.Concat(phrase.Field, "\x00", term), spans);
                        return spans;
                    },
                    slop: 0,
                    inOrder: true);
            case IntervalsOrSource or:
                return [.. or.Sources.SelectMany(child => CollectIntervals(child, reader))];
            case IntervalsOrderedSource ordered:
                return CollectNearSpans(ordered.Sources, child => CollectIntervals(child, reader), ordered.MaxGaps, inOrder: true);
            case IntervalsUnorderedSource unordered:
                return CollectNearSpans(unordered.Sources, child => CollectIntervals(child, reader), unordered.MaxGaps, inOrder: false);
            case IntervalsContainingSource containing:
                return FilterSpans(CollectIntervals(containing.Outer, reader), CollectIntervals(containing.Inner, reader), static (outer, inner) => inner.Exists(other => Contains(outer, other)));
            case IntervalsContainedBySource contained:
                return FilterSpans(CollectIntervals(contained.Inner, reader), CollectIntervals(contained.Outer, reader), static (inner, outer) => outer.Exists(other => Contains(other, inner)));
            case IntervalsNotContainingSource notContaining:
                return FilterSpans(CollectIntervals(notContaining.Outer, reader), CollectIntervals(notContaining.Inner, reader), static (outer, inner) => !inner.Exists(other => Contains(outer, other)));
            default:
                return [];
        }
    }

    private static Dictionary<int, List<Span>> GroupSpansByDoc(IEnumerable<Span> spans)
    {
        var grouped = new Dictionary<int, List<Span>>();
        foreach (var span in spans)
        {
            if (!grouped.TryGetValue(span.DocId, out var list))
            {
                list = [];
                grouped[span.DocId] = list;
            }

            list.Add(span);
        }

        return grouped;
    }
}
