using System.Text.Json;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Serialisation;
using Rowles.LeanCorpus.Server.Core.Services;

namespace Rowles.LeanCorpus.Server.Core.Tests;

[Area(TestArea.Server)]
public sealed class AliasTests
{
    private static readonly IndexFieldDefinition[] Fields = [new IndexFieldDefinition("brand", IndexFieldType.Keyword, true, true)];

    #region Resolution and swap

    [Fact]
    public async Task AnAliasResolvesForReadsAndWritesAndSwapsAtomically()
    {
        await using IndexScope scope = await IndexScope.OpenAsync(Fields);
        await scope.IndexAsync(("a", """{"brand":"swift"}"""));
        await CreateAsync(scope.Server, "fields-next");

        AliasesResponse added = Assert.IsType<AliasesResponse>((await scope.Server.UpdateAliasesAsync(new UpdateAliasesRequest([Add("live", IndexScope.IndexName)]))).Value);
        Assert.Equal(new IndexAlias("live", IndexScope.IndexName), Assert.Single(added.Aliases));
        Assert.Equal(1, await CountAsync(scope.Server, "live"));
        Assert.True((await scope.Server.GetAsync("live", "a")).IsSuccess);

        var written = await scope.Server.BulkAsync(new BulkDocumentsRequest("live", [new BulkDocumentOperation(DocumentOperationKind.Index, "b", IndexScope.Json("""{"brand":"peak"}"""))], Refresh: true));
        Assert.True(written.IsSuccess, written.Failure?.Message);
        Assert.Equal(2, await CountAsync(scope.Server, IndexScope.IndexName));

        AliasesResponse swapped = (await scope.Server.UpdateAliasesAsync(new UpdateAliasesRequest([Remove("live", IndexScope.IndexName), Add("live", "fields-next")]))).Value!;
        Assert.Equal("fields-next", Assert.Single(swapped.Aliases).IndexName);
        Assert.Equal(0, await CountAsync(scope.Server, "live"));
        Assert.Equal(new IndexAlias("live", "fields-next"), Assert.Single((await scope.Server.ListAliasesAsync()).Value!.Aliases));
    }

    [Fact]
    public async Task InvalidActionsChangeNothing()
    {
        await using IndexScope scope = await IndexScope.OpenAsync(Fields);
        await CreateAsync(scope.Server, "other");
        Assert.True((await scope.Server.UpdateAliasesAsync(new UpdateAliasesRequest([Add("live", IndexScope.IndexName)]))).IsSuccess);

        // The first action is valid; the second fails, so neither applies.
        Assert.Equal("index_not_found", (await scope.Server.UpdateAliasesAsync(new UpdateAliasesRequest([Add("staging", "other"), Add("broken", "missing")]))).Failure?.Code);
        Assert.Equal("alias_conflict", (await scope.Server.UpdateAliasesAsync(new UpdateAliasesRequest([Add("live", "other")]))).Failure?.Code);
        Assert.Equal("alias_conflict", (await scope.Server.UpdateAliasesAsync(new UpdateAliasesRequest([Add("other", IndexScope.IndexName)]))).Failure?.Code);
        Assert.Equal("alias_not_found", (await scope.Server.UpdateAliasesAsync(new UpdateAliasesRequest([Remove("live", "other")]))).Failure?.Code);
        Assert.Equal("index_not_found", (await scope.Server.UpdateAliasesAsync(new UpdateAliasesRequest([Add("chained", "live")]))).Failure?.Code);
        Assert.Equal("invalid_alias", (await scope.Server.UpdateAliasesAsync(new UpdateAliasesRequest([Add("bad name", "other")]))).Failure?.Code);
        Assert.Equal("invalid_alias_request", (await scope.Server.UpdateAliasesAsync(new UpdateAliasesRequest([]))).Failure?.Code);
        Assert.Equal(new IndexAlias("live", IndexScope.IndexName), Assert.Single((await scope.Server.ListAliasesAsync()).Value!.Aliases));

        Assert.Equal("index_exists", (await scope.Server.CreateAsync(new CreateIndexRequest("live", Schema(), new IndexTopologySettings(1, 0), new MutableIndexSettings(null, null, null, null)))).Failure?.Code);
        Assert.Equal("invalid_index_name", (await scope.Server.DeleteAsync(new DeleteIndexRequest("live", ConfirmationTokens.Create("delete-index", "live")))).Failure?.Code);
    }

