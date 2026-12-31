using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

namespace Rowles.LeanCorpus.Server.AdminUI.DependencyInjection.QueryTranslation;

/// <summary>
/// Compiles the query subset that code-registered indexes support without a server schema, within the configured
/// depth and clause budget. Query-string text is parsed with bounded options and charged to the same budget.
/// </summary>
internal sealed class AdminQueryCompiler(LeanCorpusIndexAdminOptions options)
{
    private const string Unavailable = ApiFailureCodes.FeatureUnavailable;
    private readonly LeanCorpusIndexAdminOptions _options = options;
    private readonly Dictionary<string, IAnalyser> _fieldAnalysers = new(options.FieldAnalysers, StringComparer.Ordinal);

    /// <summary>Compiles the query subset that needs no schema, or returns why it cannot.</summary>
    internal (Query? Query, ApiFailure? Failure) Compile(QueryDefinition? definition)
    {
        int clauses = 0;
        try
        {
            return (Compile(definition, 1, ref clauses), null);
        }
        catch (QueryCompileException exception)
        {
            return (null, exception.Failure);
        }
        catch (QueryParseException exception)
        {
            string code = exception.IsLimitExceeded ? ApiFailureCodes.QueryTooComplex : ApiFailureCodes.InvalidQuery;
            return (null, new ApiFailure(code, exception.Message));
        }
    }

    private Query Compile(QueryDefinition? definition, int depth, ref int clauses)
    {
        if (definition is null)
            throw new QueryCompileException(ApiFailureCodes.InvalidQuery, "A query is required.");
        if (depth > _options.MaximumQueryDepth || ++clauses > _options.MaximumQueryClauses)
            throw new QueryCompileException(ApiFailureCodes.QueryTooComplex, $"Queries may nest {_options.MaximumQueryDepth} levels and contain {_options.MaximumQueryClauses} clauses.");
        switch (definition)
        {
            case MatchAllQueryDefinition:
                return new MatchAllDocsQuery();
            case MatchNoneQueryDefinition:
                return new MatchNoDocsQuery("The query matches no documents.");
            case TermQueryDefinition term:
                return new TermQuery(RequireField(term.Field), term.Value ?? string.Empty);
            case TermsQueryDefinition terms when terms.Values is { Count: > 0 }:
                clauses += terms.Values.Count;
                if (clauses > _options.MaximumQueryClauses)
                    throw new QueryCompileException(ApiFailureCodes.QueryTooComplex, $"Queries may contain {_options.MaximumQueryClauses} clauses.");
                return new TermInSetQuery(RequireField(terms.Field), terms.Values.Distinct(StringComparer.Ordinal));
            case PrefixQueryDefinition prefix:
                return new PrefixQuery(RequireField(prefix.Field), prefix.Prefix ?? string.Empty);
            case QueryStringDefinition text:
                string field = text.DefaultField ?? _options.DefaultSearchField
                    ?? throw new QueryCompileException(ApiFailureCodes.InvalidQuery, "Name a default field in the query string, or configure DefaultSearchField.");
                return ParseQueryString(field, text.Text ?? string.Empty, depth, ref clauses);
            case BooleanQueryDefinition boolean:
                BooleanQuery.Builder builder = new();
                AddClauses(builder, boolean.Must, Occur.Must, depth, ref clauses);
                AddClauses(builder, boolean.Should, Occur.Should, depth, ref clauses);
                AddClauses(builder, boolean.MustNot, Occur.MustNot, depth, ref clauses);
                if (boolean.MinimumShouldMatch is int minimum)
                {
                    if (minimum < 0)
                        throw new QueryCompileException(ApiFailureCodes.InvalidQuery, "MinimumShouldMatch cannot be negative.");
                    builder.SetMinimumNumberShouldMatch(minimum);
                }
                return builder.Build();
            default:
                throw new QueryCompileException(Unavailable, $"Code-registered indexes support match-all, match-none, term, terms, prefix, query-string and boolean queries; '{definition.GetType().Name}' needs a server schema.");
        }
    }

    /// <summary>
    /// Parses query-string text with bounded parser options, within what is left of the request's depth and clause
    /// budget, then charges the parsed clauses to that budget so text nested in a Boolean query shares it.
    /// </summary>
    private Query ParseQueryString(string field, string text, int depth, ref int clauses)
    {
        // This definition already counted as one clause; the parsed tree replaces it.
        int remainingClauses = _options.MaximumQueryClauses - clauses + 1;
        int remainingDepth = _options.MaximumQueryDepth - depth + 1;
        QueryParserOptions bounded = QueryParserOptions.Default with
        {
            MaxSyntaxDepth = Math.Min(remainingDepth, QueryParserOptions.Default.MaxSyntaxDepth) + 1,
            MaxQueryClauses = remainingClauses,
            MaxGraphPaths = Math.Min(QueryParserOptions.Default.MaxGraphPaths, remainingClauses),
            MaxCompiledPhraseClauses = Math.Min(QueryParserOptions.Default.MaxCompiledPhraseClauses, remainingClauses),
        };
        Query parsed = new QueryParser(field, static () => new StandardAnalyser(), bounded) { FieldAnalysers = _fieldAnalysers }.Parse(text);
        (int parsedClauses, int parsedDepth) = Measure(parsed);
        clauses += parsedClauses - 1;
        if (clauses > _options.MaximumQueryClauses || depth + parsedDepth - 1 > _options.MaximumQueryDepth)
            throw new QueryCompileException(ApiFailureCodes.QueryTooComplex, $"Queries may nest {_options.MaximumQueryDepth} levels and contain {_options.MaximumQueryClauses} clauses.");
        return parsed;
    }

    /// <summary>Counts the clauses and nesting depth of a parsed query.</summary>
    private static (int Clauses, int Depth) Measure(Query query)
    {
        IEnumerable<Query> children = query switch
        {
            BooleanQuery boolean => boolean.Clauses.Select(clause => clause.Query),
            DisjunctionMaxQuery disjunction => disjunction.Disjuncts,
            _ => [],
        };
        int clauses = 1, depth = 0;
        foreach (Query child in children)
        {
            (int childClauses, int childDepth) = Measure(child);
            clauses += childClauses;
            depth = Math.Max(depth, childDepth);
        }
        return (clauses, depth + 1);
    }

    private void AddClauses(BooleanQuery.Builder builder, IReadOnlyList<QueryDefinition>? clauses, Occur occur, int depth, ref int count)
    {
        if (clauses is null)
            return;
        foreach (QueryDefinition clause in clauses)
            builder.Add(Compile(clause, depth + 1, ref count), occur);
    }

    private static string RequireField(string? field) =>
        string.IsNullOrWhiteSpace(field) ? throw new QueryCompileException(ApiFailureCodes.InvalidQuery, "The query needs a field.") : field;

    private sealed class QueryCompileException(string code, string message) : Exception(message)
    {
        internal ApiFailure Failure { get; } = new(code, message);
    }
}
