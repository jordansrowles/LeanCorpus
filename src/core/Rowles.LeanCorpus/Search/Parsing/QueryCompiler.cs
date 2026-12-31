using Rowles.LeanCorpus.Analysis.Analysers;

namespace Rowles.LeanCorpus.Search.Parsing;

internal sealed partial class QueryCompiler
{
    private readonly QueryParser _parser;
    private readonly QueryParserOptions _options;
    private readonly bool _parseLimitsAreComplexity;
    private readonly Dictionary<string, QueryFieldCompilationContext> _fieldContexts = new(StringComparer.Ordinal);
    private readonly QuerySyntaxBudget _syntaxBudget;
    private bool _graphPathLimitIsComplexity;
    private readonly QueryCompilationBudget _queryCompilationBudget;

    internal QuerySyntaxBudget SyntaxBudget => _syntaxBudget;

    internal QueryCompiler(QueryParser parser, QueryParserOptions options, bool parseLimitsAreComplexity)
    {
        _parser = parser;
        _options = options;
        _parseLimitsAreComplexity = parseLimitsAreComplexity;
        _syntaxBudget = new QuerySyntaxBudget(options, parseLimitsAreComplexity);
        _queryCompilationBudget = new QueryCompilationBudget(options);
    }

    internal QuerySyntax LowerAnalysedSyntax(QuerySyntax syntax)
    {
        _syntaxBudget.BeginQueryClauseCounting();
        try
        {
            return LowerAnalysedSyntaxCore(syntax);
        }
        finally
        {
            _syntaxBudget.EndQueryClauseCounting();
        }
    }

    internal QuerySyntax PrepareSyntax(
        QuerySyntax syntax,
        Action<int, int> consumeAdditionalClauses,
        bool graphPathLimitIsComplexity)
    {
        _graphPathLimitIsComplexity = graphPathLimitIsComplexity;
        try
        {
            return Prepare(syntax, consumeAdditionalClauses, depth: 0);
        }
        finally
        {
            _graphPathLimitIsComplexity = false;
        }
    }

    internal Query CompileSyntax(QuerySyntax syntax)
    {
        Query? query = syntax is AnalysedEmptyQuerySyntax ? null : CompileQuery(syntax);
        return query switch
        {
            NoClauseQuery => new MatchNoDocsQuery(),
            null => new BooleanQuery.Builder().Build(),
            _ => query
        };
    }

    internal QueryFieldCompilationContext ResolveFieldContext(string field)
    {
        Func<string, QueryFieldCompilationContext>? resolver = _parser.FieldContextResolverForCompilation;
        if (_fieldContexts.TryGetValue(field, out QueryFieldCompilationContext? context))
            return context;
        if (resolver is null)
        {
            if (!_parser.TryCreateFieldAnalyserForCompilation(field, out IAnalyser? analyser))
                return new QueryFieldCompilationContext(field, _parser.CurrentAnalyserForCompilation, MultiTermNormaliser: null);
            context = new QueryFieldCompilationContext(field, analyser, MultiTermNormaliser: null);
            _fieldContexts.Add(field, context);
            return context;
        }

        context = resolver(field)
            ?? throw new QueryParseException("The field context resolver returned no context.", 0);
        if (!string.Equals(context.Field, field, StringComparison.Ordinal))
            throw new QueryParseException("The field context resolver returned a context for a different field.", 0);

        _fieldContexts.Add(field, context);
        return context;
    }

    private T CreateSyntaxNode<T>(T syntax) where T : QuerySyntax =>
        _syntaxBudget.CreateSyntaxNode(syntax);

    private string AnalyseMultiTerm(string field, string pattern)
    {
        Func<string, string>? normaliseLiteral = ResolveFieldContext(field).MultiTermNormaliser;
        return normaliseLiteral is null
            ? _parser.AnalyseMultiTermLiteralForCompilation(field, pattern)
            : QueryParser.NormaliseMultiTermPattern(pattern, normaliseLiteral);
    }

    private string AnalyseRangeBound(string field, string term)
    {
        Func<string, string>? normaliseLiteral = ResolveFieldContext(field).MultiTermNormaliser;
        return normaliseLiteral is null
            ? _parser.AnalyseRangeBoundLiteralForCompilation(field, term)
            : normaliseLiteral(term);
    }