    #endregion

    #region Lifetime

    [Fact]
    public async Task DeletingAnIndexRemovesItsAliasesAndAliasesSurviveARestart()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-aliases-");
        try
        {
            await using (IndexScope scope = await IndexScope.OpenAsync(Fields, root: root, deleteRoot: false))
            {
                await scope.IndexAsync(("a", """{"brand":"swift"}"""));
                await CreateAsync(scope.Server, "doomed");
                Assert.True((await scope.Server.UpdateAliasesAsync(new UpdateAliasesRequest([Add("live", IndexScope.IndexName), Add("old", "doomed")]))).IsSuccess);
                Assert.True((await scope.Server.DeleteAsync(new DeleteIndexRequest("doomed", ConfirmationTokens.Create("delete-index", "doomed")))).IsSuccess);
                Assert.Equal("live", Assert.Single((await scope.Server.ListAliasesAsync()).Value!.Aliases).Alias);
                Assert.Equal("index_not_found", (await scope.Server.CountAsync("old", new CountRequest(new MatchAllQueryDefinition()))).Failure?.Code);
            }

            await using IndexScope reopened = await IndexScope.AttachAsync(root);
            Assert.Equal(new IndexAlias("live", IndexScope.IndexName), Assert.Single((await reopened.Server.ListAliasesAsync()).Value!.Aliases));
            Assert.Equal(1, await CountAsync(reopened.Server, "live"));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReindexCanSwapAnAliasToTheDestination()
    {
        await using IndexScope scope = await IndexScope.OpenAsync(Fields);
        await scope.IndexAsync(("a", """{"brand":"swift"}"""), ("b", """{"brand":"peak"}"""));
        await CreateAsync(scope.Server, "fields-v2");
        Assert.True((await scope.Server.UpdateAliasesAsync(new UpdateAliasesRequest([Add("live", IndexScope.IndexName)]))).IsSuccess);

        var started = await scope.Server.StartReindexAsync(new StartReindexRequest("live", "fields-v2", SwapAlias: "live"));
        Assert.True(started.IsSuccess, started.Failure?.Message);
        OperationStatus final = await WaitAsync(scope.Server, started.Value!.OperationId);
        Assert.True(final.State == OperationState.Succeeded, final.Failure?.Message);
        Assert.Equal("live", final.Result!.Value.Deserialize(ServerJsonSerialiserContext.Default.ReindexResult)!.SwappedAlias);
        Assert.Equal("completed", final.Progress?.Stage);
        Assert.Equal("fields-v2", Assert.Single((await scope.Server.ListAliasesAsync()).Value!.Aliases).IndexName);
        Assert.Equal(2, await CountAsync(scope.Server, "live"));

        Assert.Equal("invalid_alias", (await scope.Server.StartReindexAsync(new StartReindexRequest(IndexScope.IndexName, "fields-v2", SwapAlias: IndexScope.IndexName))).Failure?.Code);
    }

    #endregion

    private static AliasAction Add(string alias, string index) => new(AliasActionKind.Add, alias, index);

    private static AliasAction Remove(string alias, string index) => new(AliasActionKind.Remove, alias, index);

    private static IndexSchema Schema() => new(Fields, new Dictionary<string, AnalysisDefinition>());

    private static async Task CreateAsync(LocalServerCore server, string name)
    {
        var created = await server.CreateAsync(new CreateIndexRequest(name, Schema(), new IndexTopologySettings(1, 0), new MutableIndexSettings(null, null, null, null)));
        Assert.True(created.IsSuccess, created.Failure?.Message);
    }

    private static async Task<long> CountAsync(LocalServerCore server, string name)
    {
        var counted = await server.CountAsync(name, new CountRequest(new MatchAllQueryDefinition()));
        Assert.True(counted.IsSuccess, counted.Failure?.Message);
        return counted.Value!.Count;
    }

    private static async Task<OperationStatus> WaitAsync(LocalServerCore server, string operationId)
    {
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
        OperationStatus? last = null;
        await foreach (OperationStatus status in (await server.WatchOperationAsync(operationId, timeout.Token)).Value!.WithCancellation(timeout.Token))
            last = status;
        return last!;
    }
}
