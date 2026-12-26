namespace Rowles.LeanCorpus.Search.Parsing;

internal sealed partial class QueryCompiler
{
    internal Query CompilePhraseExpansion(
        string field,
        int slop,
        PhraseQuerySyntaxExpansion expansion,
        int sourceOffset = 0)
    {
        if (expansion.IsNoClause)
            return NoClauseQuery.Instance;
        if (expansion.DirectTerms is not null)
            return new PhraseQuery(field, slop, expansion.DirectTerms);

        PhraseGraphPlan graph = expansion.Graph
            ?? throw new InvalidOperationException("A phrase graph expansion must contain its validated graph.");
        BooleanQuery.Builder? builder = expansion.PathCount > 1 ? new BooleanQuery.Builder() : null;
        PhraseQuery? singlePhrase = null;
        int compiledPathCount = 0;
        int compiledTermCount = 0;
        // The immutable graph was already validated against the per-parse budget.
        // Compile one output path at a time rather than retaining every path array.
        EnumeratePhraseGraphPaths(graph, path =>
        {
            var terms = new string[path.Count];
            var positions = new int[path.Count];
            for (int index = 0; index < path.Count; index++)
            {
                Analysis.TokenGraph.TokenEdge edge = path[index];
                terms[index] = edge.Token.Text;
                positions[index] = edge.StartPosition - graph.StartPosition;
            }

            var phrase = new PhraseQuery(field, terms, positions, slop);
            if (builder is null)
                singlePhrase = phrase;
            else
                builder.Add(phrase, Occur.Should);

            compiledPathCount++;
            compiledTermCount += path.Count;
        }, countTraversalSteps: false, sourceOffset);

        if (compiledPathCount != expansion.PathCount || compiledTermCount != expansion.CompiledTermCount)
            throw new InvalidOperationException("The validated phrase graph changed while compiling its query paths.");

        if (builder is not null)
            return builder.Build();

        return singlePhrase
            ?? throw new InvalidOperationException("A validated phrase graph must contain at least one path.");
    }

    private QuerySyntax Prepare(QuerySyntax syntax, Action<int, int> consumeAdditionalClauses, int depth) => syntax switch
    {
        GroupQuerySyntax group => group with { Inner = Prepare(group.Inner, consumeAdditionalClauses, depth + 1) },
        BooleanQuerySyntax boolean => boolean with
        {
            Clauses = boolean.Clauses.Select(clause => clause with { Query = Prepare(clause.Query, consumeAdditionalClauses, depth + 1) }).ToArray()
        },
        DisjunctionMaxQuerySyntax disjunction => disjunction with
        {
            Clauses = disjunction.Clauses.Select(clause => Prepare(clause, consumeAdditionalClauses, depth + 1)).ToArray()
        },
        BoostQuerySyntax boost when boost.ConstantScore => boost with { Inner = Prepare(boost.Inner, consumeAdditionalClauses, depth + 1) },
        BoostQuerySyntax boost => boost with { Inner = Prepare(boost.Inner, consumeAdditionalClauses, depth) },
        PhraseQuerySyntax phrase => PreparePhrase(phrase, consumeAdditionalClauses, depth),
        _ => syntax
    };

    private PhraseQuerySyntax PreparePhrase(PhraseQuerySyntax phrase, Action<int, int> consumeAdditionalClauses, int depth)
    {
        int sourceOffset = phrase.SourceSpan.Length == 0 ? 0 : phrase.SourceSpan.Start;
        PhraseQuerySyntaxExpansion expansion = phrase.Expansion ?? CreatePhraseExpansion(phrase.Field, phrase.Text, sourceOffset);
        if (expansion.PathCount > 1)
            consumeAdditionalClauses(expansion.PathCount, depth + 1);
        return phrase with { Expansion = expansion };
    }

    private Query? CompileQuery(QuerySyntax syntax)
    {
        try
        {
            return syntax switch
            {
                EmptyQuerySyntax => null,
                AnalysedEmptyQuerySyntax => NoClauseQuery.Instance,
                RecoveredQuerySyntax => null,
                GroupQuerySyntax group => CompileQuery(group.Inner),
                TermQuerySyntax term => new TermQuery(term.Field, term.Term),
                FuzzyQuerySyntax fuzzy => CompileFuzzy(fuzzy),
                MultiTermQuerySyntax multiTerm => CompileMultiTerm(multiTerm),
                PhraseQuerySyntax phrase => CompilePhrase(phrase),
                RegexpQuerySyntax regexp => CompileRegexp(regexp),
                TermRangeQuerySyntax range => CompileRange(range),
                FieldExistsQuerySyntax exists => new FieldExistsQuery(exists.Field),
                BoostQuerySyntax boost => CompileBoost(boost),
                BooleanQuerySyntax boolean => CompileBoolean(boolean),
                DisjunctionMaxQuerySyntax disjunction => CompileDisjunctionMax(disjunction),
                _ => throw new InvalidOperationException($"Unsupported query syntax '{syntax.GetType().Name}'.")
            };
        }
        catch (QueryParseException exception) when (NeedsSourceOffset(exception, syntax.SourceSpan))
        {
            throw new QueryParseException(exception.Message, syntax.SourceSpan.Start);
        }
        catch (QueryParseLimitException exception) when (NeedsSourceOffset(exception, syntax.SourceSpan))
        {
            throw new QueryParseLimitException(exception.Message, syntax.SourceSpan.Start);
        }
    }

