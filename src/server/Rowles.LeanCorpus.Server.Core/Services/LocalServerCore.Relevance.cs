using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Core.Execution;
using Rowles.LeanCorpus.Server.Core.Relevance;
using Rowles.LeanCorpus.Server.Core.Runtime;

namespace Rowles.LeanCorpus.Server.Core.Services;

public sealed partial class LocalServerCore
{
    #region Suggest and rank evaluation

    /// <inheritdoc />
    public async ValueTask<ServiceResult<SuggestResponse>> SuggestAsync(string indexName, SuggestRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.Search, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitLocalSearchAsync(start, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<SuggestResponse>(start.Context, refused);
        if (!TryGetEntry(indexName, out IndexRuntimeEntry? entry))
            return Failure<SuggestResponse>(start.Context, new ApiFailure(IndexNotFound, IndexNotFoundMessage));
        try
        {
            SuggestResponse response = await LocalExecutor.SuggestAsync(entry!.Handle, request, cancellationToken).ConfigureAwait(false);
            await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
            return Success(start.Context, response);
        }
        catch (LocalExecutionException exception)
        {
            return Failure<SuggestResponse>(start.Context, exception.Failure);
        }
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<RankEvaluationResponse>> EvaluateRankingAsync(string indexName, RankEvaluationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.Search, indexName, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitLocalSearchAsync(start, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<RankEvaluationResponse>(start.Context, refused);
        if (!TryGetEntry(indexName, out IndexRuntimeEntry? entry))
            return Failure<RankEvaluationResponse>(start.Context, new ApiFailure(IndexNotFound, IndexNotFoundMessage));
        if (ValidateRankEvaluation(request) is { } invalid)
            return Failure<RankEvaluationResponse>(start.Context, new ApiFailure(ApiFailureCodes.InvalidRankEvaluationRequest, invalid));

        List<RankEvaluationQueryResult> details = new(request.Requests.Count);
        foreach (RatedQuery rated in request.Requests)
        {
            try
            {
                SearchResponse response = await _executor.SearchAsync(start.Context, entry!.Handle, new SearchRequest(rated.Query, request.K, IncludeDocuments: false), cancellationToken).ConfigureAwait(false);
                details.Add(RankEvaluation.Score(rated, response.Hits.Select(hit => hit.DocumentId).ToArray(), request));
            }
            catch (LocalExecutionException exception)
            {
                details.Add(new RankEvaluationQueryResult(rated.Id, 0, [], exception.Failure));
            }
            catch (Rowles.LeanCorpus.Search.QueryExpansionLimitException exception)
            {
                details.Add(new RankEvaluationQueryResult(rated.Id, 0, [], new ApiFailure(ApiFailureCodes.QueryTooComplex, exception.Message)));
            }
        }
        double[] scored = details.Where(detail => detail.Failure is null).Select(detail => detail.Score).ToArray();
        await PublishAuditAsync(start.Context, true, null, cancellationToken).ConfigureAwait(false);
        return Success(start.Context, new RankEvaluationResponse(request.Metric, scored.Length == 0 ? 0 : scored.Average(), details));
    }

    private string? ValidateRankEvaluation(RankEvaluationRequest request)
    {
        if (request.Requests is null || request.Requests.Count < 1 || request.Requests.Count > _options.MaximumRankEvaluationQueries)
            return $"Send between 1 and {_options.MaximumRankEvaluationQueries} rated queries.";
        if (request.K < 1 || request.K > _options.MaximumSearchResults)
            return $"K must be between 1 and {_options.MaximumSearchResults}.";
        if (!Enum.IsDefined(request.Metric))
            return "The metric is not supported.";
        if (request.RelevantRatingThreshold < 1)
            return "The relevant rating threshold must be at least 1.";
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (RatedQuery rated in request.Requests)
        {
            if (rated is null || string.IsNullOrEmpty(rated.Id) || rated.Query is null || rated.Ratings is null)
                return "Every rated query needs an id, a query and ratings.";
            if (!ids.Add(rated.Id))
                return $"Rated query id '{rated.Id}' is repeated.";
            if (rated.Ratings.Any(rating => rating is null || string.IsNullOrEmpty(rating.DocumentId) || rating.Rating < 0))
                return $"Rated query '{rated.Id}' has a rating without a document ID or with a negative value.";
        }
        return null;
    }

    #endregion
}
