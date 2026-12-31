using System.Diagnostics;
using Rowles.LeanCorpus.DependencyInjection;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

namespace Rowles.LeanCorpus.Server.AdminUI.DependencyInjection;

public sealed partial class LeanCorpusIndexAdminServices
{
    #region Search

    /// <inheritdoc />
    public async ValueTask<ServiceResult<SearchResponse>> SearchAsync(string indexName, SearchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Size < 1 || request.Size > _options.MaximumResults)
            return Failed<SearchResponse>(new ApiFailure(ApiFailureCodes.InvalidSearchRequest, $"The result size must be between 1 and {_options.MaximumResults}."));
        if (request.Sort is { Count: > 0 } || request.SearchAfter is not null || request.Facets is { Count: > 0 } || request.Aggregations is { Count: > 0 }
            || request.Collapse is not null || request.Rescore is not null || request.SessionId is not null || request.IncludeHighlights || request.Highlight is not null)
            return Failed<SearchResponse>(new ApiFailure(Unavailable, "Code-registered indexes support relevance-ordered searches only: no sorting, paging cursors, facets, aggregations, collapse, rescoring, sessions or highlights."));
        if (request.Consistency is RequestedConsistency.Replica or RequestedConsistency.ReadYourWrites || request.ReadToken is not null)
            return Failed<SearchResponse>(new ApiFailure(Unavailable, "Code-registered indexes search what the application last refreshed: they cannot wait for a write or read from a replica."));
        (LeanCorpusIndexReference? index, ApiFailure? failure) = await AcquireAsync(indexName, cancellationToken).ConfigureAwait(false);
        if (failure is not null)
            return Failed<SearchResponse>(failure);
        (Query? compiled, ApiFailure? invalid) = _queries.Compile(request.Query);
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
        (Query? compiled, ApiFailure? invalid) = _queries.Compile(request.Query);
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
            return Failed<ExplainResponse>(new ApiFailure(ApiFailureCodes.DocumentNotFound, "No document has that identifier."));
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
        (Query? compiled, ApiFailure? invalid) = _queries.Compile(request.Query);
        return Success(new ValidateQueryResponse(invalid is null, compiled?.ToString(), invalid));
    }

    /// <inheritdoc />
    public ValueTask<ServiceResult<SearchSessionResponse>> OpenSearchSessionAsync(string indexName, OpenSearchSessionRequest request, CancellationToken cancellationToken = default) =>
        Refused<SearchSessionResponse>("Search sessions are a server feature.");

    /// <inheritdoc />
    public ValueTask<ServiceResult<SearchSessionResponse>> CloseSearchSessionAsync(string indexName, string sessionId, CancellationToken cancellationToken = default) =>
        Refused<SearchSessionResponse>("Search sessions are a server feature.");

    #endregion
}