    private Query CompilePhrase(PhraseQuerySyntax phrase)
    {
        int sourceOffset = phrase.SourceSpan.Length == 0 ? 0 : phrase.SourceSpan.Start;
        if (phrase.Expansion is not null)
            return CompilePhraseExpansion(phrase.Field, phrase.Slop, phrase.Expansion, sourceOffset);

        return _parser.BuildPhraseQueryForCompilation(
            phrase.Field,
            phrase.Text,
            phrase.RawText ?? phrase.Text,
            phrase.Slop,
            phrase.SourceSpan);
    }

    private static FuzzyQuery CompileFuzzy(FuzzyQuerySyntax syntax)
    {
        try
        {
            return new FuzzyQuery(syntax.Field, syntax.Term, syntax.MaxEdits);
        }
        catch (ArgumentOutOfRangeException exception) when (exception.ParamName == "maxEdits")
        {
            throw new QueryParseException("Fuzzy edit distance must be between 0 and 2.", syntax.ModifierOffset);
        }
    }

    private Query CompileMultiTerm(MultiTermQuerySyntax syntax)
    {
        string term = AnalyseMultiTerm(syntax.Field, syntax.Pattern);
        if (term.Length > _options.MaxWildcardPatternChars)
        {
            ThrowQueryParseLimitExceeded(
                $"The analysed wildcard pattern exceeds the configured character limit of {_options.MaxWildcardPatternChars}.");
        }
        if (TryGetPrefixLiteral(term.AsSpan(), out string prefix))
            return new PrefixQuery(syntax.Field, prefix, _options.MaxWildcardExpansions);
        return new WildcardQuery(syntax.Field, term, _options.MaxWildcardExpansions);
    }

    private static bool TryGetPrefixLiteral(ReadOnlySpan<char> pattern, out string prefix)
    {
        var literal = new System.Text.StringBuilder(pattern.Length);
        bool foundTrailingStar = false;

        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (c == '\\')
            {
                if (i + 1 < pattern.Length)
                    literal.Append(pattern[++i]);
                else
                    literal.Append('\\');
                continue;
            }

            if (c == '?')
            {
                prefix = string.Empty;
                return false;
            }
            if (c == '*')
            {
                if (foundTrailingStar || i != pattern.Length - 1)
                {
                    prefix = string.Empty;
                    return false;
                }
                foundTrailingStar = true;
                continue;
            }

            literal.Append(c);
        }

        prefix = literal.ToString();
        return foundTrailingStar;
    }

    private Query CompileRange(TermRangeQuerySyntax syntax) => new TermRangeQuery(
        syntax.Field,
        syntax.LowerTerm is null ? null : AnalyseRangeBound(syntax.Field, syntax.LowerTerm),
        syntax.UpperTerm is null ? null : AnalyseRangeBound(syntax.Field, syntax.UpperTerm),
        syntax.IncludeLower,
        syntax.IncludeUpper);

    private Query CompileRegexp(RegexpQuerySyntax syntax)
    {
        QueryFieldCompilationContext context = ResolveFieldContext(syntax.Field);
        return new RegexpQuery(context.Field, syntax.Pattern, System.Text.RegularExpressions.RegexOptions.None, _options.MaxRegexpExpansions);
    }

    private Query? CompileBoost(BoostQuerySyntax syntax)
    {
        Query? inner = CompileQuery(syntax.Inner);
        if (inner is NoClauseQuery)
            return inner;
        if (inner is null)
            return null;
        if (syntax.ConstantScore)
            return new ConstantScoreQuery(inner, syntax.Boost);
        float boost = inner.Boost * syntax.Boost;
        if (!float.IsFinite(boost))
            throw new QueryParseException("The boosts of nested groups multiply to a number that is too large.", syntax.SourceSpan.Start);
        inner.Boost = boost;
        return inner;
    }

    private Query? CompileBoolean(BooleanQuerySyntax syntax)
    {
        var builder = new BooleanQuery.Builder();
        int count = 0;
        bool hasNoClause = false;
        foreach (QuerySyntaxClause clause in syntax.Clauses)
        {
            Query? query = CompileQuery(clause.Query);
            if (query is NoClauseQuery)
            {
                if (clause.Occur == Occur.Must)
                    return NoClauseQuery.Instance;

                hasNoClause = true;
                continue;
            }
            if (query is null)
                continue;
            builder.Add(query, clause.Occur);
            count++;
        }
        return count > 0 ? builder.Build() : hasNoClause ? NoClauseQuery.Instance : null;
    }

    private Query? CompileDisjunctionMax(DisjunctionMaxQuerySyntax syntax)
    {
        var disjunction = new DisjunctionMaxQuery.Builder();
        Query? only = null;
        int count = 0;
        bool hasNoClause = false;
        foreach (QuerySyntax clause in syntax.Clauses)
        {
            Query? query = CompileQuery(clause);
            if (query is NoClauseQuery)
            {
                hasNoClause = true;
                continue;
            }
            if (query is null)
                continue;
            only = query;
            disjunction.Add(query);
            count++;
        }
        return count switch
        {
            0 => hasNoClause ? NoClauseQuery.Instance : null,
            1 => only,
            _ => disjunction.Build()
        };
    }

    private sealed class NoClauseQuery : Query
    {
        public static NoClauseQuery Instance { get; } = new();

        public override string Field => string.Empty;

        public override bool Equals(object? obj) => obj is NoClauseQuery;

        public override int GetHashCode() => CombineBoost(HashCode.Combine(nameof(NoClauseQuery)));
    }
}