    private QuerySyntax LowerAnalysedSyntaxCore(QuerySyntax syntax)
    {
        try
        {
            QuerySyntax lowered = syntax switch
            {
                UnanalysedTermQuerySyntax term => LowerUnanalysedTermSyntax(
                    term.Field,
                    term.Term,
                    sourceOffset: term.SourceSpan.Start),
                UnanalysedFuzzyQuerySyntax fuzzy => LowerUnanalysedTermSyntax(
                    fuzzy.Field,
                    fuzzy.Term,
                    fuzzy.MaxEdits,
                    fuzzy.ModifierOffset,
                    fuzzy.SourceSpan.Start),
                GroupQuerySyntax group => LowerGroupSyntax(group),
                BooleanQuerySyntax boolean => LowerBooleanSyntax(boolean),
                DisjunctionMaxQuerySyntax disjunction => LowerDisjunctionSyntax(disjunction),
                BoostQuerySyntax boost => LowerBoostSyntax(boost),
                _ => CreateSyntaxNode(syntax)
            };
            return syntax.SourceSpan.Length == 0 ? lowered : lowered.WithSourceSpan(syntax.SourceSpan);
        }
        catch (QueryParseException exception) when (NeedsSourceOffset(exception, syntax.SourceSpan))
        {
            throw exception.WithOffset(syntax.SourceSpan.Start);
        }
        catch (QueryParseLimitException exception) when (NeedsSourceOffset(exception, syntax.SourceSpan))
        {
            throw new QueryParseLimitException(exception.Message, syntax.SourceSpan.Start);
        }
    }

    private static bool NeedsSourceOffset(QueryParseException exception, QuerySourceSpan sourceSpan) =>
        sourceSpan.Length > 0 && (!exception.HasOffset || (exception.Offset == 0 && sourceSpan.Start != 0));

    private static bool NeedsSourceOffset(QueryParseLimitException exception, QuerySourceSpan sourceSpan) =>
        sourceSpan.Length > 0 &&
        (!exception.Offset.HasValue || (exception.Offset == 0 && sourceSpan.Start != 0));

    private QuerySyntax LowerUnanalysedTermSyntax(
        string field,
        string term,
        int? fuzzyMaxEdits = null,
        int modifierOffset = 0,
        int sourceOffset = 0)
    {
        QuerySyntax? lowered = LowerAnalysedTokens(
            field,
            term,
            _parser.AnalyseTermForCompilation(
                field,
                term,
                sourceOffset,
                preflightQueryClauses: true),
            fuzzyMaxEdits,
            modifierOffset,
            sourceOffset);
        return lowered ?? CreateSyntaxNode(new AnalysedEmptyQuerySyntax());
    }

    private QuerySyntax LowerGroupSyntax(GroupQuerySyntax group)
    {
        QuerySyntax inner = LowerAnalysedSyntaxCore(group.Inner);
        return IsEmptySyntax(inner)
            ? inner
            : CreateSyntaxNode(group with { Inner = inner });
    }

    private QuerySyntax LowerBoostSyntax(BoostQuerySyntax boost)
    {
        QuerySyntax inner = LowerAnalysedSyntaxCore(boost.Inner);
        return IsEmptySyntax(inner)
            ? inner
            : CreateSyntaxNode(boost with { Inner = inner });
    }

    private QuerySyntax LowerBooleanSyntax(BooleanQuerySyntax boolean)
    {
        var clauses = new List<QuerySyntaxClause>(boolean.Clauses.Count);
        bool removedEmptyClause = false;
        foreach (QuerySyntaxClause clause in boolean.Clauses)
        {
            QuerySyntax loweredQuery = LowerAnalysedSyntaxCore(clause.Query);
            QueryClauseState state = GetClauseState(loweredQuery);
            QuerySyntaxClause loweredClause = clause with { Query = loweredQuery, State = state };
            if (state is QueryClauseState.SyntaxMissing or QueryClauseState.RecoveredError)
            {
                removedEmptyClause = true;
                continue;
            }

            clauses.Add(loweredClause);
        }

        if (!removedEmptyClause)
            return CreateSyntaxNode(boolean with { Clauses = clauses.ToArray() });
        if (clauses.Count == 0)
            return CreateSyntaxNode(new AnalysedEmptyQuerySyntax());
        if (clauses.Count == 1
            && clauses[0].Occur != Occur.MustNot
            && clauses[0].State != QueryClauseState.AnalysedEmpty)
            return clauses[0].Query;

        return CreateSyntaxNode(new BooleanQuerySyntax(clauses));
    }

