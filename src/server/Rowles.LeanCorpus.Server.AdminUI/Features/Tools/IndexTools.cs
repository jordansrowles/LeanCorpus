using System.Text.Json;
using Rowles.LeanCorpus.Server.AdminUI.Components.Workbench;
using Rowles.LeanCorpus.Server.AdminUI.Hosting;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Serialisation;
using Rowles.LeanCorpus.Server.Abstractions.Services;

namespace Rowles.LeanCorpus.Server.AdminUI.Features.Tools;

/// <summary>
/// The service calls each index section offers beyond its guided views. Each action's permission matches the role the
/// server requires for the call, so the view never offers what the server would refuse.
/// </summary>
public sealed class IndexTools(
    WorkbenchActions actions,
    LeanCorpusAdminAccess access,
    IIndexService indices,
    IDocumentService documents,
    ISearchService search,
    IInspectionService inspection)
{
    private static ServerJsonSerialiserContext Contracts => ServerJsonSerialiserContext.Default;

    private static WorkbenchJsonContext Inputs => WorkbenchJsonContext.Default;

    /// <summary>Reads the index's schema and settings, which the schema tools start from.</summary>
    public ValueTask<ServiceResult<IndexSchemaResponse>> ReadSchemaAsync(string indexName, CancellationToken cancellationToken = default) =>
        access.RunAsync(AdminPermission.View, token => indices.GetSchemaAsync(indexName, token), cancellationToken);

    #region Schema and settings

    /// <summary>Checking and changing the schema, and changing settings, starting from the current values.</summary>
    public IReadOnlyList<WorkbenchAction> Schema(IndexSchemaResponse current)
    {
        ArgumentNullException.ThrowIfNull(current);
        string indexName = current.IndexName;
        UpdateIndexSchemaRequest schema = new(indexName, current.Schema);
        return
        [
            actions.Create("check-schema", "Check schema change",
                "Compares a proposed schema with the current one and reports whether it can be applied, and what would need a reindex. Nothing is changed.",
                AdminPermission.View, schema, Contracts.UpdateIndexSchemaRequest, Contracts.SchemaCompatibilityResponse,
                (request, token) => indices.CheckSchemaAsync(request with { IndexName = indexName }, token)),
            actions.Create("update-schema", "Update schema",
                "Applies a compatible schema change. Run the check first; a change that needs confirmation returns a token to send back.",
                AdminPermission.Administer, schema, Contracts.UpdateIndexSchemaRequest, Contracts.SchemaCompatibilityResponse,
                (request, token) => indices.UpdateSchemaAsync(request with { IndexName = indexName }, token), changesData: true, OperationKind.UpdateIndexSchema),
            actions.Create("update-settings", "Update settings",
                "Changes the refresh and commit intervals, the default field and the query clause limit. Intervals are written as hh:mm:ss.",
                AdminPermission.Administer, new UpdateIndexSettingsRequest(indexName, current.Settings), Contracts.UpdateIndexSettingsRequest, Contracts.IndexSummary,
                (request, token) => indices.UpdateSettingsAsync(request with { IndexName = indexName }, token), changesData: true, OperationKind.UpdateIndexSettings),
        ];
    }

    #endregion

    #region Documents

    /// <summary>Reading several documents, previewing and running delete-by-query, and bulk writes.</summary>
    public IReadOnlyList<WorkbenchAction> Documents(string indexName)
    {
        QueryDefinition sampleQuery = new TermQueryDefinition("id", "replace-me");
        return
        [
            actions.Create("multi-get", "Get several",
                "Reads up to a page of documents by identifier in one call. Missing documents are reported, not treated as errors.",
                AdminPermission.View, new MultiGetRequest(["first-id", "second-id"]), Contracts.MultiGetRequest, Contracts.MultiGetResponse,
                (request, token) => documents.MultiGetAsync(indexName, request, token)),
            actions.Create("delete-preview", "Preview delete",
                "Counts the documents a delete-by-query would remove. Run this before deleting; nothing is changed.",
                AdminPermission.View, new CountRequest(sampleQuery), Contracts.CountRequest, Contracts.CountResponse,
                (request, token) => search.CountAsync(indexName, request with { SessionId = null }, token)),
            actions.Create("delete-by-query", "Delete by query",
                "Deletes every document matching the query. Preview the count first with the same query; this cannot be undone.",
                AdminPermission.Operate, new DeleteByQueryRequest(sampleQuery, Refresh: true), Contracts.DeleteByQueryRequest, Contracts.DeleteByQueryResponse,
                (request, token) => documents.DeleteByQueryAsync(indexName, request, token), changesData: true, OperationKind.WriteDocuments),
            actions.Create("bulk", "Bulk write",
                "Indexes, updates and deletes several documents in one request. An idempotency key makes a retried request safe.",
                AdminPermission.Operate,
                new BulkDocumentsRequest(indexName,
                [
                    new BulkDocumentOperation(DocumentOperationKind.Index, "first-id", SampleDocument()),
                    new BulkDocumentOperation(DocumentOperationKind.Delete, "second-id"),
                ], Refresh: true, IdempotencyKey: "replace-with-a-unique-key"),
                Contracts.BulkDocumentsRequest, Contracts.BulkDocumentsResponse,
                (request, token) => documents.BulkAsync(request with { IndexName = indexName }, token), changesData: true, OperationKind.WriteDocuments),
        ];
    }

    #endregion

    #region Search tools

    /// <summary>Suggestions, ranking evaluation and point-in-time search sessions.</summary>
    public IReadOnlyList<WorkbenchAction> Search(string indexName) =>
    [
        actions.Create("suggest", "Suggest",
            "Suggests corrections or completions for text in one field.",
            AdminPermission.View, new SuggestRequest("serch", "title"), Contracts.SuggestRequest, Contracts.SuggestResponse,
            (request, token) => search.SuggestAsync(indexName, request, token)),
        actions.Create("rank-evaluation", "Evaluate ranking",
            "Scores queries against documents you have rated, to compare relevance changes. Ratings at or above the threshold count as relevant.",
            AdminPermission.View,
            new RankEvaluationRequest([new RatedQuery("example", new MatchQueryDefinition("title", "search"), [new RatedDocument("first-id", 3)])]),
            Contracts.RankEvaluationRequest, Contracts.RankEvaluationResponse,
            (request, token) => search.EvaluateRankingAsync(indexName, request, token)),
        actions.Create("open-session", "Open session",
            "Pins the current view of the index so later searches and cursors see the same documents. The keep-alive is written as hh:mm:ss.",
            AdminPermission.View, new OpenSearchSessionRequest(TimeSpan.FromMinutes(5)), Contracts.OpenSearchSessionRequest, Contracts.SearchSessionResponse,
            (request, token) => search.OpenSearchSessionAsync(indexName, request, token)),
        actions.Create("close-session", "Close session",
            "Releases a search session before its keep-alive ends.",
            AdminPermission.View, new SessionInput("session-id"), Inputs.SessionInput, Contracts.SearchSessionResponse,
            (request, token) => search.CloseSearchSessionAsync(indexName, request.SessionId, token)),
    ];

    #endregion

    #region Analysis

    /// <summary>Running text through the index's analysers.</summary>
    public IReadOnlyList<WorkbenchAction> Analysis(string indexName) =>
    [
        actions.Create("analyse", "Analyse",
            "Shows the tokens a field's analyser, a named analyser or an inline definition produces for some text. Turn on stages to see each step.",
            AdminPermission.View, new AnalyseRequest("The quick brown foxes jumped", Field: "title", IncludeStages: true), Contracts.AnalyseRequest, Contracts.AnalyseResponse,
            (request, token) => indices.AnalyseAsync(indexName, request, token)),
    ];

    #endregion

    #region Inspector

    /// <summary>Reading the index's storage: inventory, terms, postings, stored documents, commits and field statistics.</summary>
    public IReadOnlyList<WorkbenchAction> Inspector(string indexName) =>
    [
        actions.Create("inspect", "Inspect",
            "Lists one part of the index: IndexInventory, ReaderState, Fields, Segments, Terms, Postings, Analysis, VectorGraph, Documents or Storage.",
            AdminPermission.View, new InspectionRequest(InspectionResource.Segments, 50), Contracts.InspectionRequest, Contracts.InspectionResponse,
            (request, token) => inspection.InspectAsync(indexName, request, token)),
        actions.Create("terms", "Terms",
            "Lists a field's terms in order, optionally from a prefix. Pass the last term as 'after' to read the next page.",
            AdminPermission.View, new TermsInspectionRequest("title", Limit: 50), Contracts.TermsInspectionRequest, Contracts.TermsInspectionResponse,
            (request, token) => inspection.InspectTermsAsync(indexName, request, token)),
        actions.Create("postings", "Postings",
            "Lists the documents and positions for one term.",
            AdminPermission.View, new PostingsInspectionRequest("title", "search", Limit: 50), Contracts.PostingsInspectionRequest, Contracts.PostingsInspectionResponse,
            (request, token) => inspection.InspectPostingsAsync(indexName, request, token)),
        actions.Create("stored-document", "Stored document",
            "Shows how one document is stored: its fields, doc values and where it lives.",
            AdminPermission.View, new DocumentInput("first-id"), Inputs.DocumentInput, Contracts.DocumentInspectionResponse,
            (request, token) => inspection.InspectDocumentAsync(indexName, request.DocumentId, token)),
        actions.Create("commit", "Commit point",
            "Shows the latest commit: its generation, segments and files.",
            AdminPermission.View, Contracts.CommitInspectionResponse,
            token => inspection.InspectCommitAsync(indexName, token)),
        actions.Create("field-statistics", "Field statistics",
            "Shows document, term and length statistics for every field.",
            AdminPermission.View, Contracts.FieldStatisticsResponse,
            token => inspection.InspectFieldStatisticsAsync(indexName, token)),
    ];

    #endregion

    private static JsonElement SampleDocument()
    {
        using JsonDocument document = JsonDocument.Parse("""{ "id": "first-id", "title": "An example document" }""");
        return document.RootElement.Clone();
    }
}
