using Microsoft.Extensions.Logging.Abstractions;
using OrchardCore.Indexing.Models;
using Rowles.LeanCorpus.OrchardCore.Search.Indexing;
using Rowles.LeanCorpus.OrchardCore.Search.Search;
using Rowles.LeanCorpus.OrchardCore.Search.Storage;
using Rowles.LeanCorpus.Search.Scoring;

namespace Rowles.LeanCorpus.OrchardCore.Search.Tests;

internal sealed class ProviderFixture : IAsyncDisposable
{
    private readonly string _root;
    private readonly bool _ownsRoot;
    private LeanCorpusIndexHandleCache _handles;

    public SwitchableFailureInjector Failures { get; } = new();
    internal object RootHostContext { get; }
    public LeanCorpusIndexPathResolver Paths { get; }
    public LeanCorpusSchemaStore Schemas { get; }
    public LeanCorpusDocumentMapper Mapper { get; }
    public LeanCorpusIndexNameProvider Names { get; }
    internal LeanCorpusIndexHandleCache Handles => _handles;
    public LeanCorpusIndexManager Indexes { get; private set; }
    public LeanCorpusDocumentIndexManager Documents { get; private set; }
    public LeanCorpusSearchService Search { get; private set; }
    public IndexProfile Profile { get; } = new();

    /// <summary>A tenant with its own folder and host, or a second tenant beside another one.</summary>
    public ProviderFixture(ProviderFixture? beside = null)
    {
        string tenant = beside is null ? "Default" : "Second";
        _ownsRoot = beside is null;
        _root = beside?._root ?? Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("server-tests"), "leancorpus-orchard-tests", Guid.NewGuid().ToString("N"));
        RootHostContext = beside?.RootHostContext ?? new object();
        Names = new LeanCorpusIndexNameProvider(tenant);
        Directory.CreateDirectory(_root);
        Paths = new LeanCorpusIndexPathResolver(_root, tenant);
        _handles = new LeanCorpusIndexHandleCache(Paths, lifetime: null, manualRootLifetimeContext: RootHostContext);
        Schemas = new LeanCorpusSchemaStore(Failures);
        Mapper = new LeanCorpusDocumentMapper(NullLogger<LeanCorpusDocumentMapper>.Instance);
        Indexes = new LeanCorpusIndexManager(Paths, _handles, Schemas, Failures, NullLogger<LeanCorpusIndexManager>.Instance);
        Documents = new LeanCorpusDocumentIndexManager(Paths, _handles, Schemas, Mapper, Failures,
            NullLogger<LeanCorpusDocumentIndexManager>.Instance);
        Search = new LeanCorpusSearchService(Paths, _handles, Schemas, new LeanCorpusSearchCompiler(),
            NullLogger<LeanCorpusSearchService>.Instance);
        Profile.IndexFullName = Names.GetFullIndexName("Search");
    }

    public async ValueTask DisposeAsync()
    {
        await _handles.DisposeAsync();
        if (!_ownsRoot)
            return;
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public async Task RestartAsync()
    {
        await _handles.DisposeAsync();
        _handles = new LeanCorpusIndexHandleCache(Paths, lifetime: null, manualRootLifetimeContext: RootHostContext);
        Failures.Point = null;
        Indexes = new LeanCorpusIndexManager(Paths, _handles, Schemas, Failures, NullLogger<LeanCorpusIndexManager>.Instance);
        Documents = new LeanCorpusDocumentIndexManager(Paths, _handles, Schemas, Mapper, Failures,
            NullLogger<LeanCorpusDocumentIndexManager>.Instance);
        Search = new LeanCorpusSearchService(Paths, _handles, Schemas, new LeanCorpusSearchCompiler(),
            NullLogger<LeanCorpusSearchService>.Instance);
    }

    public async Task<string[]> SearchCompiledAsync(Rowles.LeanCorpus.Search.Query query, int topN, bool byDocumentId = false)
    {
        LeanCorpusIndexPaths paths = Paths.Resolve(Profile.IndexFullName);
        LeanCorpusSchemaManifest schema = await Schemas.ReadAsync(paths.SchemaPath);
        return await _handles.WithSearcherAsync(paths, searcher =>
        {
            var hits = byDocumentId
                ? searcher.Search(query, topN, SortField.Score, SortField.String(LeanCorpusDocumentMapper.DocumentIdField))
                : searcher.Search(query, topN);
            return hits.ScoreDocs.Select(hit =>
            {
                var stored = searcher.GetStoredFields(hit.DocId);
                return stored.TryGetValue(LeanCorpusDocumentMapper.ContentItemIdField, out var ids)
                    ? ids.FirstOrDefault() ?? string.Empty
                    : string.Empty;
            }).Where(id => id.Length > 0).ToArray();
        }, schema);
    }
}

internal sealed class SwitchableFailureInjector : ILeanCorpusFailureInjector
{
    public LeanCorpusFailurePoint? Point { get; set; }

    /// <summary>Gets or sets an action run at every point, before any failure.</summary>
    public Action<LeanCorpusFailurePoint>? Reached { get; set; }

    public void Check(LeanCorpusFailurePoint point)
    {
        Reached?.Invoke(point);
        if (Point == point)
        {
            Point = null;
            throw new IOException($"Injected failure at {point}.");
        }
    }
}
