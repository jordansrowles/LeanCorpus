using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;

namespace Rowles.LeanCorpus.Server.Abstractions.Services;

/// <summary>Executes searches and explanations.</summary>
public interface ISearchService
{
    /// <summary>Executes a search against an index.</summary>
    ValueTask<ServiceResult<SearchResponse>> SearchAsync(string indexName, SearchRequest request, CancellationToken cancellationToken = default);

    /// <summary>Explains a score for one document.</summary>
    ValueTask<ServiceResult<ExplainResponse>> ExplainAsync(string indexName, ExplainRequest request, CancellationToken cancellationToken = default);

    /// <summary>Counts the documents that match a query.</summary>
    ValueTask<ServiceResult<CountResponse>> CountAsync(string indexName, CountRequest request, CancellationToken cancellationToken = default);

    /// <summary>Suggests spelling corrections or completions from a field's indexed terms.</summary>
    ValueTask<ServiceResult<SuggestResponse>> SuggestAsync(string indexName, SuggestRequest request, CancellationToken cancellationToken = default);

    /// <summary>Runs rated queries and scores the ranking with an information-retrieval metric.</summary>
    ValueTask<ServiceResult<RankEvaluationResponse>> EvaluateRankingAsync(string indexName, RankEvaluationRequest request, CancellationToken cancellationToken = default);

    /// <summary>Checks a query without running it.</summary>
    ValueTask<ServiceResult<ValidateQueryResponse>> ValidateQueryAsync(string indexName, ValidateQueryRequest request, CancellationToken cancellationToken = default);

    /// <summary>Opens a point-in-time search session.</summary>
    ValueTask<ServiceResult<SearchSessionResponse>> OpenSearchSessionAsync(string indexName, OpenSearchSessionRequest request, CancellationToken cancellationToken = default);

    /// <summary>Closes a search session and releases its snapshot.</summary>
    ValueTask<ServiceResult<SearchSessionResponse>> CloseSearchSessionAsync(string indexName, string sessionId, CancellationToken cancellationToken = default);
}