    private QuerySyntax LowerDisjunctionSyntax(DisjunctionMaxQuerySyntax disjunction)
    {
        var clauses = new List<QuerySyntax>(disjunction.Clauses.Count);
        bool removedEmptyClause = false;
        foreach (QuerySyntax clause in disjunction.Clauses)
        {
            QuerySyntax loweredClause = LowerAnalysedSyntaxCore(clause);
            if (GetClauseState(loweredClause) is QueryClauseState.SyntaxMissing or QueryClauseState.RecoveredError)
            {
                removedEmptyClause = true;
                continue;
            }

            clauses.Add(loweredClause);
        }

        if (!removedEmptyClause)
            return CreateSyntaxNode(disjunction with { Clauses = clauses.ToArray() });
        return clauses.Count switch
        {
            0 => CreateSyntaxNode(new AnalysedEmptyQuerySyntax()),
            1 when GetClauseState(clauses[0]) != QueryClauseState.AnalysedEmpty => clauses[0],
            _ => CreateSyntaxNode(new DisjunctionMaxQuerySyntax(clauses))
        };
    }

    private static QueryClauseState GetClauseState(QuerySyntax syntax) => syntax switch
    {
        EmptyQuerySyntax => QueryClauseState.SyntaxMissing,
        AnalysedEmptyQuerySyntax => QueryClauseState.AnalysedEmpty,
        RecoveredQuerySyntax => QueryClauseState.RecoveredError,
        _ => QueryClauseState.Parsed
    };

    private static bool IsEmptySyntax(QuerySyntax syntax) =>
        GetClauseState(syntax) != QueryClauseState.Parsed;

    private QuerySyntax? LowerAnalysedTokens(
        string field,
        string sourceText,
        IReadOnlyList<Analysis.Token> tokens,
        int? fuzzyMaxEdits = null,
        int modifierOffset = 0,
        int sourceOffset = 0)
    {
        if (tokens.Count == 0)
            return null;

        if (HasMultiPositionToken(tokens))
        {
            if (fuzzyMaxEdits.HasValue)
            {
                throw new QueryParseException(
                    "A fuzzy query analyser must not emit multi-position graph edges.", modifierOffset);
            }

            var expansion = CreatePhraseExpansionFromTokens(tokens, tokensAlreadyCounted: false, sourceOffset);
            return CreateSyntaxNode(new PhraseQuerySyntax(field, sourceText, 0, expansion));
        }

        var graph = new Analysis.TokenGraph();
        for (int index = 0; index < tokens.Count; index++)
            graph.Add(tokens[index]);
        graph.ValidateOrdered();

        var positionQueries = new List<QuerySyntax>();
        foreach (var positionGroup in graph.Edges.GroupBy(static edge => edge.StartPosition))
        {
            var alternatives = new List<QuerySyntax>();
            foreach (var edge in positionGroup)
            {
                alternatives.Add(fuzzyMaxEdits is int maxEdits
                    ? CreateSyntaxNode(new FuzzyQuerySyntax(field, edge.Token.Text, maxEdits, modifierOffset))
                    : CreateSyntaxNode(new TermQuerySyntax(field, edge.Token.Text)));
            }

            positionQueries.Add(alternatives.Count == 1
                ? alternatives[0]
                : CreateShouldQuery(alternatives));
        }

        return positionQueries.Count == 1
            ? positionQueries[0]
            : CreateShouldQuery(positionQueries);
    }

    private static bool HasMultiPositionToken(IReadOnlyList<Analysis.Token> tokens)
    {
        for (int index = 0; index < tokens.Count; index++)
        {
            if (tokens[index].PositionLength != 1)
                return true;
        }
        return false;
    }

