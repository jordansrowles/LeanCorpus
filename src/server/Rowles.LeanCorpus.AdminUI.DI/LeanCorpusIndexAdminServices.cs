using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.DependencyInjection;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Services;

namespace Rowles.LeanCorpus.AdminUI.DependencyInjection;

/// <summary>
/// Implements the Admin UI's services over indexes registered in code. These indexes have no server schema or
/// registry, so the services read stored fields as they are, support a query subset that needs no schema, and refuse
/// creating, deleting, schema changes and document writes with <c>feature_unavailable</c>.
/// </summary>
public sealed class LeanCorpusIndexAdminServices : IIndexService, IInspectionService, IHealthService, IIndexMaintenanceService, ISearchService, IDocumentService
{
    private const string Unavailable = "feature_unavailable";
    private readonly ILeanCorpusIndexProvider _indexes;
    private readonly LeanCorpusIndexAdminOptions _options;
    private readonly TimeProvider _time;

    /// <summary>Creates the services over the registered indexes.</summary>
    /// <param name="indexes">The indexes registered with <c>AddLeanCorpus</c>.</param>
    /// <param name="options">How documents are identified and queries are read.</param>
    /// <param name="time">The clock for response metadata.</param>
    public LeanCorpusIndexAdminServices(ILeanCorpusIndexProvider indexes, LeanCorpusIndexAdminOptions options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(indexes);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        Validate(options);
        _indexes = indexes;
        _options = options;
        _time = time;
    }

