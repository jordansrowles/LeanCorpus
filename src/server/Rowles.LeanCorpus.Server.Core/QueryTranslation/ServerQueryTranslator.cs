using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.Runtime;
using Rowles.LeanCorpus.Server.Core.Schema;

namespace Rowles.LeanCorpus.Server.Core.QueryTranslation;

internal static partial class ServerQueryTranslator
{
    private const string QueryTooComplex = ApiFailureCodes.QueryTooComplex;
    private const string InvalidQuery = ApiFailureCodes.InvalidQuery;
    private const string InvalidQueryField = ApiFailureCodes.InvalidQueryField;

    internal static bool TryTranslate(
        QueryDefinition definition,
        CompiledIndexSchema schema,
        ServerCoreOptions options,
        string? defaultField,
        int? maximumBooleanClauses,
        out Query? query,
        out ApiFailure? failure,
        Func<string, int?>? resolveDocument = null)
    {
        query = null;
        failure = null;
        try
        {
            int clauseLimit = Math.Min(options.MaximumBooleanClauses, maximumBooleanClauses ?? options.MaximumBooleanClauses);
            QueryCompilationContext context = new(schema, options, defaultField, clauseLimit, resolveDocument);

            // Validate the complete definition and every parsed text tree before
            // the first executable Query object is constructed.
            context.Validate(definition, depth: 0);
            query = context.Compile(definition);
            return true;
        }
        catch (QueryTranslationException exception)
        {
            failure = new ApiFailure(exception.Code, exception.Message);
            return false;
        }
        catch (QueryParseLimitException exception)
        {
            failure = new ApiFailure(QueryTooComplex, exception.Message);
            return false;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or NotSupportedException or FormatException)
        {
            failure = new ApiFailure(InvalidQuery, exception.Message);
            return false;
        }
    }

