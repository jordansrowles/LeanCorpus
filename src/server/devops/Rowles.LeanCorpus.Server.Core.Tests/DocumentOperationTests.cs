using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Core.Configuration;

namespace Rowles.LeanCorpus.Server.Core.Tests;

[Area(TestArea.Server)]
public sealed class DocumentOperationTests
{
    #region Get and multi-get

    [Fact]
    public async Task GetReturnsTheIndexedDocumentAndMissingIdsAreReported()
    {
        await using IndexScope scope = await OpenAsync();

        DocumentResponse found = (await scope.Server.GetAsync(IndexScope.IndexName, "b")).Value!;
        Assert.True(found.Found);
        Assert.Equal("peak", found.Document!.Value.GetProperty("brand").GetString());
        Assert.Equal("document_not_found", (await scope.Server.GetAsync(IndexScope.IndexName, "zzz")).Failure?.Code);
        Assert.Equal("index_not_found", (await scope.Server.GetAsync("missing", "a")).Failure?.Code);
    }

    [Fact]
    public async Task MultiGetAnswersInRequestOrderFromOneSnapshot()
    {
        await using IndexScope scope = await OpenAsync(options => options.MaximumMultiGetDocuments = 3);

        MultiGetResponse read = (await scope.Server.MultiGetAsync(IndexScope.IndexName, new MultiGetRequest(["c", "zzz", "a"]))).Value!;
        Assert.Equal([("c", true), ("zzz", false), ("a", true)], read.Documents.Select(document => (document.DocumentId, document.Found)));
        Assert.Null(read.Documents[1].Document);
        Assert.NotNull(read.CommitGeneration);
        Assert.Equal("invalid_multi_get_request", (await scope.Server.MultiGetAsync(IndexScope.IndexName, new MultiGetRequest(["a", "b", "c", "d"]))).Failure?.Code);
        Assert.Equal("invalid_multi_get_request", (await scope.Server.MultiGetAsync(IndexScope.IndexName, new MultiGetRequest([]))).Failure?.Code);
    }

    #endregion

    #region Delete by query

    [Fact]
    public async Task DeleteByQueryDeletesExactlyTheMatchesIncludingUnrefreshedWrites()
    {
        await using IndexScope scope = await OpenAsync();
        // Written without a refresh: delete-by-query must still see it.
        var pending = await scope.Server.BulkAsync(new BulkDocumentsRequest(IndexScope.IndexName,
            [new BulkDocumentOperation(DocumentOperationKind.Index, "d", IndexScope.Json("""{"brand":"peak","price":5}"""))]));
        Assert.True(pending.IsSuccess);

        DeleteByQueryResponse deleted = (await scope.Server.DeleteByQueryAsync(IndexScope.IndexName,
            new DeleteByQueryRequest(new TermQueryDefinition("brand", "peak"), Refresh: true))).Value!;
        Assert.Equal(3, deleted.Deleted);
        Assert.True(deleted.Acknowledged);
        Assert.NotNull(deleted.WriteToken);
        Assert.Equal(["a"], await scope.IdsAsync(new MatchAllQueryDefinition()));

        DeleteByQueryResponse none = (await scope.Server.DeleteByQueryAsync(IndexScope.IndexName, new DeleteByQueryRequest(new TermQueryDefinition("brand", "peak")))).Value!;
        Assert.Equal(0, none.Deleted);
        Assert.Null(none.WriteToken);
    }

    [Fact]
    public async Task DeleteByQueryRefusesTopKQueriesAndOversizedMatchesWithoutDeleting()
    {
        await using IndexScope scope = await OpenAsync(options => options.MaximumDeleteByQueryDocuments = 2);

        Assert.Equal("delete_by_query_too_large", (await scope.Server.DeleteByQueryAsync(IndexScope.IndexName, new DeleteByQueryRequest(new MatchAllQueryDefinition()))).Failure?.Code);
        Assert.Equal("invalid_delete_request", (await scope.Server.DeleteByQueryAsync(IndexScope.IndexName,
            new DeleteByQueryRequest(new MoreLikeThisQueryDefinition("b", ["brand"])))).Failure?.Code);
        Assert.Equal("invalid_query_field", (await scope.Server.DeleteByQueryAsync(IndexScope.IndexName, new DeleteByQueryRequest(new TermQueryDefinition("nope", "x")))).Failure?.Code);
        Assert.Equal("durability_not_supported", (await scope.Server.DeleteByQueryAsync(IndexScope.IndexName,
            new DeleteByQueryRequest(new TermQueryDefinition("brand", "peak"), Durability: RequestedWriteDurability.Quorum))).Failure?.Code);
        Assert.Equal(3, (await scope.IdsAsync(new MatchAllQueryDefinition())).Length);
    }

    #endregion

    private static async Task<IndexScope> OpenAsync(Action<ServerCoreOptions>? configure = null)
    {
        IndexScope scope = await IndexScope.OpenAsync(
        [
            new IndexFieldDefinition("brand", IndexFieldType.Keyword, true, true),
            new IndexFieldDefinition("price", IndexFieldType.Double, true, true),
        ], configure);
        await scope.IndexAsync(
            ("a", """{"brand":"swift","price":60}"""),
            ("b", """{"brand":"peak","price":90}"""),
            ("c", """{"brand":"peak","price":120}"""));
        return scope;
    }
}
