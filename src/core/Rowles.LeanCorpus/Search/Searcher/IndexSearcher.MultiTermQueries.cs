
using Rowles.LeanCorpus.Codecs.Fst;

namespace Rowles.LeanCorpus.Search.Searcher;

public sealed partial class IndexSearcher
{
    private void ExecutePrefixQuery(PrefixQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector,
        Query? expansionKey = null)
    {
        bool hasShared = TryGetSharedExpansion(expansionKey ?? query, reader, out var shared);
        var qualifiedPrefix = $"{query.Field}\x00{query.Prefix}";
        float boost = query.Boost;
        float avgDocLength = Stats.GetAvgFieldLength(query.Field);
        int docBase = reader.DocBase;
        var fieldLengths = reader.GetFieldLengthsForQuery(query.Field);
        reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);
        var scores = EnsureScratch(ref Scratch.PatternScores, reader.MaxDoc);
        var seen = EnsureScratch(ref Scratch.PatternSeen, reader.MaxDoc);
        var docIds = EnsureScratch(ref Scratch.PatternDocIds, reader.MaxDoc);
        int docCount = 0;

        try
        {
            if (globalDFs.Count == 0 && !RequiresCollectionStatistics(query.Field))
            {
                IReadOnlyList<long> matchingOffsets = hasShared
                    ? SharedOffsets(shared)
                    : reader.GetTermOffsetsWithPrefix(qualifiedPrefix);
                if (matchingOffsets.Count == 0) return;

                foreach (var postingsOffset in matchingOffsets)
                {
                    using var postings = reader.GetPostingsEnumAtOffset(postingsOffset);
                    if (postings.IsExhausted) continue;

                    var (f1, f2, f3) = ComputeTermFactors(postings.DocFreq, avgDocLength, 0, query.Field);
                    AccumulatePostingsScores(reader, postings, f1, f2, f3, query.Field,
                        fieldLengths, fieldBoosts, boost, scores, seen, docIds, ref docCount);
                }

                CollectAccumulatedScores(scores, docIds, docCount, docBase, ref collector);
                return;
            }

            IReadOnlyList<(string Term, long Offset)> matchingTerms = hasShared
                ? shared
                : reader.GetTermsWithPrefix(qualifiedPrefix);
            if (matchingTerms.Count == 0) return;

            foreach (var (qualifiedTerm, postingsOffset) in matchingTerms)
            {
                using var postings = reader.GetPostingsEnumAtOffset(postingsOffset);
                if (postings.IsExhausted) continue;

                int docFreq = postings.DocFreq;
                if (globalDFs.Count > 0)
                {
                    var termPart = qualifiedTerm.AsSpan(query.Field.Length + 1).ToString();
                    docFreq = globalDFs.GetValueOrDefault((query.Field, termPart), docFreq);
                }
                long collectionFreq = RequiresCollectionStatistics(query.Field)
                    ? GetGlobalCollectionFreq(qualifiedTerm)
                    : 0;
                var (f1, f2, f3) = ComputeTermFactors(docFreq, avgDocLength, collectionFreq, query.Field);

                AccumulatePostingsScores(reader, postings, f1, f2, f3, query.Field,
                    fieldLengths, fieldBoosts, boost, scores, seen, docIds, ref docCount);
            }

            CollectAccumulatedScores(scores, docIds, docCount, docBase, ref collector);
        }
        finally
        {
            ClearAccumulatedScores(scores, seen, docIds, docCount);
        }
    }

    private void ExecuteWildcardQuery(WildcardQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        if (WildcardPattern.TryGetTrailingStarPrefix(query.Pattern, out var prefix))
        {
            var prefixQuery = new PrefixQuery(query.Field, prefix, query.MaximumExpansions) { Boost = query.Boost };
            ExecutePrefixQuery(prefixQuery, reader, globalDFs, ref collector, expansionKey: query);
            return;
        }

        // Extract leading literal prefix before the first wildcard to narrow FST subtree.
        // Only use prefix narrowing when the prefix is at least 2 characters. For 1-char
        // prefixes the FST subtree is too broad and the filtering overhead dominates.
        bool hasShared = TryGetSharedExpansion(query, reader, out var shared);
        var (leadingPrefix, suffixPattern) = WildcardPattern.SplitLeadingLiteral(query.Pattern);
        bool usePrefixNarrowing = leadingPrefix.Length >= 2;
        var fieldPrefix = usePrefixNarrowing
            ? $"{query.Field}\x00{leadingPrefix}"
            : $"{query.Field}\x00";
        float boost = query.Boost;
        float avgDocLength = Stats.GetAvgFieldLength(query.Field);
        int docBase = reader.DocBase;
        var fieldLengths = reader.GetFieldLengthsForQuery(query.Field);
        reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);
        var scores = EnsureScratch(ref Scratch.PatternScores, reader.MaxDoc);
        var seen = EnsureScratch(ref Scratch.PatternSeen, reader.MaxDoc);
        var docIds = EnsureScratch(ref Scratch.PatternDocIds, reader.MaxDoc);
        int docCount = 0;

        try
        {
            if (globalDFs.Count == 0 && !RequiresCollectionStatistics(query.Field))
            {
                IReadOnlyList<long> matchingOffsets;
                if (hasShared)
                {
                    matchingOffsets = SharedOffsets(shared);
                }
                else if (!usePrefixNarrowing)
                {
                    matchingOffsets = reader.GetTermOffsetsMatching(fieldPrefix, query.Pattern.AsSpan());
                }
                else
                {
                    matchingOffsets = reader.GetTermOffsetsMatchingWithPrefix(
                        query.Field, leadingPrefix, suffixPattern.AsSpan());
                }
                if (matchingOffsets.Count == 0) return;

                foreach (var postingsOffset in matchingOffsets)
                {
                    using var postings = reader.GetPostingsEnumAtOffset(postingsOffset);
                    if (postings.IsExhausted) continue;
                    var (f1, f2, f3) = ComputeTermFactors(postings.DocFreq, avgDocLength, 0, query.Field);
                    AccumulatePostingsScores(reader, postings, f1, f2, f3, query.Field,
                        fieldLengths, fieldBoosts, boost, scores, seen, docIds, ref docCount);
                }

                CollectAccumulatedScores(scores, docIds, docCount, docBase, ref collector);
                return;
            }

            IReadOnlyList<(string Term, long Offset)> matchingTerms;
            if (hasShared)
            {
                matchingTerms = shared;
            }
            else if (!usePrefixNarrowing)
            {
                matchingTerms = reader.GetTermsMatching(fieldPrefix, query.Pattern.AsSpan());
            }
            else
            {
                matchingTerms = reader.GetTermsMatchingWithPrefix(
                    query.Field, leadingPrefix, suffixPattern.AsSpan());
            }
            if (matchingTerms.Count == 0) return;

            foreach (var (qualifiedTerm, postingsOffset) in matchingTerms)
            {
                using var postings = reader.GetPostingsEnumAtOffset(postingsOffset);
                if (postings.IsExhausted) continue;

                int docFreq = postings.DocFreq;
                var termPart = qualifiedTerm.AsSpan(query.Field.Length + 1).ToString();
                docFreq = globalDFs.GetValueOrDefault((query.Field, termPart), docFreq);
                long collectionFreq = RequiresCollectionStatistics(query.Field)
                    ? GetGlobalCollectionFreq(qualifiedTerm)
                    : 0;
                var (f1, f2, f3) = ComputeTermFactors(docFreq, avgDocLength, collectionFreq, query.Field);

                AccumulatePostingsScores(reader, postings, f1, f2, f3, query.Field,
                    fieldLengths, fieldBoosts, boost, scores, seen, docIds, ref docCount);
            }

            CollectAccumulatedScores(scores, docIds, docCount, docBase, ref collector);
        }
        finally
        {
            ClearAccumulatedScores(scores, seen, docIds, docCount);
        }
    }

    private static long[] SharedOffsets(IReadOnlyList<(string Term, long Offset)> terms)
    {
        var offsets = new long[terms.Count];
        for (int i = 0; i < offsets.Length; i++)
            offsets[i] = terms[i].Offset;
        return offsets;
    }

    private void AccumulatePostingsScores(SegmentReader reader, PostingsEnum postings,
        float f1, float f2, float f3, string field,
        ReadOnlyMemory<int>? fieldLengths, float[]? fieldBoosts, float boost,
        float[] scores, bool[] seen, int[] docIds, ref int docCount)
    {
        while (postings.MoveNextUnchecked(out int docId, out int tf))
        {
            if (!reader.IsLive(docId)) continue;

            int docLength = fieldLengths is not null && (uint)docId < (uint)fieldLengths.Value.Length
                ? fieldLengths.Value.Span[docId] : 1;
            float score = ScoreTerm(f1, f2, f3, tf, docLength, field);
            score *= boost;
            score = ApplyFieldBoost(fieldBoosts, docId, score);
            if (!seen[docId])
            {
                seen[docId] = true;
                docIds[docCount++] = docId;
            }
            scores[docId] += score;
        }
    }

    private static void CollectAccumulatedScores(float[] scores, int[] docIds, int docCount, int docBase,
        ref TopNCollector collector)
    {
        for (int i = 0; i < docCount; i++)
        {
            int docId = docIds[i];
            collector.Collect(docBase + docId, scores[docId]);
        }
    }

    private static void ClearAccumulatedScores(float[] scores, bool[] seen, int[] docIds, int docCount)
    {
        for (int i = 0; i < docCount; i++)
        {
            int docId = docIds[i];
            scores[docId] = 0;
            seen[docId] = false;
            docIds[i] = 0;
        }
    }

    /// <summary>
    /// Extracts the literal characters every whole-term match must start with (ADR048). Walks the
    /// pattern from the start, skipping a leading <c>^</c>, and collects literal characters and
    /// escaped punctuation until a metacharacter. A literal followed by a quantifier is optional, so
    /// it is not part of the prefix; an escaped letter or digit is a class such as <c>\d</c>, so it
    /// ends the prefix; and any alternation makes the prefix unsafe, so none is returned.
    /// </summary>
    internal static bool TryGetRegexLiteralPrefix(string pattern, out string prefix)
    {
        prefix = string.Empty;
        if (string.IsNullOrEmpty(pattern) || pattern.Contains('|'))
            return false;

        int index = pattern[0] == '^' ? 1 : 0;
        var literals = new System.Text.StringBuilder();
        while (index < pattern.Length)
        {
            char c = pattern[index];
            char literal;
            int width;
            if (c == '\\')
            {
                if (index + 1 >= pattern.Length || char.IsLetterOrDigit(pattern[index + 1]))
                    break;
                literal = pattern[index + 1];
                width = 2;
            }
            else if (c is '.' or '*' or '+' or '?' or '[' or '(' or '{' or '$' or ')' or ']' or '}')
            {
                break;
            }
            else
            {
                literal = c;
                width = 1;
            }

            int next = index + width;
            if (next < pattern.Length && pattern[next] is '*' or '+' or '?' or '{')
                break;
            literals.Append(literal);
            index = next;
        }

        prefix = literals.ToString();
        return prefix.Length > 0;
    }

    /// <summary>
    /// The literal-prefix and contains routes are exact only for the default matching rules;
    /// options such as case-insensitive matching take the general route.
    /// </summary>
    private static bool UsesDefaultRegexMatching(System.Text.RegularExpressions.Regex regex)
        => (regex.Options & ~(System.Text.RegularExpressions.RegexOptions.CultureInvariant |
                              System.Text.RegularExpressions.RegexOptions.ExplicitCapture)) == 0;

    internal static bool TryGetSimpleContainsRegexLiteral(string pattern, out string literal)
    {
        literal = string.Empty;
        if (pattern.Length <= 4 || !pattern.StartsWith(".*", StringComparison.Ordinal) ||
            !pattern.EndsWith(".*", StringComparison.Ordinal))
        {
            return false;
        }

        var candidate = pattern.AsSpan(2, pattern.Length - 4);
        if (candidate.Length == 0)
            return false;

        for (int i = 0; i < candidate.Length; i++)
        {
            char c = candidate[i];
            // A line feed in the literal would need the regex's line-terminator rule around it, so
            // such patterns take a verified route.
            if (c > 0x7F || c is '.' or '*' or '+' or '?' or '[' or '(' or '{' or '|' or '\\' or '^' or '$' or '\n')
                return false;
        }

        literal = candidate.ToString();
        return true;
    }

    private void ExecuteFuzzyQuery(FuzzyQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        var fieldPrefix = $"{query.Field}\x00";
        var matchingTerms = CurrentFuzzyQueryExecutionContext?.GetMatches(query, reader)
            ?? reader.GetFuzzyMatches(
                fieldPrefix,
                query.Term.AsSpan(),
                query.MaxEdits,
                query.MaxExpansions,
                _config.UseFuzzyExpansionCache);
        if (matchingTerms.Count == 0) return;

        float boost = query.Boost;
        float avgDocLength = Stats.GetAvgFieldLength(query.Field);
        int docBase = reader.DocBase;
        var fieldLengths = reader.GetFieldLengthsForQuery(query.Field);
        reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);
        var scores = EnsureScratch(ref Scratch.PatternScores, reader.MaxDoc);
        var seen = EnsureScratch(ref Scratch.PatternSeen, reader.MaxDoc);
        var docIds = EnsureScratch(ref Scratch.PatternDocIds, reader.MaxDoc);
        int docCount = 0;

        try
        {
            foreach (var (qualifiedTerm, postingsOffset, distance) in matchingTerms)
            {
                using var postings = reader.GetPostingsEnumAtOffset(postingsOffset);
                if (postings.IsExhausted) continue;

                float distanceFactor = 1.0f - ((float)distance / (query.MaxEdits + 1));
                int docFreq = postings.DocFreq;
                if (globalDFs.Count > 0)
                {
                    var termStr = qualifiedTerm.AsSpan(query.Field.Length + 1).ToString();
                    docFreq = globalDFs.GetValueOrDefault((query.Field, termStr), docFreq);
                }
                long collectionFreq = RequiresCollectionStatistics(query.Field)
                    ? GetGlobalCollectionFreq(qualifiedTerm)
                    : 0;
                var (f1, f2, f3) = ComputeTermFactors(docFreq, avgDocLength, collectionFreq, query.Field);

                while (postings.MoveNextUnchecked(out int docId, out int tf))
                {
                    if (!reader.IsLive(docId)) continue;

                    int docLength = fieldLengths is not null && (uint)docId < (uint)fieldLengths.Value.Length
                        ? fieldLengths.Value.Span[docId] : 1;
                    float score = ScoreTerm(
                        f1, f2, f3, tf, docLength, query.Field) * distanceFactor;
                    score *= boost;
                    score = ApplyFieldBoost(fieldBoosts, docId, score);
                    if (!seen[docId])
                    {
                        seen[docId] = true;
                        docIds[docCount++] = docId;
                    }
                    scores[docId] += score;
                }
            }

            CollectAccumulatedScores(scores, docIds, docCount, docBase, ref collector);
        }
        finally
        {
            ClearAccumulatedScores(scores, seen, docIds, docCount);
        }
    }

    private void ExecuteTermRangeQuery(TermRangeQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        if (!TryGetSharedExpansion(query, reader, out var matchingTerms))
        {
            matchingTerms = reader.GetTermsInRange($"{query.Field}\x00", query.LowerTerm, query.UpperTerm,
                query.IncludeLower, query.IncludeUpper);
        }
        if (matchingTerms.Count == 0) return;

        float boost = query.Boost;
        float avgDocLength = Stats.GetAvgFieldLength(query.Field);
        var fieldLengths = reader.GetFieldLengthsForQuery(query.Field);
        reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);
        // Collect a document with several terms in the range once, with its scores summed (ADR048).
        var scores = EnsureScratch(ref Scratch.PatternScores, reader.MaxDoc);
        var seen = EnsureScratch(ref Scratch.PatternSeen, reader.MaxDoc);
        var docIds = EnsureScratch(ref Scratch.PatternDocIds, reader.MaxDoc);
        int docCount = 0;

        try
        {
            foreach (var (qualifiedTerm, postingsOffset) in matchingTerms)
            {
                using var postings = reader.GetPostingsEnumAtOffset(postingsOffset);
                if (postings.IsExhausted) continue;

                int docFreq = GlobalDocFreq(globalDFs, query.Field, qualifiedTerm, postings.DocFreq);
                long collectionFreq = RequiresCollectionStatistics(query.Field)
                    ? GetGlobalCollectionFreq(qualifiedTerm)
                    : 0;
                var (f1, f2, f3) = ComputeTermFactors(docFreq, avgDocLength, collectionFreq, query.Field);
                AccumulatePostingsScores(reader, postings, f1, f2, f3, query.Field,
                    fieldLengths, fieldBoosts, boost, scores, seen, docIds, ref docCount);
            }

            CollectAccumulatedScores(scores, docIds, docCount, reader.DocBase, ref collector);
        }
        finally
        {
            ClearAccumulatedScores(scores, seen, docIds, docCount);
        }
    }

    private void ExecuteRegexpQuery(RegexpQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs, ref TopNCollector collector)
    {
        var fieldPrefix = $"{query.Field}\x00";
        var regex = query.CompiledRegex;

        // Admission or global statistics already walked this reader: verify and score those terms.
        if (TryGetSharedExpansion(query, reader, out var shared))
        {
            if (shared.Count > 0)
                ExecuteRegexpFromCandidates(query, reader, globalDFs, ref collector, shared, fieldPrefix, regex);
            return;
        }

        // Fast path: literal-contains pattern (e.g. .*nation.*)
        if (UsesDefaultRegexMatching(regex) && TryGetSimpleContainsRegexLiteral(query.Pattern, out var literal))
        {
            if (globalDFs.Count == 0 && !RequiresCollectionStatistics(query.Field))
            {
                ExecuteRegexpContainsQuery(query, reader, fieldPrefix, literal, ref collector);
                return;
            }

            // Across segments the contains walk also returns each term, so it can score with the
            // global document frequency without a regex scan of the whole dictionary.
            ExecuteRegexpFromCandidates(query, reader, globalDFs, ref collector,
                reader.GetTermsContaining(fieldPrefix, literal), fieldPrefix, regex);
            return;
        }

        // Fast path: prefix-literal extraction (e.g. gov.*ment → prefix "gov", mark.* → prefix "mark")
        // Enumerate only the FST subtree matching the literal prefix, then regex-verify each term.
        if (UsesDefaultRegexMatching(regex) && TryGetRegexLiteralPrefix(query.Pattern, out var prefix) && prefix.Length >= 1)
        {
            var qualifiedPrefix = string.Concat(fieldPrefix, prefix);
            var candidateTerms = reader.GetTermsWithPrefix(qualifiedPrefix);
            ExecuteRegexpFromCandidates(query, reader, globalDFs, ref collector, candidateTerms, fieldPrefix, regex);
            return;
        }

        // Fallback: full FST enumeration with regex filter (expensive, only for complex patterns).
        var matchingTerms = reader.GetTermsMatchingRegex(fieldPrefix, regex);
        if (matchingTerms.Count == 0) return;
        ExecuteRegexpFromCandidates(query, reader, globalDFs, ref collector, matchingTerms, fieldPrefix, regex);
    }

    private void ExecuteRegexpFromCandidates(RegexpQuery query, SegmentReader reader,
        Dictionary<(string Field, string Term), int> globalDFs,
        ref TopNCollector collector,
        IReadOnlyList<(string Term, long Offset)> candidates,
        string fieldPrefix,
        System.Text.RegularExpressions.Regex regex)
    {
        float boost = query.Boost;
        float avgDocLength = Stats.GetAvgFieldLength(query.Field);
        int docBase = reader.DocBase;
        var fieldLengths = reader.GetFieldLengthsForQuery(query.Field);
        reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);
        // Accumulate per document, as the prefix route does (ADR048): a document matching several
        // terms is collected once with its scores summed, so TotalHits counts unique documents.
        var scores = EnsureScratch(ref Scratch.PatternScores, reader.MaxDoc);
        var seen = EnsureScratch(ref Scratch.PatternSeen, reader.MaxDoc);
        var docIds = EnsureScratch(ref Scratch.PatternDocIds, reader.MaxDoc);
        int docCount = 0;

        try
        {
            foreach (var (qualifiedTerm, postingsOffset) in candidates)
            {
                // Verify the term matches the whole-term regex.
                var bareTerm = qualifiedTerm.AsSpan(fieldPrefix.Length);
                if (!regex.IsMatch(bareTerm))
                    continue;

                using var postings = reader.GetPostingsEnumAtOffset(postingsOffset);
                if (postings.IsExhausted) continue;

                int docFreq = GlobalDocFreq(globalDFs, query.Field, qualifiedTerm, postings.DocFreq);
                long collectionFreq = RequiresCollectionStatistics(query.Field)
                    ? GetGlobalCollectionFreq(qualifiedTerm)
                    : 0;
                var (f1, f2, f3) = ComputeTermFactors(docFreq, avgDocLength, collectionFreq, query.Field);
                AccumulatePostingsScores(reader, postings, f1, f2, f3, query.Field,
                    fieldLengths, fieldBoosts, boost, scores, seen, docIds, ref docCount);
            }

            CollectAccumulatedScores(scores, docIds, docCount, docBase, ref collector);
        }
        finally
        {
            ClearAccumulatedScores(scores, seen, docIds, docCount);
        }
    }

    /// <summary>
    /// The document frequency to score an expanded term with: the precomputed global value when the
    /// search spans several segments, otherwise the segment's own, which is then global (ADR048).
    /// </summary>
    private static int GlobalDocFreq(
        Dictionary<(string Field, string Term), int> globalDFs, string field, string qualifiedTerm, int segmentDocFreq)
    {
        if (globalDFs.Count == 0)
            return segmentDocFreq;
        return globalDFs.TryGetValue((field, qualifiedTerm[(field.Length + 1)..]), out int docFreq) ? docFreq : segmentDocFreq;
    }

    private void ExecuteRegexpContainsQuery(RegexpQuery query, SegmentReader reader, string fieldPrefix,
        string literal, ref TopNCollector collector)
    {
        // Under default options '.' does not match '\n', so an anchored '.*literal.*' rejects any term
        // with a line feed outside the literal, and the literal has none. Skipping those terms keeps
        // this unverified route equal to the verified ones.
        var matchingOffsets = reader.GetTermOffsetsContaining(fieldPrefix, literal.AsSpan(), skipLineFeedTerms: true);
        if (matchingOffsets.Count == 0) return;

        float boost = query.Boost;
        float avgDocLength = Stats.GetAvgFieldLength(query.Field);
        int docBase = reader.DocBase;
        var fieldLengths = reader.GetFieldLengthsForQuery(query.Field);
        reader.TryGetFieldBoosts(query.Field, out var fieldBoosts);
        var scores = EnsureScratch(ref Scratch.PatternScores, reader.MaxDoc);
        var seen = EnsureScratch(ref Scratch.PatternSeen, reader.MaxDoc);
        var docIds = EnsureScratch(ref Scratch.PatternDocIds, reader.MaxDoc);
        int docCount = 0;

        try
        {
            foreach (var postingsOffset in matchingOffsets)
            {
                using var postings = reader.GetPostingsEnumAtOffset(postingsOffset);
                if (postings.IsExhausted) continue;

                var (f1, f2, f3) = ComputeTermFactors(postings.DocFreq, avgDocLength, 0, query.Field);
                AccumulatePostingsScores(reader, postings, f1, f2, f3, query.Field,
                    fieldLengths, fieldBoosts, boost, scores, seen, docIds, ref docCount);
            }

            CollectAccumulatedScores(scores, docIds, docCount, docBase, ref collector);
        }
        finally
        {
            ClearAccumulatedScores(scores, seen, docIds, docCount);
        }
    }
}