    private sealed partial class QueryCompilationContext(
        CompiledIndexSchema schema,
        ServerCoreOptions options,
        string? defaultField,
        int clauseLimit,
        Func<string, int?>? resolveDocument)
    {
        private readonly QueryCompilationBudget _budget = new(options.MaximumQueryDepth, clauseLimit);
        private readonly Dictionary<QueryStringDefinition, QueryStringPlan> _textPlans = new(ReferenceEqualityComparer.Instance);

        internal void Validate(QueryDefinition? definition, int depth)
        {
            if (definition is null)
                throw new QueryTranslationException(InvalidQuery, "A query definition is required.");

            if (definition is QueryStringDefinition queryString)
            {
                ValidateQueryString(queryString, depth);
                return;
            }

            _budget.CountClause(depth);
            switch (definition)
            {
                case TermQueryDefinition term:
                    ValidateField(term.Field);
                    break;

                case PhraseQueryDefinition phrase:
                    ValidatePhrase(phrase);
                    break;

                case PrefixQueryDefinition prefix:
                    ValidateField(prefix.Field);
                    if (string.IsNullOrEmpty(prefix.Prefix))
                        throw new QueryTranslationException(InvalidQuery, "Prefix queries require a non-empty prefix.");
                    if (prefix.Prefix.Length > options.MaximumWildcardPatternChars)
                        throw new QueryTranslationException(QueryTooComplex, "The prefix exceeds the configured limit for wildcard patterns.");
                    break;

                case WildcardQueryDefinition wildcard:
                    ValidateField(wildcard.Field);
                    if (string.IsNullOrEmpty(wildcard.Pattern) || wildcard.Pattern.Length > options.MaximumWildcardPatternChars)
                        throw new QueryTranslationException(QueryTooComplex, "The wildcard pattern exceeds the configured limit.");
                    break;

                case RegexpQueryDefinition regexp:
                    ValidateField(regexp.Field);
                    if (string.IsNullOrEmpty(regexp.Pattern) || regexp.Pattern.Length > options.MaximumRegexpPatternChars || regexp.Pattern.Length > options.MaximumRegexpComplexity)
                        throw new QueryTranslationException(QueryTooComplex, "The regular expression exceeds the configured complexity limit.");
                    break;

                case BooleanQueryDefinition boolean:
                    ValidateBoolean(boolean, depth);
                    break;

                case SpanNearQueryDefinition span:
                    ValidateSpan(span, depth);
                    break;

                case VectorQueryDefinition vector:
                    ValidateVector(vector, depth);
                    break;

                default:
                    if (ValidateExtended(definition, depth))
                        break;
                    throw new QueryTranslationException(ApiFailureCodes.UnsupportedQuery, $"Query type '{definition.GetType().Name}' is not supported.");
            }
        }

        internal Query Compile(QueryDefinition definition) => definition switch
        {
            QueryStringDefinition queryString => CompileQueryString(queryString),
            TermQueryDefinition term => new TermQuery(term.Field, NormaliseTerm(term.Field, term.Value)),
            PhraseQueryDefinition phrase => new PhraseQuery(phrase.Field, phrase.Slop, phrase.Terms.ToArray()),
            PrefixQueryDefinition prefix => new PrefixQuery(prefix.Field, NormaliseTerm(prefix.Field, prefix.Prefix), options.MaximumWildcardExpansions),
            WildcardQueryDefinition wildcard => new WildcardQuery(wildcard.Field, NormaliseTerm(wildcard.Field, wildcard.Pattern), options.MaximumWildcardExpansions),
            RegexpQueryDefinition regexp => new RegexpQuery(regexp.Field, regexp.Pattern, System.Text.RegularExpressions.RegexOptions.None, options.MaximumRegexpExpansions),
            BooleanQueryDefinition boolean => CompileBoolean(boolean),
            SpanNearQueryDefinition span => CompileSpan(span),
            VectorQueryDefinition vector => CompileVector(vector),
            _ => CompileExtended(definition) ?? throw new InvalidOperationException($"Unsupported query type '{definition.GetType().Name}'.")
        };

        private void ValidateQueryString(QueryStringDefinition definition, int depth)
        {
            if (string.IsNullOrWhiteSpace(definition.Text))
                throw new QueryTranslationException(InvalidQuery, "Query-string text is required.");

            string field = ResolveDefaultField(definition, schema, defaultField);
            CompiledFieldDefinition fieldDefinition = GetField(field, schema);
            if (fieldDefinition.Source.Type != Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing.IndexFieldType.Text)
                throw new QueryTranslationException(InvalidQueryField, $"Query-string field '{field}' must be a text field.");

            if (!_textPlans.TryGetValue(definition, out QueryStringPlan? plan))
            {
                IAnalyser defaultAnalyser = fieldDefinition.Analyser ?? new StandardAnalyser();
                QueryParserOptions parserOptions = new()
                {
                    MaxInputChars = options.MaximumQueryInputChars,
                    MaxTokens = options.MaximumQueryTokens,
                    MaxSyntaxDepth = Math.Min(options.MaximumQueryDepth, QueryParserOptions.Default.MaxSyntaxDepth) + 1,
                    MaxSyntaxNodes = options.MaximumQuerySyntaxNodes,
                    MaxQueryClauses = clauseLimit,
                    MaxPhraseTokens = options.MaximumPhraseTokens,
                    MaxGraphEdges = options.MaximumPhraseGraphEdges,
                    MaxGraphTraversalSteps = options.MaximumPhraseGraphTraversalSteps,
                    MaxGraphPaths = Math.Min(options.MaximumPhraseGraphPaths, clauseLimit),
                    MaxCompiledPhraseTerms = options.MaximumCompiledPhraseTerms,
                    MaxCompiledPhraseClauses = Math.Min(options.MaximumCompiledPhraseClauses, clauseLimit),
                    MaxFuzzyEdits = options.MaximumFuzzyEdits,
                    MaxPhraseSlop = options.MaximumPhraseSlop,
                    MaxWildcardPatternChars = options.MaximumWildcardPatternChars,
                    MaxRegexpPatternChars = options.MaximumRegexpPatternChars,
                    MaxWildcardExpansions = options.MaximumWildcardExpansions,
                    MaxRegexpExpansions = options.MaximumRegexpExpansions
                };
                QueryParser parser = new(
                    field,
                    defaultAnalyser,
                    fieldName => ResolveFieldContext(fieldName, field, defaultAnalyser),
                    parserOptions);
                QuerySyntax syntax = parser.ParseSyntax(definition.Text, limitsAreComplexity: true);
                plan = new QueryStringPlan(parser, syntax);
                _textPlans.Add(definition, plan);
            }

            ValidateSyntax(plan.Syntax, depth);
            QuerySyntax preparedSyntax = plan.Parser.PrepareSyntax(
                plan.Syntax,
                (count, generatedDepth) =>
                {
                    _budget.CheckDepth(depth + generatedDepth);
                    _budget.CountGeneratedClauses(count);
                },
                graphPathLimitIsComplexity: true);
            _textPlans[definition] = plan with { Syntax = preparedSyntax };
        }

        private void ValidateSyntax(QuerySyntax syntax, int depth)
        {
            switch (syntax)
            {
                case EmptyQuerySyntax:
                    return;

                case AnalysedEmptyQuerySyntax:
                    _budget.CountClause(depth);
                    return;

                case RecoveredQuerySyntax:
                    _budget.CountClause(depth);
                    return;

                case GroupQuerySyntax group:
                    _budget.CheckDepth(depth + 1);
                    ValidateSyntax(group.Inner, depth + 1);
                    return;

                case BooleanQuerySyntax boolean:
                    _budget.CountClause(depth);
                    foreach (QuerySyntaxClause clause in boolean.Clauses)
                        ValidateSyntax(clause.Query, depth + 1);
                    return;

                case DisjunctionMaxQuerySyntax disjunction:
                    _budget.CountClause(depth);
                    foreach (QuerySyntax clause in disjunction.Clauses)
                        ValidateSyntax(clause, depth + 1);
                    return;

                case BoostQuerySyntax boost when boost.ConstantScore:
                    _budget.CountClause(depth);
                    ValidateSyntax(boost.Inner, depth + 1);
                    return;

                case BoostQuerySyntax boost:
                    ValidateSyntax(boost.Inner, depth);
                    return;

                case TermQuerySyntax term:
                    _budget.CountClause(depth);
                    ValidateField(term.Field);
                    return;

                case FuzzyQuerySyntax fuzzy:
                    _budget.CountClause(depth);
                    ValidateField(fuzzy.Field);
                    if (fuzzy.MaxEdits is < 0 or > 2)
                        throw new QueryTranslationException(QueryTooComplex, "Fuzzy query edit distance must be between 0 and 2.");
                    return;

                case MultiTermQuerySyntax multiTerm:
                    _budget.CountClause(depth);
                    ValidateField(multiTerm.Field);
                    if (multiTerm.Term.Length > options.MaximumWildcardPatternChars)
                        throw new QueryTranslationException(QueryTooComplex, "The wildcard pattern exceeds the configured limit.");
                    return;

                case PhraseQuerySyntax phrase:
                    _budget.CountClause(depth);
                    ValidateTextField(phrase.Field);
                    return;

                case RegexpQuerySyntax regexp:
                    _budget.CountClause(depth);
                    ValidateField(regexp.Field);
                    if (regexp.Pattern.Length == 0 || regexp.Pattern.Length > options.MaximumRegexpPatternChars || regexp.Pattern.Length > options.MaximumRegexpComplexity)
                        throw new QueryTranslationException(QueryTooComplex, "The regular expression exceeds the configured complexity limit.");
                    return;

                case TermRangeQuerySyntax range:
                    _budget.CountClause(depth);
                    ValidateField(range.Field);
                    return;

                case FieldExistsQuerySyntax exists:
                    _budget.CountClause(depth);
                    ValidateExistsField(exists.Field);
                    return;

                default:
                    throw new QueryTranslationException(ApiFailureCodes.UnsupportedQuery, $"Query syntax '{syntax.GetType().Name}' is not supported.");
            }
        }

        private void ValidatePhrase(PhraseQueryDefinition phrase)
        {
            ValidateTextField(phrase.Field);
            if (phrase.Terms is null || phrase.Terms.Count == 0)
                throw new QueryTranslationException(InvalidQuery, "Phrase queries require at least one term.");
            if (phrase.Terms.Count > options.MaximumPhraseTokens)
                throw new QueryTranslationException(QueryTooComplex, $"The phrase has more terms than the configured maximum of {options.MaximumPhraseTokens}.");
            if (phrase.Slop is < 0 or > PhraseQuery.MaximumSlop)
                throw new QueryTranslationException(InvalidQuery, $"Phrase slop must be between 0 and {PhraseQuery.MaximumSlop}.");
            if (phrase.Slop > options.MaximumPhraseSlop)
                throw new QueryTranslationException(QueryTooComplex, $"Phrase slop must be between 0 and the configured maximum of {options.MaximumPhraseSlop}.");
        }

        private void ValidateField(string field)
        {
            if (string.Equals(field, ServerDocumentMapper.DocumentIdField, StringComparison.Ordinal))
                return;
            CompiledFieldDefinition definition = GetField(field, schema);
            if (!definition.Source.Indexed
                || definition.Source.Type is not (Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing.IndexFieldType.Text
                    or Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing.IndexFieldType.Keyword
                    or Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing.IndexFieldType.Boolean))
                throw new QueryTranslationException(InvalidQueryField, $"Field '{field}' cannot be queried with this query type.");
        }

        private void ValidateTextField(string field)
        {
            if (string.Equals(field, ServerDocumentMapper.DocumentIdField, StringComparison.Ordinal))
                throw new QueryTranslationException(InvalidQueryField, "Span and phrase queries require a text field.");
            CompiledFieldDefinition definition = GetField(field, schema);
            if (!definition.Source.Indexed || definition.Source.Type != Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing.IndexFieldType.Text)
                throw new QueryTranslationException(InvalidQueryField, $"Field '{field}' must be an indexed text field.");
        }

        private void ValidateExistsField(string field)
        {
            if (string.Equals(field, ServerDocumentMapper.DocumentIdField, StringComparison.Ordinal))
                return;
            CompiledFieldDefinition definition = GetField(field, schema);
            if (!definition.Source.Indexed)
                throw new QueryTranslationException(InvalidQueryField, $"Field '{field}' is not indexed and cannot be queried.");
        }

        private void ValidateBoolean(BooleanQueryDefinition definition, int depth)
        {
            int clauseTotal = (definition.Must?.Count ?? 0) + (definition.Should?.Count ?? 0) + (definition.MustNot?.Count ?? 0);
            if (clauseTotal == 0)
                throw new QueryTranslationException(InvalidQuery, "Boolean queries require at least one clause.");
            if (clauseTotal > clauseLimit)
                throw new QueryTranslationException(QueryTooComplex, "The query exceeds the configured Boolean clause limit.");

            ValidateClauses(definition.Must, depth);
            ValidateClauses(definition.Should, depth);
            ValidateClauses(definition.MustNot, depth);

            if (definition.MinimumShouldMatch is < 0)
                throw new QueryTranslationException(InvalidQuery, "MinimumShouldMatch cannot be negative.");
        }

        private void ValidateClauses(IReadOnlyList<QueryDefinition>? clauses, int depth)
        {
            if (clauses is null)
                return;
            foreach (QueryDefinition clause in clauses)
                Validate(clause, depth + 1);
        }

        private void ValidateSpan(SpanNearQueryDefinition definition, int depth)
        {
            if (definition.Clauses is null || definition.Clauses.Count == 0 || definition.Slop < 0)
                throw new QueryTranslationException(InvalidQuery, "SpanNear requires clauses and a non-negative slop.");

            string? field = null;
            foreach (QueryDefinition clause in definition.Clauses)
            {
                if (clause is not TermQueryDefinition term)
                    throw new QueryTranslationException(ApiFailureCodes.UnsupportedQuery, "SpanNear currently supports term clauses only.");
                _budget.CountClause(depth + 1);
                ValidateTextField(term.Field);
                field ??= term.Field;
                if (!string.Equals(field, term.Field, StringComparison.Ordinal))
                    throw new QueryTranslationException(InvalidQuery, "All SpanNear clauses must use the same field.");
            }
        }

        private void ValidateVector(VectorQueryDefinition definition, int depth)
        {
            CompiledFieldDefinition field = GetField(definition.Field, schema);
            if (field.Source.Type != Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing.IndexFieldType.Vector)
                throw new QueryTranslationException(InvalidQueryField, $"Vector field '{definition.Field}' is not a vector field.");
            if (definition.Vector is null || definition.Vector.Count != field.Source.VectorDimensions || definition.Vector.Any(component => !float.IsFinite(component)))
                throw new QueryTranslationException(ApiFailureCodes.InvalidVector, $"Vector queries require exactly {field.Source.VectorDimensions} finite values.");
            if (definition.CandidateCount is < 1 or > 100_000)
                throw new QueryTranslationException(InvalidQuery, "Vector candidate count must be between 1 and 100000.");
            if (definition.Filter is not null)
                Validate(definition.Filter, depth + 1);
        }

        private Query CompileQueryString(QueryStringDefinition definition)
        {
            QueryStringPlan plan = _textPlans[definition];
            return plan.Parser.CompileSyntax(plan.Syntax);
        }

        private Query CompileBoolean(BooleanQueryDefinition definition)
        {
            BooleanQuery.Builder builder = new();
            AddClauses(builder, definition.Must, Occur.Must);
            AddClauses(builder, definition.Should, Occur.Should);
            AddClauses(builder, definition.MustNot, Occur.MustNot);
            if (definition.MinimumShouldMatch is int minimum)
                builder.SetMinimumNumberShouldMatch(minimum);
            return builder.Build();
        }

        private void AddClauses(BooleanQuery.Builder builder, IReadOnlyList<QueryDefinition>? clauses, Occur occur)
        {
            if (clauses is null)
                return;
            foreach (QueryDefinition clause in clauses)
                builder.Add(Compile(clause), occur);
        }

        private static Query CompileSpan(SpanNearQueryDefinition definition)
        {
            SpanQuery[] clauses = new SpanQuery[definition.Clauses.Count];
            for (int i = 0; i < definition.Clauses.Count; i++)
            {
                TermQueryDefinition term = (TermQueryDefinition)definition.Clauses[i];
                clauses[i] = new SpanTermQuery(term.Field, term.Value);
            }
            return new SpanNearQuery(clauses, definition.Slop, definition.InOrder);
        }

        private Query CompileVector(VectorQueryDefinition definition)
        {
            Query? filter = definition.Filter is null ? null : Compile(definition.Filter);
            return new VectorQuery(definition.Field, definition.Vector.ToArray(), definition.CandidateCount, filter: filter);
        }

        private static string ResolveDefaultField(QueryStringDefinition definition, CompiledIndexSchema schema, string? defaultField) =>
            definition.DefaultField ?? defaultField ?? schema.Fields.Values.FirstOrDefault(item => item.Source.Type == Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing.IndexFieldType.Text)?.Source.Name
                ?? throw new QueryTranslationException(InvalidQuery, "A default text field is required for query-string searches.");

        private QueryFieldCompilationContext ResolveFieldContext(string field, string defaultField, IAnalyser defaultAnalyser)
        {
            IAnalyser analyser;
            if (string.Equals(field, defaultField, StringComparison.Ordinal))
            {
                analyser = defaultAnalyser;
            }
            else if (string.Equals(field, ServerDocumentMapper.DocumentIdField, StringComparison.Ordinal))
            {
                analyser = new KeywordAnalyser();
            }
            else
            {
                CompiledFieldDefinition definition = GetField(field, schema);
                analyser = definition.Analyser ?? new KeywordAnalyser();
            }

            return new QueryFieldCompilationContext(
                field,
                analyser,
                QueryParser.CreateSingleTokenNormaliser(analyser));
        }

    }

