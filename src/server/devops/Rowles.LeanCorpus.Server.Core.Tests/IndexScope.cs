using System.Text.Json;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.Services;

namespace Rowles.LeanCorpus.Server.Core.Tests;

/// <summary>A server with one index named "fields" in a temporary data root, plus write and search helpers.</summary>
internal sealed class IndexScope : IAsyncDisposable
{
    internal const string IndexName = "fields";

    internal static JsonElement Json(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private readonly string _root;
    private readonly bool _deleteRoot;

    private IndexScope(string root, LocalServerCore server, bool deleteRoot)
    {
        _root = root;
        Server = server;
        _deleteRoot = deleteRoot;
    }

    internal LocalServerCore Server { get; }

    internal string Root => _root;

    internal static async Task<IndexScope> OpenAsync(
        IReadOnlyList<IndexFieldDefinition> fields,
        Action<ServerCoreOptions>? configure = null,
        IReadOnlyDictionary<string, AnalysisDefinition>? analysis = null,
        string? root = null,
        bool deleteRoot = true)
    {
        root ??= RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-fields-");
        ServerCoreOptions options = new() { DataRoot = root, MaximumSearchResults = 100 };
        configure?.Invoke(options);
        LocalServerCore server = await LocalServerCore.OpenAsync(options);
        IndexScope scope = new(root, server, deleteRoot);
        var created = await server.CreateAsync(new CreateIndexRequest(
            "fields",
            new IndexSchema(fields, analysis ?? new Dictionary<string, AnalysisDefinition>()),
            new IndexTopologySettings(1, 0),
            new MutableIndexSettings(null, null, null, null)));
        Assert.True(created.IsSuccess, created.Failure?.Message);
        return scope;
    }

    internal static async Task<IndexScope> AttachAsync(string root, Action<ServerCoreOptions>? configure = null)
    {
        ServerCoreOptions options = new() { DataRoot = root, MaximumSearchResults = 100 };
        configure?.Invoke(options);
        return new(root, await LocalServerCore.OpenAsync(options), deleteRoot: false);
    }

    internal async Task IndexAsync(params (string Id, string Json)[] documents)
    {
        List<BulkDocumentOperation> operations = [];
        foreach ((string id, string json) in documents)
            operations.Add(new BulkDocumentOperation(DocumentOperationKind.Index, id, Json(json)));
        var written = await Server.BulkAsync(new BulkDocumentsRequest("fields", operations, Refresh: true));
        Assert.True(written.IsSuccess, written.Failure?.Message);
        Assert.All(written.Value!.Items, item => Assert.True(item.Accepted, item.Failure?.Code + ": " + item.Failure?.Message));
    }

    internal async Task<string?> RejectedAsync(string json)
    {
        var written = await Server.BulkAsync(new BulkDocumentsRequest("fields", [new BulkDocumentOperation(DocumentOperationKind.Index, "rejected", Json(json))], Refresh: true));
        Assert.True(written.IsSuccess, written.Failure?.Message);
        BulkDocumentResult item = Assert.Single(written.Value!.Items);
        Assert.False(item.Accepted, "Expected the document to be rejected.");
        return item.Failure?.Code;
    }

    internal async Task<SearchResponse> SearchAsync(SearchRequest request)
    {
        var result = await Server.SearchAsync(IndexName, request);
        Assert.True(result.IsSuccess, result.Failure?.Code + ": " + result.Failure?.Message);
        return result.Value!;
    }

    internal async Task<string[]> IdsAsync(QueryDefinition query) =>
        (await SearchAsync(new SearchRequest(query))).Hits.Select(hit => hit.DocumentId).Order(StringComparer.Ordinal).ToArray();

    internal async Task<string?> FailureAsync(QueryDefinition query)
    {
        var result = await Server.SearchAsync("fields", new SearchRequest(query, Size: 10));
        Assert.False(result.IsSuccess, "Expected a failure.");
        return result.Failure!.Code;
    }

    public ValueTask DisposeAsync()
    {
        Server.Dispose();
        if (_deleteRoot && Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
        return ValueTask.CompletedTask;
    }
}
