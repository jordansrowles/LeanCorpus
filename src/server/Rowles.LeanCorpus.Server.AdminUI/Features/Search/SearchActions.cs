using Rowles.LeanCorpus.Server.AdminUI.Hosting;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Serialisation;
using Rowles.LeanCorpus.Server.Abstractions.Services;

namespace Rowles.LeanCorpus.Server.AdminUI.Features.Search;

/// <summary>Runs searches, counts, validation and explanations for the signed-in user.</summary>
public sealed class SearchActions(LeanCorpusAdminAccess access, ISearchService search)
{
    /// <summary>Search request offered by the workbench.</summary>
    public const string SampleRequest = """
        {
          "query": { "kind": "matchAll" },
          "size": 10
        }
        """;

    /// <summary>Most hits one workbench search returns.</summary>
    internal const int MaximumSize = 100;

    /// <summary>Parses a full search request from the editor.</summary>
    public static ServiceResult<SearchRequest> Parse(string requestJson)
    {
        if (!AdminResults.TryParse(requestJson, ServerJsonSerialiserContext.Default.SearchRequest, "search request", out SearchRequest? request, out ApiFailure? invalid))
            return AdminResults.Invalid<SearchRequest>(invalid!);
        if (request!.Query is null)
            return AdminResults.Invalid<SearchRequest>(ApiFailureCodes.InvalidRequest, "The search request needs a query.");
        if (request.Size is < 0 or > MaximumSize)
            return AdminResults.Invalid<SearchRequest>(ApiFailureCodes.InvalidRequest, $"The workbench returns at most {MaximumSize} hits; set size between 0 and {MaximumSize}.");
        return ServiceResult<SearchRequest>.Success(new ResponseMetadata(string.Empty, ServerApiVersions.V1, DateTimeOffset.UtcNow), request);
    }

    /// <summary>Runs a search, asking for highlights with UI-owned markers so they can be rendered safely.</summary>
    public ValueTask<ServiceResult<SearchResponse>> SearchAsync(string indexName, SearchRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Highlight is not null || request.IncludeHighlights)
            request = request with { Highlight = (request.Highlight ?? new HighlightDefinition()) with { PreTag = HighlightMarkers.Open, PostTag = HighlightMarkers.Close } };
        return access.RunAsync(AdminPermission.View, token => search.SearchAsync(indexName, request, token), cancellationToken);
    }

    /// <summary>Counts the documents matching a query.</summary>
    public ValueTask<ServiceResult<CountResponse>> CountAsync(string indexName, QueryDefinition query, CancellationToken cancellationToken = default) =>
        access.RunAsync(AdminPermission.View, token => search.CountAsync(indexName, new CountRequest(query), token), cancellationToken);

    /// <summary>Checks a query without running it.</summary>
    public ValueTask<ServiceResult<ValidateQueryResponse>> ValidateAsync(string indexName, QueryDefinition query, CancellationToken cancellationToken = default) =>
        access.RunAsync(AdminPermission.View, token => search.ValidateQueryAsync(indexName, new ValidateQueryRequest(query), token), cancellationToken);

    /// <summary>Explains how one document scores against a query.</summary>
    public ValueTask<ServiceResult<ExplainResponse>> ExplainAsync(string indexName, string documentId, QueryDefinition query, CancellationToken cancellationToken = default) =>
        access.RunAsync(AdminPermission.View, token => search.ExplainAsync(indexName, new ExplainRequest(documentId, query), token), cancellationToken);
}