    internal static void Validate(LeanCorpusIndexAdminOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.DocumentIdField, nameof(options.DocumentIdField));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaximumResults, nameof(options.MaximumResults));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaximumQueryDepth, nameof(options.MaximumQueryDepth));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaximumQueryClauses, nameof(options.MaximumQueryClauses));
    }

    #region Indexes

    /// <inheritdoc />
    public async ValueTask<ServiceResult<IReadOnlyList<IndexSummary>>> ListAsync(CancellationToken cancellationToken = default)
    {
        List<IndexSummary> summaries = [];
        foreach (string name in _indexes.Names.Order(StringComparer.Ordinal))
        {
            (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireAsync(name, cancellationToken).ConfigureAwait(false);
            long documents = 0;
            if (failure is null)
            {
                using SearcherLease lease = index!.AcquireSearcher();
                documents = lease.Searcher.Stats.LiveDocCount;
            }
            summaries.Add(new IndexSummary(name, name, string.Empty, documents, CreatedUtc(index)));
        }
        return Success<IReadOnlyList<IndexSummary>>(summaries);
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<IndexStatisticsResponse>> GetStatisticsAsync(string indexName, CancellationToken cancellationToken = default)
    {
        (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireAsync(indexName, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            return Failed<IndexStatisticsResponse>(failure);
        using SearcherLease lease = index!.AcquireSearcher();
        IndexStats stats = lease.Searcher.Stats;
        return Success(new IndexStatisticsResponse(
            indexName,
            string.Empty,
            stats.LiveDocCount,
            Math.Max(0, stats.TotalDocCount - stats.LiveDocCount),
            lease.Searcher.GetIndexSize().TotalSizeBytes,
            lease.Searcher.GetIndexSize().SegmentCount,
            lease.CommitGeneration));
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<RefreshIndexResponse>> RefreshAsync(RefreshIndexRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireAsync(request.IndexName, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            return Failed<RefreshIndexResponse>(failure);
        index!.Refresh();
        using SearcherLease lease = index.AcquireSearcher();
        return Success(new RefreshIndexResponse(request.IndexName, lease.CommitGeneration));
    }

    /// <inheritdoc />
    public ValueTask<ServiceResult<IndexSchemaResponse>> GetSchemaAsync(string indexName, CancellationToken cancellationToken = default) =>
        Refused<IndexSchemaResponse>("Code-registered indexes have no server schema; their fields are defined by the documents the application writes.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<IndexSummary>> CreateAsync(CreateIndexRequest request, CancellationToken cancellationToken = default) =>
        Refused<IndexSummary>("Indexes are registered in code with AddLeanCorpus; add the index there.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<bool>> DeleteAsync(DeleteIndexRequest request, CancellationToken cancellationToken = default) =>
        Refused<bool>("Indexes are registered in code with AddLeanCorpus; remove the index there.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<IndexSummary>> UpdateSettingsAsync(UpdateIndexSettingsRequest request, CancellationToken cancellationToken = default) =>
        Refused<IndexSummary>("Code-registered indexes take their settings from the application's registration.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<SchemaCompatibilityResponse>> CheckSchemaAsync(UpdateIndexSchemaRequest request, CancellationToken cancellationToken = default) =>
        Refused<SchemaCompatibilityResponse>("Code-registered indexes have no server schema.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<SchemaCompatibilityResponse>> UpdateSchemaAsync(UpdateIndexSchemaRequest request, CancellationToken cancellationToken = default) =>
        Refused<SchemaCompatibilityResponse>("Code-registered indexes have no server schema.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<AnalyseResponse>> AnalyseAsync(string? indexName, AnalyseRequest request, CancellationToken cancellationToken = default) =>
        Refused<AnalyseResponse>("Analysis needs a server schema.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<AliasesResponse>> ListAliasesAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Success(new AliasesResponse([])));

    /// <inheritdoc />
    public ValueTask<ServiceResult<AliasesResponse>> UpdateAliasesAsync(UpdateAliasesRequest request, CancellationToken cancellationToken = default) =>
        Refused<AliasesResponse>("Aliases are a server feature.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<ServerCapabilities>> GetCapabilitiesAsync(CancellationToken cancellationToken = default) =>
        Refused<ServerCapabilities>("Capabilities describe a server; this adapter serves code-registered indexes.");

    #endregion

    #region Inspection and health

    /// <inheritdoc />
    public async ValueTask<ServiceResult<InspectionResponse>> InspectAsync(string indexName, InspectionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Limit is < 1 or > 1_000)
            return Failed<InspectionResponse>(new ApiFailure("inspection_window_exceeded", "The inspection limit must be between 1 and 1000."));
        (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireAsync(indexName, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            return Failed<InspectionResponse>(failure);

        bool truncated = false;
        JsonElement data;
        switch (request.Resource)
        {
            case InspectionResource.Segments:
            {
                using SearcherLease lease = index!.AcquireSearcher();
                var segments = lease.Searcher.GetIndexSize().Segments;
                truncated = segments.Count > request.Limit;
                data = WriteJson(writer =>
                {
                    writer.WriteStartArray();
                    foreach (var segment in segments.Take(request.Limit))
                    {
                        writer.WriteStartObject();
                        writer.WriteString("name", segment.SegmentName);
                        writer.WriteNumber("totalSizeBytes", segment.TotalSizeBytes);
                        writer.WriteStartObject("fileSizes");
                        foreach ((string file, long size) in segment.FileSizes)
                            writer.WriteNumber(file, size);
                        writer.WriteEndObject();
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                });
                break;
            }
            case InspectionResource.Storage:
            {
                using SearcherLease lease = index!.AcquireSearcher();
                var size = lease.Searcher.GetIndexSize();
                data = WriteJson(writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteString("indexName", indexName);
                    writer.WriteNumber("totalSizeBytes", size.TotalSizeBytes);
                    writer.WriteNumber("segmentCount", size.SegmentCount);
                    writer.WriteEndObject();
                });
                break;
            }
            case InspectionResource.ReaderState:
            {
                LeanCorpusIndexDiagnostics diagnostics = index!.GetDiagnostics();
                data = WriteJson(writer =>
                {
                    writer.WriteStartObject();
                    writer.WriteString("indexName", indexName);
                    writer.WriteString("state", diagnostics.State.ToString());
                    writer.WriteString("health", diagnostics.Health.ToString());
                    writer.WriteNumber("activeLeases", diagnostics.ActiveSearcherLeases);
                    writer.WriteNumber("activeOperations", diagnostics.ActiveOperations);
                    writer.WriteNumber("refreshFailures", diagnostics.ConsecutiveRefreshFailures);
                    if (diagnostics.LastRefreshFailure is { } refreshFailure)
                        writer.WriteString("lastRefreshError", refreshFailure.Message);
                    writer.WriteEndObject();
                });
                break;
            }
            case InspectionResource.Documents:
            {
                using SearcherLease lease = index!.AcquireSearcher();
                TopDocs top = lease.Searcher.Search(new MatchAllDocsQuery(), request.Limit, cancellationToken);
                truncated = top.TotalHits > request.Limit;
                data = WriteJson(writer =>
                {
                    writer.WriteStartArray();
                    foreach (ScoreDoc hit in top.ScoreDocs)
                    {
                        IReadOnlyDictionary<string, IReadOnlyList<string>> stored = lease.Searcher.GetStoredFields(hit.DocId);
                        writer.WriteStartObject();
                        writer.WriteString("documentId", DocumentId(stored, hit.DocId));
                        writer.WritePropertyName("fields");
                        WriteStoredFields(writer, stored);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                });
                break;
            }
            default:
                return Failed<InspectionResponse>(new ApiFailure("inspection_not_supported", $"Inspection resource '{request.Resource}' is not available for code-registered indexes."));
        }
        return Success(new InspectionResponse(request.Resource, data, truncated));
    }

    /// <inheritdoc />
    public ValueTask<ServiceResult<TermsInspectionResponse>> InspectTermsAsync(string indexName, TermsInspectionRequest request, CancellationToken cancellationToken = default) =>
        Refused<TermsInspectionResponse>("Typed inspection is a server feature.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<PostingsInspectionResponse>> InspectPostingsAsync(string indexName, PostingsInspectionRequest request, CancellationToken cancellationToken = default) =>
        Refused<PostingsInspectionResponse>("Typed inspection is a server feature.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<DocumentInspectionResponse>> InspectDocumentAsync(string indexName, string documentId, CancellationToken cancellationToken = default) =>
        Refused<DocumentInspectionResponse>("Typed inspection is a server feature.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<CommitInspectionResponse>> InspectCommitAsync(string indexName, CancellationToken cancellationToken = default) =>
        Refused<CommitInspectionResponse>("Typed inspection is a server feature.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<FieldStatisticsResponse>> InspectFieldStatisticsAsync(string indexName, CancellationToken cancellationToken = default) =>
        Refused<FieldStatisticsResponse>("Typed inspection is a server feature.");

    /// <inheritdoc />
    /// <remarks>Opens every registered index that is not open yet, so that its state can be reported.</remarks>
    public async ValueTask<ServiceResult<HealthResponse>> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        List<IndexHealthSummary> summaries = [];
        foreach (string name in _indexes.Names.Order(StringComparer.Ordinal))
        {
            (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireAsync(name, cancellationToken).ConfigureAwait(false);
            if (failure is not null)
            {
                summaries.Add(new IndexHealthSummary(name, name, "Unavailable", 0, 0, 0, null, failure.Message, 0, 0, false, false, true, null));
                continue;
            }
            LeanCorpusIndexDiagnostics diagnostics = index!.GetDiagnostics();
            summaries.Add(new IndexHealthSummary(
                name,
                name,
                index.Mode.ToString(),
                diagnostics.CurrentGeneration,
                diagnostics.CurrentGeneration,
                0,
                null,
                diagnostics.LastFailure?.Exception.Message,
                0,
                diagnostics.ActiveSearcherLeases,
                false,
                diagnostics.SearchesAllowed,
                diagnostics.Health != LeanCorpusIndexHealth.Healthy,
                null));
        }
        bool healthy = summaries.All(summary => summary.IsUsable && !summary.IsDegraded);
        return Success(new HealthResponse(healthy, healthy ? "Healthy" : "Degraded", _time.GetUtcNow(), summaries));
    }

    /// <inheritdoc />
    public ValueTask<ServiceResult<ReadinessResponse>> GetReadinessAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(Success(new ReadinessResponse(true, "Ready", _time.GetUtcNow())));

    #endregion

    #region Maintenance

    /// <inheritdoc />
    public async ValueTask<ServiceResult<IndexMaintenanceResponse>> CommitAsync(string indexName, CancellationToken cancellationToken = default)
    {
        (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireWritableAsync(indexName, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            return Failed<IndexMaintenanceResponse>(failure);
        Stopwatch elapsed = Stopwatch.StartNew();
        int before = SegmentCount(index!);
        index!.Commit(refresh: true);
        return Success(Maintenance(index, indexName, "commit", before, elapsed));
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<IndexMaintenanceResponse>> ForceMergeAsync(string indexName, int maxSegments, CancellationToken cancellationToken = default)
    {
        if (maxSegments < 1)
            return Failed<IndexMaintenanceResponse>(new ApiFailure("invalid_request", "The maximum segment count must be at least 1."));
        (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireWritableAsync(indexName, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            return Failed<IndexMaintenanceResponse>(failure);
        Stopwatch elapsed = Stopwatch.StartNew();
        int before = SegmentCount(index!);
        using (LeanCorpusIndexOperation operation = index!.EnterOperation())
        {
            operation.Writer.ForceMerge(maxSegments);
            operation.Commit(refresh: true);
        }
        return Success(Maintenance(index, indexName, "forcemerge", before, elapsed));
    }

    private static IndexMaintenanceResponse Maintenance(LeanCorpusIndexReference index, string indexName, string operation, int before, Stopwatch elapsed)
    {
        using SearcherLease lease = index.AcquireSearcher();
        int after = lease.Searcher.GetIndexSize().SegmentCount;
        return new IndexMaintenanceResponse(indexName, operation, lease.CommitGeneration, before, after, Math.Max(0, before - after), elapsed.Elapsed.TotalMilliseconds);
    }

    private static int SegmentCount(LeanCorpusIndexReference index)
    {
        using SearcherLease lease = index.AcquireSearcher();
        return lease.Searcher.GetIndexSize().SegmentCount;
    }

    #endregion

    #region Search

    /// <inheritdoc />
    public async ValueTask<ServiceResult<SearchResponse>> SearchAsync(string indexName, SearchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Size < 1 || request.Size > _options.MaximumResults)
            return Failed<SearchResponse>(new ApiFailure("invalid_search_request", $"The result size must be between 1 and {_options.MaximumResults}."));
        if (request.Sort is { Count: > 0 } || request.SearchAfter is not null || request.Facets is { Count: > 0 } || request.Aggregations is { Count: > 0 }
            || request.Collapse is not null || request.Rescore is not null || request.SessionId is not null || request.IncludeHighlights || request.Highlight is not null)
            return Failed<SearchResponse>(new ApiFailure(Unavailable, "Code-registered indexes support relevance-ordered searches only: no sorting, paging cursors, facets, aggregations, collapse, rescoring, sessions or highlights."));
        (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireAsync(indexName, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            return Failed<SearchResponse>(failure);
        (Query? compiled, ApiFailure? invalid) = Compile(request.Query);
        if (invalid is not null)
            return Failed<SearchResponse>(invalid);

        Stopwatch elapsed = Stopwatch.StartNew();
        using SearcherLease lease = index!.AcquireSearcher();
        TopDocs top = lease.Searcher.Search(compiled!, request.Size, cancellationToken);
        SearchHit[] hits = top.ScoreDocs.Select(hit =>
        {
            IReadOnlyDictionary<string, IReadOnlyList<string>> stored = lease.Searcher.GetStoredFields(hit.DocId);
            return new SearchHit(DocumentId(stored, hit.DocId), hit.Score, request.IncludeDocuments ? WriteJson(writer => WriteStoredFields(writer, stored)) : null);
        }).ToArray();
        return Success(new SearchResponse(hits, top.TotalHits, TotalHitsRelation.Exact, ScoringModel.ShardLocal,
            new ShardSearchSummary(1, top.IsPartial ? 0 : 1, top.IsPartial ? 1 : 0, 0), new SearchTiming((long)elapsed.Elapsed.TotalMilliseconds), IsPartial: top.IsPartial));
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<CountResponse>> CountAsync(string indexName, CountRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.SessionId is not null)
            return Failed<CountResponse>(new ApiFailure(Unavailable, "Search sessions are a server feature."));
        (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireAsync(indexName, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            return Failed<CountResponse>(failure);
        (Query? compiled, ApiFailure? invalid) = Compile(request.Query);
        if (invalid is not null)
            return Failed<CountResponse>(invalid);
        using SearcherLease lease = index!.AcquireSearcher();
        return Success(new CountResponse(lease.Searcher.Count(compiled!), lease.CommitGeneration));
    }

    /// <inheritdoc />
    /// <remarks>Only term queries can be explained over a code-registered index.</remarks>
    public async ValueTask<ServiceResult<ExplainResponse>> ExplainAsync(string indexName, ExplainRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Query is not TermQueryDefinition term)
            return Failed<ExplainResponse>(new ApiFailure(Unavailable, "Code-registered indexes can explain term queries only."));
        (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireAsync(indexName, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            return Failed<ExplainResponse>(failure);
        using SearcherLease lease = index!.AcquireSearcher();
        if (FindDocument(lease, request.DocumentId) is not int document)
            return Failed<ExplainResponse>(new ApiFailure("document_not_found", "No document has that identifier."));
        Explanation? explanation = lease.Searcher.Explain(new TermQuery(term.Field, term.Value), document);
        return Success(explanation is null ? new ExplainResponse(false, null, "The query does not match the document.") : ToExplainResponse(explanation));
    }

    private static ExplainResponse ToExplainResponse(Explanation explanation) =>
        new(explanation.Score > 0f, explanation.Score, explanation.Description, explanation.Details.Select(ToExplainResponse).ToArray());

    /// <inheritdoc />
    public ValueTask<ServiceResult<SuggestResponse>> SuggestAsync(string indexName, SuggestRequest request, CancellationToken cancellationToken = default) =>
        Refused<SuggestResponse>("Suggestions need a server schema.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<RankEvaluationResponse>> EvaluateRankingAsync(string indexName, RankEvaluationRequest request, CancellationToken cancellationToken = default) =>
        Refused<RankEvaluationResponse>("Rank evaluation is a server feature.");

    /// <inheritdoc />
    public async ValueTask<ServiceResult<ValidateQueryResponse>> ValidateQueryAsync(string indexName, ValidateQueryRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        (_, ApiFailure? failure) = await AcquireAsync(indexName, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            return Failed<ValidateQueryResponse>(failure);
        (Query? compiled, ApiFailure? invalid) = Compile(request.Query);
        return Success(new ValidateQueryResponse(invalid is null, compiled?.ToString(), invalid));
    }

    /// <inheritdoc />
    public ValueTask<ServiceResult<SearchSessionResponse>> OpenSearchSessionAsync(string indexName, OpenSearchSessionRequest request, CancellationToken cancellationToken = default) =>
        Refused<SearchSessionResponse>("Search sessions are a server feature.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<SearchSessionResponse>> CloseSearchSessionAsync(string indexName, string sessionId, CancellationToken cancellationToken = default) =>
        Refused<SearchSessionResponse>("Search sessions are a server feature.");

    #endregion

    #region Query subset

    /// <summary>Compiles the query subset that needs no schema, or returns why it cannot.</summary>
    private (Query? Query, ApiFailure? Failure) Compile(QueryDefinition? definition)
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
            // Parser budgets report "configured ... limit"; anything else is a syntax error.
            string code = exception.Message.Contains("configured", StringComparison.Ordinal) ? "query_too_complex" : "invalid_query";
            return (null, new ApiFailure(code, exception.Message));
        }
    }

    private Query Compile(QueryDefinition? definition, int depth, ref int clauses)
    {
        if (definition is null)
            throw new QueryCompileException("invalid_query", "A query is required.");
        if (depth > _options.MaximumQueryDepth || ++clauses > _options.MaximumQueryClauses)
            throw new QueryCompileException("query_too_complex", $"Queries may nest {_options.MaximumQueryDepth} levels and contain {_options.MaximumQueryClauses} clauses.");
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
                    throw new QueryCompileException("query_too_complex", $"Queries may contain {_options.MaximumQueryClauses} clauses.");
                return new TermInSetQuery(RequireField(terms.Field), terms.Values.Distinct(StringComparer.Ordinal));
            case PrefixQueryDefinition prefix:
                return new PrefixQuery(RequireField(prefix.Field), prefix.Prefix ?? string.Empty);
            case QueryStringDefinition text:
                string field = text.DefaultField ?? _options.DefaultSearchField
                    ?? throw new QueryCompileException("invalid_query", "Name a default field in the query string, or configure DefaultSearchField.");
                return ParseQueryString(field, text.Text ?? string.Empty, depth, ref clauses);
            case BooleanQueryDefinition boolean:
                BooleanQuery.Builder builder = new();
                AddClauses(builder, boolean.Must, Occur.Must, depth, ref clauses);
                AddClauses(builder, boolean.Should, Occur.Should, depth, ref clauses);
                AddClauses(builder, boolean.MustNot, Occur.MustNot, depth, ref clauses);
                if (boolean.MinimumShouldMatch is int minimum)
                {
                    if (minimum < 0)
                        throw new QueryCompileException("invalid_query", "MinimumShouldMatch cannot be negative.");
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
        Query parsed = new QueryParser(field, new StandardAnalyser(), bounded).Parse(text);
        (int parsedClauses, int parsedDepth) = Measure(parsed);
        clauses += parsedClauses - 1;
        if (clauses > _options.MaximumQueryClauses || depth + parsedDepth - 1 > _options.MaximumQueryDepth)
            throw new QueryCompileException("query_too_complex", $"Queries may nest {_options.MaximumQueryDepth} levels and contain {_options.MaximumQueryClauses} clauses.");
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
        string.IsNullOrWhiteSpace(field) ? throw new QueryCompileException("invalid_query", "The query needs a field.") : field;

    private sealed class QueryCompileException(string code, string message) : Exception(message)
    {
        internal ApiFailure Failure { get; } = new(code, message);
    }

    #endregion

    #region Documents

    /// <inheritdoc />
    public async ValueTask<ServiceResult<DocumentResponse>> GetAsync(string indexName, string documentId, CancellationToken cancellationToken = default)
    {
        (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireAsync(indexName, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            return Failed<DocumentResponse>(failure);
        using SearcherLease lease = index!.AcquireSearcher();
        DocumentResponse document = ReadDocument(lease, documentId);
        return document.Found ? Success(document) : Failed<DocumentResponse>(new ApiFailure("document_not_found", "No document has that identifier."));
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<MultiGetResponse>> MultiGetAsync(string indexName, MultiGetRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.DocumentIds is null || request.DocumentIds.Count < 1 || request.DocumentIds.Count > _options.MaximumResults)
            return Failed<MultiGetResponse>(new ApiFailure("invalid_multi_get_request", $"Request between 1 and {_options.MaximumResults} document IDs."));
        (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireAsync(indexName, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            return Failed<MultiGetResponse>(failure);
        using SearcherLease lease = index!.AcquireSearcher();
        return Success(new MultiGetResponse(request.DocumentIds.Select(id => ReadDocument(lease, id)).ToArray(), lease.CommitGeneration));
    }

    /// <inheritdoc />
    public ValueTask<ServiceResult<BulkDocumentsResponse>> BulkAsync(BulkDocumentsRequest request, CancellationToken cancellationToken = default) =>
        Refused<BulkDocumentsResponse>("The application writes documents to code-registered indexes; the Admin UI is read-only for them.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<DeleteByQueryResponse>> DeleteByQueryAsync(string indexName, DeleteByQueryRequest request, CancellationToken cancellationToken = default) =>
        Refused<DeleteByQueryResponse>("The application writes documents to code-registered indexes; the Admin UI is read-only for them.");

    private DocumentResponse ReadDocument(SearcherLease lease, string documentId) =>
        FindDocument(lease, documentId) is int document
            ? new DocumentResponse(documentId, true, WriteJson(writer => WriteStoredFields(writer, lease.Searcher.GetStoredFields(document))))
            : new DocumentResponse(documentId, false, null);

    private int? FindDocument(SearcherLease lease, string documentId)
    {
        if (string.IsNullOrEmpty(documentId))
            return null;
        TopDocs match = lease.Searcher.Search(new TermQuery(_options.DocumentIdField, documentId), 1);
        return match.ScoreDocs.Length == 0 ? null : match.ScoreDocs[0].DocId;
    }

    private string DocumentId(IReadOnlyDictionary<string, IReadOnlyList<string>> stored, int documentNumber) =>
        stored.TryGetValue(_options.DocumentIdField, out IReadOnlyList<string>? values) && values.Count > 0
            ? values[0]
            : "#" + documentNumber.ToString(CultureInfo.InvariantCulture);

    /// <summary>Writes stored fields as a JSON object: one value as a string, several as an array.</summary>
    private static void WriteStoredFields(Utf8JsonWriter writer, IReadOnlyDictionary<string, IReadOnlyList<string>> stored)
    {
        writer.WriteStartObject();
        foreach ((string name, IReadOnlyList<string> values) in stored.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (values.Count == 1)
            {
                writer.WriteString(name, values[0]);
                continue;
            }
            writer.WriteStartArray(name);
            foreach (string value in values)
                writer.WriteStringValue(value);
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }

    #endregion

    #region Helpers

    private async ValueTask<(LeanCorpusIndexReference? Index, ApiFailure? Failure)> AcquireAsync(string? indexName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(indexName) || !_indexes.Names.Contains(indexName, StringComparer.Ordinal))
            return (null, new ApiFailure("index_not_found", "No index with that name is registered."));
        try
        {
            return (await _indexes.AcquireAsync(indexName, cancellationToken).ConfigureAwait(false), null);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException)
        {
            return (null, new ApiFailure("index_unavailable", $"The index could not be opened: {exception.Message}", true));
        }
    }

    private async ValueTask<(LeanCorpusIndexReference? Index, ApiFailure? Failure)> AcquireWritableAsync(string indexName, CancellationToken cancellationToken)
    {
        (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireAsync(indexName, cancellationToken).ConfigureAwait(false);
        if (failure is null && !index!.GetDiagnostics().WritesAllowed)
            return (null, new ApiFailure("index_read_only", "The index is registered read-only or its writer has failed."));
        return (index, failure);
    }

    private static DateTimeOffset CreatedUtc(LeanCorpusIndexReference? index) =>
        index is not null && Directory.Exists(index.Path)
            ? new DateTimeOffset(Directory.GetCreationTimeUtc(index.Path), TimeSpan.Zero)
            : DateTimeOffset.UnixEpoch;

    private static JsonElement WriteJson(Action<Utf8JsonWriter> write)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
            write(writer);
        using JsonDocument document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private ResponseMetadata Metadata() => new(Guid.NewGuid().ToString("N"), ServerApiVersions.V1, _time.GetUtcNow());

    private ServiceResult<T> Success<T>(T value) => ServiceResult<T>.Success(Metadata(), value);

    private ServiceResult<T> Failed<T>(ApiFailure failure) => ServiceResult<T>.Failed(Metadata(), failure);

    private ValueTask<ServiceResult<T>> Refused<T>(string message) => ValueTask.FromResult(Failed<T>(new ApiFailure(Unavailable, message)));

    #endregion
}
