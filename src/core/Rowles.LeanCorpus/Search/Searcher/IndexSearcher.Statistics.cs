using System.Runtime.CompilerServices;
namespace Rowles.LeanCorpus.Search.Searcher;

public sealed partial class IndexSearcher
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool RequiresCollectionStatistics(string field)
        => _config.PerFieldSimilarities is null
            ? _useLmScoring
            : GetSimilarity(field).RequiresCollectionStatistics;

    /// <summary>Computes the collection frequency for a term across all segments.</summary>
    private long GetGlobalCollectionFreq(string qualifiedTerm)
        => qualifiedTerm.Length > CollectionFrequencyCacheMaximumTermLength
            ? ComputeGlobalCollectionFrequency(qualifiedTerm)
            : _collectionFrequencyCache.GetOrAdd(qualifiedTerm, this, static (term, searcher) =>
                searcher.ComputeGlobalCollectionFrequency(term));

    private long ComputeGlobalCollectionFrequency(string qualifiedTerm)
    {
        long total = 0;
        foreach (var reader in _readers)
            total += reader.GetCollectionFrequency(qualifiedTerm);
        return total;
    }

    private IndexStats ComputeStats()
    {
        if (_readers.Count == 0)
            return IndexStats.Empty;

        var segmentStats = new List<SegmentStats>(_readers.Count);
        foreach (var reader in _readers)
            segmentStats.Add(ReadSegmentStats(reader) ?? SegmentStats.FromSegmentReader(reader));

        return IndexStats.FromSegmentStats(segmentStats);
    }

    /// <summary>Reads the statistics stored with a segment, unless they describe other deletions than the reader has.</summary>
    private SegmentStats? ReadSegmentStats(SegmentReader reader)
    {
        var stats = SegmentStats.TryLoadFrom(SegmentStats.GetStatsPathForRead(
            _directory.DirectoryPath, reader.Info.SegmentId, reader.Info.DelGeneration));
        return stats is not null && stats.TotalDocCount == reader.MaxDoc && stats.LiveDocCount == reader.Info.LiveDocCount
            ? stats
            : null;
    }

    private static bool ShouldSkipGlobalDocFreqs(Query query) =>
        query is PrefixQuery or WildcardQuery or FuzzyQuery
            or MatchAllDocsQuery or MatchNoDocsQuery
            or FieldExistsQuery or TermInSetQuery or TermsQuery or PointInSetQuery
            or MultiPhraseQuery or IntervalsQuery or CombinedFieldsQuery;

    private Dictionary<(string Field, string Term), int> PrecomputeGlobalDocFreqsForSearch(Query query, Action? checkResources = null)
    {
        ValidateExpansionLimits(query, checkResources);
        PrepareVectorQueries(query, checkResources);
        if (query is CombinedFieldsQuery combined)
            return PrecomputeCombinedFieldUnionDocFreqs(combined);

        var globalDFs = ShouldSkipGlobalDocFreqs(query)
            ? EmptyGlobalDFs
            : PrecomputeGlobalDocFreqs(query);

        // A single segment's own document frequencies are already global. Across segments, every
        // expanded and span term needs its frequency summed over all of them (ADR048), looked up
        // once per term here rather than per posting during scoring.
        if (_readers.Count <= 1 || !ExpansionDocFreqVisitor.Requires(this, query))
            return globalDFs;
        var merged = new Dictionary<(string Field, string Term), int>(globalDFs);
        query.Visit(new ExpansionDocFreqVisitor(this, merged, checkResources));
        return merged;
    }

    /// <summary>
    /// Collects global document frequencies for prefix, wildcard, regexp, range and fuzzy expansions and for
    /// span terms, by visiting each segment's matching terms once (ADR048).
    /// </summary>
    private sealed class ExpansionDocFreqVisitor(
        IndexSearcher searcher,
        Dictionary<(string Field, string Term), int> docFreqs,
        Action? checkResources) : QueryVisitor
    {
        private readonly HashSet<Query> _visited = new(ReferenceEqualityComparer.Instance);

        public static bool Requires(IndexSearcher searcher, Query query)
        {
            var probe = new RequirementProbe(searcher);
            query.Visit(probe);
            return probe.Required;
        }

        public override void VisitLeaf(Query query)
        {
            if (!_visited.Add(query))
                return;
            switch (query)
            {
                case PrefixQuery prefix:
                    AddMatching(prefix.Field, reader => Shared(prefix, reader,
                        () => Visit(reader, prefix.Field, prefix.Prefix, null, null)));
                    break;
                case WildcardQuery wildcard:
                    AddMatching(wildcard.Field, reader => Shared(wildcard, reader,
                        () => Visit(reader, wildcard.Field, null, wildcard.Pattern, null)));
                    break;
                case RegexpQuery regexp when UsesDefaultRegexMatching(regexp.CompiledRegex) &&
                                             TryGetSimpleContainsRegexLiteral(regexp.Pattern, out var containsLiteral):
                    // Candidate superset: execution still verifies line-feed terms against the regex.
                    AddMatching(regexp.Field, reader => Shared(regexp, reader,
                        () => reader.GetTermsContaining(string.Concat(regexp.Field, "\0"), containsLiteral)));
                    break;
                case RegexpQuery regexp:
                    string? literal = UsesDefaultRegexMatching(regexp.CompiledRegex) &&
                                      TryGetRegexLiteralPrefix(regexp.Pattern, out var regexPrefix) ? regexPrefix : null;
                    AddMatching(regexp.Field, reader => Shared(regexp, reader,
                        () => Visit(reader, regexp.Field, literal, null, regexp.CompiledRegex)));
                    break;
                case TermRangeQuery range:
                    AddMatching(range.Field, reader => Shared(range, reader,
                        () => reader.GetTermsInRange(string.Concat(range.Field, "\0"), range.LowerTerm, range.UpperTerm,
                            range.IncludeLower, range.IncludeUpper)));
                    break;
                case FuzzyQuery fuzzy when searcher.CurrentFuzzyQueryExecutionContext is { } fuzzyContext:
                    // Build the search's execution plan now: one shared automaton and one walk per reader,
                    // selected globally. Execution reuses the same plan, and only selected terms need DFs.
                    foreach (string qualified in fuzzyContext.GetSelectedTerms(fuzzy, checkResources))
                        AddTerm(fuzzy.Field, qualified[(fuzzy.Field.Length + 1)..]);
                    break;
                case FuzzyQuery fuzzy:
                    foreach (var reader in searcher._readers)
                        foreach (var match in reader.GetFuzzyMatches(string.Concat(fuzzy.Field, "\0"), fuzzy.Term.AsSpan(),
                                     fuzzy.MaxEdits, fuzzy.MaxExpansions, searcher._config.UseFuzzyExpansionCache))
                            AddTerm(fuzzy.Field, match.Term[(fuzzy.Field.Length + 1)..]);
                    break;
                default:
                    searcher.GetExecutedForm(query)?.Visit(this);
                    break;
            }
        }

        public override void ConsumeTerm(Query query, string field, string term)
        {
            if (query is SpanTermQuery)
                AddTerm(field, term);
            else
                VisitLeaf(query);
        }

        private void AddTerm(string field, string term)
        {
            if (docFreqs.ContainsKey((field, term)))
                return;
            checkResources?.Invoke();
            string qualified = string.Concat(field, "\0", term);
            int total = 0;
            foreach (var reader in searcher._readers)
                total += reader.GetDocFreqByQualified(qualified);
            docFreqs[(field, term)] = total;
        }

        private List<(string Term, long Offset)> Visit(SegmentReader reader, string field, string? prefix, string? wildcard, System.Text.RegularExpressions.Regex? regex)
        {
            var terms = new List<(string Term, long Offset)>();
            reader.VisitMatchingTerms(field, prefix, wildcard, regex, (term, offset) => terms.Add((term, offset)), checkResources);
            return terms;
        }

        /// <summary>Reuses the admission walk's terms for this reader, or walks once and records them for execution.</summary>
        private IReadOnlyList<(string Term, long Offset)> Shared(
            Query query, SegmentReader reader, Func<List<(string Term, long Offset)>> walk)
        {
            var context = searcher.CurrentMultiTermExpansionContext;
            if (context is not null && context.TryGet(query, reader, out var recorded))
                return recorded;
            var terms = walk();
            context?.Store(query, reader, terms);
            return terms;
        }

        /// <summary>
        /// Sums each expanded term's frequency over every segment, so the value equals the merged index's
        /// frequency. Each walk must return every match in its segment. An expansion limit fails the search
        /// instead of shortening a walk, and fuzzy queries, which do select terms, use <see cref="AddTerm"/>.
        /// </summary>
        private void AddMatching(string field, Func<SegmentReader, IReadOnlyList<(string Term, long Offset)>> matchingQualifiedTerms)
        {
            var totals = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var reader in searcher._readers)
            {
                checkResources?.Invoke();
                reader.AddDocFreqs(matchingQualifiedTerms(reader), totals);
            }
            foreach (var (qualified, total) in totals)
                docFreqs.TryAdd((field, qualified[(field.Length + 1)..]), total);
        }

        private sealed class RequirementProbe(IndexSearcher searcher) : QueryVisitor
        {
            public bool Required { get; private set; }

            public override void VisitLeaf(Query query)
            {
                if (query is PrefixQuery or WildcardQuery or RegexpQuery or FuzzyQuery or TermRangeQuery)
                    Required = true;
                else if (!Required)
                    searcher.GetExecutedForm(query)?.Visit(this);
            }

            public override void ConsumeTerm(Query query, string field, string term)
                => Required |= query is SpanTermQuery;
        }
    }

    // Reusable buffer for PrecomputeGlobalDocFreqs to avoid per-call HashSet allocation
    private Dictionary<(string Field, string Term), int> PrecomputeGlobalDocFreqs(Query query)
    {
        // Collecting the terms can call a caller's query, which may search. The set is out of reach meanwhile.
        var scratch = Scratch;
        var buf = scratch.DocFreqTerms ?? [];
        scratch.DocFreqTerms = null;
        buf.Clear();
        CollectTerms(query, buf);

        var terms = buf.ToArray();
        scratch.DocFreqTerms = buf;
        var totals = CountDocuments(Array.ConvertAll(terms, static term => string.Concat(term.Field, "\x00", term.Term)));
        var result = new Dictionary<(string Field, string Term), int>(terms.Length);
        for (int i = 0; i < terms.Length; i++)
            result[terms[i]] = totals[i];
        return result;
    }

    /// <summary>Counts the documents that contain each term. Every segment is opened once for all of them.</summary>
    private int[] CountDocuments(string[] qualifiedTerms)
    {
        int[] totals = new int[qualifiedTerms.Length];
        if (qualifiedTerms.Length > 0)
        {
            foreach (var reader in _readers)
                reader.AddDocFreqs(qualifiedTerms, totals);
        }

        return totals;
    }

    private Dictionary<(string Field, string Term), int> PrecomputeCombinedFieldUnionDocFreqs(CombinedFieldsQuery query)
    {
        // One query pin per segment covers every term and field, so liveness checks and cursor
        // steps reuse the pinned state instead of taking a read lease per posting.
        var totals = new int[query.Terms.Count];
        var docs = new HashSet<int>();
        foreach (var reader in _readers)
        {
            reader.WithQueryPin((Query: query, Totals: totals, Docs: docs), static (pinned, state) =>
            {
                var terms = state.Query.Terms;
                for (int t = 0; t < terms.Count; t++)
                {
                    state.Docs.Clear();
                    foreach (var field in state.Query.Fields)
                    {
                        using var postings = pinned.GetPostingsEnum(string.Concat(field, "\x00", terms[t]));
                        while (postings.MoveNextUnchecked(out int docId, out _))
                        {
                            if (pinned.IsLive(docId))
                                state.Docs.Add(docId);
                        }
                    }

                    state.Totals[t] += state.Docs.Count;
                }

                return 0;
            });
        }

        var result = new Dictionary<(string Field, string Term), int>(query.Terms.Count);
        for (int t = 0; t < totals.Length; t++)
            result[(CombinedFieldsDocFreqKey, query.Terms[t])] = totals[t];
        return result;
    }

    private void CollectTerms(Query query, HashSet<(string Field, string Term)> terms)
    {
        switch (query)
        {
            case TermQuery tq:
                terms.Add((tq.Field, tq.Term));
                break;
            case BooleanQuery bq:
                foreach (var clause in bq.Clauses)
                    CollectTerms(clause.Query, terms);
                break;
            case PhraseQuery pq:
                foreach (var term in pq.Terms)
                    terms.Add((pq.Field, term));
                break;
            case SynonymQuery sq:
                foreach (var term in sq.Terms)
                    terms.Add((sq.Field, term));
                break;
            case ConstantScoreQuery csq:
                CollectTerms(csq.Inner, terms);
                break;
            case FunctionScoreQuery fsq:
                // A nested function score must score its inner terms with global statistics (ADR048),
                // exactly as the top-level function-score path does.
                CollectTerms(fsq.Inner, terms);
                break;
            case DisjunctionMaxQuery dmq:
                foreach (var d in dmq.Disjuncts)
                    CollectTerms(d, terms);
                break;
            default:
                var rewritten = query.Rewrite();
                if (!ReferenceEquals(rewritten, query))
                    CollectTerms(RewriteQuery(rewritten), terms);
                else if (query.CreateWeight(this) is { } weight)
                    CollectTerms(weight.Approximation, terms);
                break;
        }
    }
}