    private sealed record QueryStringPlan(QueryParser Parser, QuerySyntax Syntax);

    private sealed class QueryCompilationBudget(int maximumDepth, int maximumClauses)
    {
        private long _clauseCount;

        internal void CheckDepth(int depth)
        {
            if (depth > maximumDepth)
                throw new QueryTranslationException(QueryTooComplex, "The query exceeds the configured nesting depth.");
        }

        internal void CountClause(int depth)
        {
            CheckDepth(depth);
            _clauseCount++;
            if (_clauseCount > maximumClauses)
                throw new QueryTranslationException(QueryTooComplex, "The query exceeds the configured Boolean clause limit.");
        }

        internal void CountGeneratedClauses(int count)
        {
            if (count <= 0)
                return;
            _clauseCount += count;
            if (_clauseCount > maximumClauses)
                throw new QueryTranslationException(QueryTooComplex, "The query exceeds the configured Boolean clause limit.");
        }
    }

    /// <summary>Applies a keyword field's normaliser to a query term, so that it matches the indexed form.</summary>
    /// <remarks>Wildcard metacharacters pass through the built-in normalisers unchanged.</remarks>
    private static string NormaliseTermFor(string field, string value, CompiledIndexSchema schema) =>
        !string.Equals(field, ServerDocumentMapper.DocumentIdField, StringComparison.Ordinal)
        && schema.Fields.TryGetValue(field, out CompiledFieldDefinition? definition)
        && definition.Normaliser is not null
            ? FieldValueCodec.NormaliseKeyword(definition, value)
            : value;

    private static CompiledFieldDefinition GetField(string field, CompiledIndexSchema schema)
    {
        if (string.IsNullOrWhiteSpace(field) || !schema.Fields.TryGetValue(field, out CompiledFieldDefinition? definition))
            throw new QueryTranslationException(InvalidQueryField, $"Field '{field}' is not present in the index schema.");
        return definition;
    }

    private sealed class QueryTranslationException(string code, string message) : Exception(message)
    {
        internal string Code { get; } = code;
    }
}