    private QuerySyntax CreateShouldQuery(IReadOnlyList<QuerySyntax> queries) =>
        CreateSyntaxNode(new BooleanQuerySyntax(
            queries.Select(static query => new QuerySyntaxClause(query, Occur.Should)).ToArray()));

    internal void ConsumeAnalysedToken(int sourceOffset, int unquotedClauseCount, int tokenCharCount)
    {
        QueryCompilationBudget budget = GetQueryCompilationBudget();
        string? tokenLimit = budget.TryConsumeAnalysedTokens(1);
        if (tokenLimit is not null)
            ThrowQueryParseLimitExceeded(tokenLimit, sourceOffset);

        string? tokenCharLimit = budget.TryConsumeAnalysedTokenChars(tokenCharCount);
        if (tokenCharLimit is not null)
            ThrowQueryParseLimitExceeded(tokenCharLimit, sourceOffset);

        if (unquotedClauseCount > 0)
            _syntaxBudget.EnsureQueryClausesCanBeConsumed(unquotedClauseCount, sourceOffset);
    }

    internal void ThrowQueryParseLimitExceeded(string message, int? offset = null)
    {
        if (_graphPathLimitIsComplexity || _parseLimitsAreComplexity)
            throw new QueryParseLimitException(message, offset);

        throw QueryParseException.LimitExceeded(message, offset);
    }

    private QueryCompilationBudget GetQueryCompilationBudget() =>
        _queryCompilationBudget;

    private sealed class QueryCompilationBudget(QueryParserOptions options)
    {
        private int _analysedPhraseTokenCount;
        private int _analysedTokenCount;
        private long _analysedTokenCharCount;
        private int _graphEdgesRead;
        private int _traversalSteps;
        private int _pathsEmitted;
        private int _compiledTerms;
        private int _generatedBooleanClauses;

        public string? TryConsumePhraseTokens(int count)
        {
            if (count > options.MaxPhraseTokens - _analysedPhraseTokenCount)
                return $"Analysed phrase token count exceeds the maximum of {options.MaxPhraseTokens}.";

            _analysedPhraseTokenCount += count;
            return null;
        }

        public string? TryConsumeAnalysedTokens(int count)
        {
            if (count > options.MaxAnalysedTokens - _analysedTokenCount)
                return $"Analysed token count exceeds the configured maximum of {options.MaxAnalysedTokens}.";

            _analysedTokenCount += count;
            return null;
        }

        public string? TryConsumeAnalysedTokenChars(int count)
        {
            if (count > options.MaxAnalysedTokenChars - _analysedTokenCharCount)
            {
                return $"Analysed token text character count exceeds the configured maximum of {options.MaxAnalysedTokenChars}.";
            }

            _analysedTokenCharCount += count;
            return null;
        }

        public string? TryReadGraphEdge()
        {
            if (_graphEdgesRead >= options.MaxGraphEdges)
                return $"Analysed phrase graph edge count exceeds the maximum of {options.MaxGraphEdges}.";

            _graphEdgesRead++;
            return null;
        }

        public string? TryTakeTraversalStep()
        {
            if (_traversalSteps >= options.MaxGraphTraversalSteps)
                return $"Analysed phrase graph traversal steps exceed the maximum of {options.MaxGraphTraversalSteps}.";

            _traversalSteps++;
            return null;
        }

        public string? TryEmitPath(int termCount)
        {
            if (_pathsEmitted >= options.MaxGraphPaths)
                return $"Analysed phrase graph exceeds the configured maximum of {options.MaxGraphPaths} paths.";
            string? termLimit = TryCompileTerms(termCount);
            if (termLimit is not null)
                return termLimit;

            _pathsEmitted++;
            return null;
        }

        public string? TryCompileTerms(int count)
        {
            if (count > options.MaxCompiledPhraseTerms - _compiledTerms)
                return $"Compiled phrase term count exceeds the maximum of {options.MaxCompiledPhraseTerms}.";

            _compiledTerms += count;
            return null;
        }

        public string? TryGenerateBooleanClauses(int count)
        {
            if (count > options.MaxCompiledPhraseClauses - _generatedBooleanClauses)
                return $"Compiled phrase query clause count exceeds the maximum of {options.MaxCompiledPhraseClauses}.";

            _generatedBooleanClauses += count;
            return null;
        }
    }
}
