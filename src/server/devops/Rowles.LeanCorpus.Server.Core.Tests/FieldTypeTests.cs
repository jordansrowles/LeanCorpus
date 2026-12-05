using System.Security.Cryptography;
using System.Text;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.Runtime;
using Rowles.LeanCorpus.Server.Core.Services;

namespace Rowles.LeanCorpus.Server.Core.Tests;

[Area(TestArea.Server)]
public sealed class FieldTypeTests
{
    #region Geo

    [Fact]
    public async Task GeoPointsAcceptThreeFormsAndMatchDistanceAndBoxQueries()
    {
        await using Scope scope = await Scope.OpenAsync([new IndexFieldDefinition("location", IndexFieldType.GeoPoint, true, true)]);
        await scope.IndexAsync(
            ("london", """{"location":{"lat":51.5074,"lon":-0.1278}}"""),
            ("paris", """{"location":[2.3522,48.8566]}"""),
            ("sydney", """{"location":"-33.8688,151.2093"}"""));

        Assert.Equal(["london"], await scope.IdsAsync(new GeoDistanceQueryDefinition("location", 51.5, -0.12, 50_000)));
        Assert.Equal(["london", "paris"], await scope.IdsAsync(new GeoDistanceQueryDefinition("location", 50.0, 1.0, 400_000)));
        Assert.Equal(["london", "paris"], await scope.IdsAsync(new GeoBoundingBoxQueryDefinition("location", Top: 60, Left: -10, Bottom: 40, Right: 10)));

        Assert.Equal("schema_validation", await scope.RejectedAsync("""{"location":{"lat":91,"lon":0}}"""));
        Assert.Equal("schema_validation", await scope.RejectedAsync("""{"location":"north"}"""));
        Assert.Equal("invalid_query", await scope.FailureAsync(new GeoDistanceQueryDefinition("location", 0, 0, -1)));
        Assert.Equal("invalid_query", await scope.FailureAsync(new GeoBoundingBoxQueryDefinition("location", Top: 10, Left: 0, Bottom: 20, Right: 5)));
    }

    [Fact]
    public async Task GeoShapesMatchByRelationWithinThePointBudget()
    {
        await using Scope scope = await Scope.OpenAsync(
            [new IndexFieldDefinition("area", IndexFieldType.GeoShape, true, true)],
            options => options.MaximumGeoShapePoints = 12);
        await scope.IndexAsync(
            ("square", """{"area":{"type":"Polygon","coordinates":[[[0,0],[2,0],[2,2],[0,2],[0,0]]]}}"""),
            ("far-point", """{"area":{"type":"Point","coordinates":[50,50]}}"""),
            ("road", """{"area":{"type":"LineString","coordinates":[[1,1],[5,5]]}}"""));

        const string box = """{"type":"Envelope","coordinates":[[-1,3],[3,-1]]}""";
        Assert.Equal(["road", "square"], await scope.IdsAsync(new GeoShapeQueryDefinition("area", Json(box))));
        Assert.Equal(["square"], await scope.IdsAsync(new GeoShapeQueryDefinition("area", Json(box), GeoShapeRelation.Within)));
        Assert.Equal(["far-point"], await scope.IdsAsync(new GeoShapeQueryDefinition("area", Json(box), GeoShapeRelation.Disjoint)));
        Assert.Equal(["square"], await scope.IdsAsync(new GeoShapeQueryDefinition("area", Json("""{"type":"Point","coordinates":[0.5,0.5]}"""))));

        Assert.Equal("schema_validation", await scope.RejectedAsync("""{"area":{"type":"Polygon","coordinates":[[[0,0],[1,0]]]}}"""));
        Assert.Equal("schema_validation", await scope.RejectedAsync("""{"area":{"type":"Blob","coordinates":[]}}"""));
        string tooManyPoints = "[" + string.Join(",", Enumerable.Range(0, 13).Select(i => $"[{i},0]")) + "]";
        string longLine = "{\"type\":\"LineString\",\"coordinates\":" + tooManyPoints + "}";
        Assert.Equal("schema_validation", await scope.RejectedAsync("{\"area\":" + longLine + "}"));
        Assert.Equal("query_too_complex", await scope.FailureAsync(new GeoShapeQueryDefinition("area", Json(longLine))));
        Assert.Equal("invalid_query_field", await scope.FailureAsync(new GeoDistanceQueryDefinition("area", 0, 0, 10)));
    }

    #endregion

    #region IP and dates

    [Fact]
    public async Task IpAddressesSupportTermsAndRanges()
    {
        await using Scope scope = await Scope.OpenAsync([new IndexFieldDefinition("client", IndexFieldType.Ip, true, true)]);
        await scope.IndexAsync(
            ("a", """{"client":"10.0.0.1"}"""),
            ("b", """{"client":"10.0.0.200"}"""),
            ("c", """{"client":"192.168.1.5"}"""),
            ("d", """{"client":"2001:db8::1"}"""));

        Assert.Equal(["a", "d"], await scope.IdsAsync(new TermsQueryDefinition("client", ["10.0.0.1", "2001:db8::1"])));
        Assert.Equal(["a", "b"], await scope.IdsAsync(new RangeQueryDefinition("client", "10.0.0.0", "10.0.0.255")));
        Assert.Equal(["a"], await scope.IdsAsync(new RangeQueryDefinition("client", To: "10.0.0.200", IncludeTo: false)));
        Assert.Equal(["d"], await scope.IdsAsync(new RangeQueryDefinition("client", From: "2001:db8::")));

        Assert.Equal("schema_validation", await scope.RejectedAsync("""{"client":"10.0.0.300"}"""));
        Assert.Equal("invalid_range", await scope.FailureAsync(new RangeQueryDefinition("client", "10.0.0.1", "2001:db8::1")));
        Assert.Equal("invalid_range", await scope.FailureAsync(new TermsQueryDefinition("client", ["not an address"])));
        Assert.Equal("invalid_query_field", await scope.FailureAsync(new TermQueryDefinition("client", "10.0.0.1")));
    }

    [Fact]
    public async Task DateFormatsAndResolutionApplyToDocumentsAndBounds()
    {
        await using Scope scope = await Scope.OpenAsync(
        [
            new IndexFieldDefinition("seen", IndexFieldType.DateTime, true, true, DateFormat: "epoch_seconds"),
            new IndexFieldDefinition("day", IndexFieldType.DateTime, true, true, DateFormat: "dd/MM/yyyy HH:mm", DateResolution: DateResolution.Days),
        ]);
        await scope.IndexAsync(
            ("morning", """{"seen":1700000000,"day":"14/11/2023 08:15"}"""),
            ("evening", """{"seen":1700050000,"day":"14/11/2023 22:40"}"""),
            ("next", """{"seen":1700100000,"day":"15/11/2023 00:05"}"""));

        Assert.Equal(["evening", "morning"], await scope.IdsAsync(new RangeQueryDefinition("seen", "1700000000", "1700050000")));
        Assert.Equal(["evening", "morning"], await scope.IdsAsync(new TermsQueryDefinition("day", ["14/11/2023 12:00"])));
        Assert.Equal(["next"], await scope.IdsAsync(new RangeQueryDefinition("day", From: "14/11/2023 23:59", IncludeFrom: false)));

        Assert.Equal("schema_validation", await scope.RejectedAsync("""{"seen":"2023-11-14T00:00:00Z"}"""));
        Assert.Equal("schema_validation", await scope.RejectedAsync("""{"day":"2023-11-14"}"""));
        Assert.Equal("invalid_range", await scope.FailureAsync(new RangeQueryDefinition("day", "yesterday")));
    }

    #endregion

    #region Keyword settings and similarity

    [Fact]
    public async Task KeywordNormalisersApplyToValuesQueriesAndFacets()
    {
        await using Scope scope = await Scope.OpenAsync(
        [
            new IndexFieldDefinition("city", IndexFieldType.Keyword, true, true, Normaliser: "lowercase_accent_folding"),
            new IndexFieldDefinition("code", IndexFieldType.Keyword, true, true, Normaliser: "upper"),
        ], analysis: new Dictionary<string, AnalysisDefinition> { ["upper"] = new("keyword", [], ["lowercase", "reverse"]) });
        await scope.IndexAsync(
            ("a", """{"city":"Café Montréal","code":"AbC"}"""),
            ("b", """{"city":"CAFE MONTREAL","code":"abc"}"""),
            ("c", """{"city":"Zürich","code":"xyz"}"""));

        Assert.Equal(["a", "b"], await scope.IdsAsync(new TermQueryDefinition("city", "café montreal")));
        Assert.Equal(["a", "b"], await scope.IdsAsync(new MatchQueryDefinition("city", "CAFE MONTRÉAL")));
        Assert.Equal(["c"], await scope.IdsAsync(new TermsQueryDefinition("city", ["ZURICH"])));
        Assert.Equal(["a", "b"], await scope.IdsAsync(new PrefixQueryDefinition("city", "CAF")));
        Assert.Equal(["a", "b"], await scope.IdsAsync(new TermQueryDefinition("code", "ABC")));

        SearchResponse faceted = await scope.SearchAsync(new SearchRequest(new MatchAllQueryDefinition(), Facets: [new FacetDefinition("cities", "city", FacetKind.Terms, 10)]));
        FacetBucket top = Assert.Single(faceted.Facets!).Buckets[0];
        Assert.Equal(("cafe montreal", 2L), (top.Key, top.Count));
    }

    [Fact]
    public async Task FieldsWithoutDocValuesCannotBeSortedOrFaceted()
    {
        await using Scope scope = await Scope.OpenAsync(
        [
            new IndexFieldDefinition("tag", IndexFieldType.Keyword, true, true, DocValues: false),
            new IndexFieldDefinition("rank", IndexFieldType.Int64, true, true, DocValues: false),
        ]);
        await scope.IndexAsync(("a", """{"tag":"x","rank":1}"""), ("b", """{"tag":"y","rank":2}"""));

        Assert.Equal(["a"], await scope.IdsAsync(new TermQueryDefinition("tag", "x")));
        Assert.Equal(["b"], await scope.IdsAsync(new RangeQueryDefinition("rank", "2")));
        Assert.Equal("invalid_sort", (await scope.Server.SearchAsync("fields", new SearchRequest(new MatchAllQueryDefinition(), Sort: [new SortDefinition("rank")]))).Failure?.Code);
        Assert.Equal("invalid_facet_field", (await scope.Server.SearchAsync("fields", new SearchRequest(new MatchAllQueryDefinition(), Facets: [new FacetDefinition("tags", "tag", FacetKind.Terms)]))).Failure?.Code);

        IndexSchemaResponse schema = (await scope.Server.GetSchemaAsync("fields")).Value!;
        Assert.False(schema.Capabilities!["tag"].Sortable);
        Assert.False(schema.Capabilities["rank"].Aggregatable);
        Assert.True(schema.Capabilities["tag"].Searchable);
    }

    [Fact]
    public async Task PerFieldSimilarityChangesScoringOnlyForThatField()
    {
        await using Scope scope = await Scope.OpenAsync(
        [
            new IndexFieldDefinition("plain", IndexFieldType.Text, true, true),
            new IndexFieldDefinition("tuned", IndexFieldType.Text, true, true, Similarity: "lm_dirichlet"),
        ]);
        await scope.IndexAsync(
            ("a", """{"plain":"search engine search","tuned":"search engine search"}"""),
            ("b", """{"plain":"search","tuned":"search"}"""),
            ("c", """{"plain":"other words entirely","tuned":"other words entirely"}"""));

        float plain = (await scope.SearchAsync(new SearchRequest(new TermQueryDefinition("plain", "search")))).Hits[0].Score;
        float tuned = (await scope.SearchAsync(new SearchRequest(new TermQueryDefinition("tuned", "search")))).Hits[0].Score;
        Assert.NotEqual(plain, tuned);
        Assert.Equal(["a", "b"], await scope.IdsAsync(new TermQueryDefinition("tuned", "search")));
    }

    #endregion

    #region Schema rules

    public static TheoryData<IndexFieldDefinition> InvalidFields => new()
    {
        new IndexFieldDefinition("f", IndexFieldType.Text, true, true, Normaliser: "lowercase"),
        new IndexFieldDefinition("f", IndexFieldType.Keyword, true, true, Normaliser: "missing"),
        new IndexFieldDefinition("f", IndexFieldType.Keyword, true, true, Normaliser: "words"),
        new IndexFieldDefinition("f", IndexFieldType.Int64, true, true, DateFormat: "epoch_millis"),
        new IndexFieldDefinition("f", IndexFieldType.Keyword, true, true, DateResolution: DateResolution.Days),
        new IndexFieldDefinition("f", IndexFieldType.DateTime, true, true, DateFormat: "%"),
        new IndexFieldDefinition("f", IndexFieldType.Text, true, true, DocValues: true),
        new IndexFieldDefinition("f", IndexFieldType.GeoPoint, true, true, DocValues: false),
        new IndexFieldDefinition("f", IndexFieldType.Keyword, false, true, DocValues: true),
        new IndexFieldDefinition("f", IndexFieldType.Text, true, true, Similarity: "unknown"),
        new IndexFieldDefinition("f", IndexFieldType.Keyword, true, true, Similarity: "bm25l"),
        new IndexFieldDefinition("f", IndexFieldType.GeoPoint, true, true, MultiValued: true),
        new IndexFieldDefinition("f", IndexFieldType.Ip, true, true, Analyser: "standard"),
    };

    [Theory]
    [MemberData(nameof(InvalidFields), DisableDiscoveryEnumeration = true)]
    public async Task InvalidFieldSettingsAreRejected(IndexFieldDefinition field)
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-fields-");
        try
        {
            using LocalServerCore server = await LocalServerCore.OpenAsync(new ServerCoreOptions { DataRoot = root });
            CreateIndexRequest request = new(
                "invalid",
                new IndexSchema([field], new Dictionary<string, AnalysisDefinition> { ["words"] = new("standard", [], ["lowercase"]) }),
                new IndexTopologySettings(1, 0),
                new MutableIndexSettings(null, null, null, null));
            Assert.Equal("invalid_schema", (await server.CreateAsync(request)).Failure?.Code);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SchemaHashIsUnchangedForSchemasThatUseNoNewSettings()
    {
        IndexSchema schema = new(
        [
            new IndexFieldDefinition("title", IndexFieldType.Text, true, true, Analyser: "en"),
            new IndexFieldDefinition("year", IndexFieldType.Int64, true, false),
        ], new Dictionary<string, AnalysisDefinition>());
        IndexTopologySettings topology = new(1, 0);

        // The hash as computed before optional field settings existed.
        StringBuilder text = new();
        foreach (IndexFieldDefinition field in schema.Fields.OrderBy(field => field.Name, StringComparer.Ordinal))
            text.Append(field.Name).Append('\0').Append(field.Type).Append('\0').Append(field.Indexed).Append('\0').Append(field.Stored).Append('\0').Append(field.MultiValued).Append('\0').Append(field.Analyser).Append('\0').Append(field.VectorDimensions).Append('\n');
        text.Append(topology.ShardCount).Append('\0').Append(topology.ReplicaCount);
        string expected = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();

        Assert.Equal(expected, SchemaHash.Compute(schema, topology));
        Assert.NotEqual(expected, SchemaHash.Compute(schema with { Fields = [schema.Fields[0] with { Similarity = "bm25l" }, schema.Fields[1]] }, topology));
    }

    [Fact]
    public async Task CapabilitiesDescribeTypesAnalysisAndBudgets()
    {
        await using Scope scope = await Scope.OpenAsync([new IndexFieldDefinition("title", IndexFieldType.Text, true, true)]);
        ServerCapabilities capabilities = (await scope.Server.GetCapabilitiesAsync()).Value!;

        Assert.Contains(IndexFieldType.GeoShape, capabilities.FieldTypes);
        Assert.Contains(QueryKind.GeoDistance, capabilities.QueryKinds);
        Assert.Contains("lowercase", capabilities.Normalisers);
        Assert.Contains("bm25l", capabilities.Similarities);
        Assert.Contains("keyword", capabilities.Tokenisers);
        Assert.Contains("epoch_seconds", capabilities.DateFormats);
        Assert.Equal(100, capabilities.Limits[nameof(ServerCoreOptions.MaximumSearchResults)]);
    }

    #endregion

    #region Schema compatibility

    [Fact]
    public async Task CompatibleSchemaChangesApplyInPlaceAndSurviveARestart()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-fields-");
        try
        {
            IndexSchema extended;
            await using (Scope scope = await Scope.OpenAsync([new IndexFieldDefinition("title", IndexFieldType.Text, true, true)], root: root, deleteRoot: false))
            {
                await scope.IndexAsync(("a", """{"title":"first"}"""));
                IndexSchema current = (await scope.Server.GetSchemaAsync("fields")).Value!.Schema;
                extended = current with
                {
                    Fields = [current.Fields[0] with { Similarity = "bm25l" }, new IndexFieldDefinition("year", IndexFieldType.Int64, true, true)],
                };

                SchemaCompatibilityResponse check = (await scope.Server.CheckSchemaAsync(new UpdateIndexSchemaRequest("fields", extended))).Value!;
                Assert.True(check.Compatible);
                Assert.False(check.Applied);
                Assert.Contains(check.Changes, change => change is { Kind: SchemaChangeKind.FieldChanged, Name: "title", RequiresReindex: false });
                Assert.Contains(check.Changes, change => change is { Kind: SchemaChangeKind.FieldAdded, Name: "year", RequiresReindex: false });

                Assert.Equal("confirmation_required", (await scope.Server.UpdateSchemaAsync(new UpdateIndexSchemaRequest("fields", extended))).Failure?.Code);
                SchemaCompatibilityResponse applied = (await scope.Server.UpdateSchemaAsync(new UpdateIndexSchemaRequest("fields", extended, ConfirmationTokens.Create("update-schema", "fields")))).Value!;
                Assert.True(applied.Applied);

                await scope.IndexAsync(("b", """{"title":"second","year":2026}"""));
                Assert.Equal(["a", "b"], await scope.IdsAsync(new MatchAllQueryDefinition()));
                Assert.Equal(["b"], await scope.IdsAsync(new RangeQueryDefinition("year", "2000")));
            }

            await using (Scope reopened = await Scope.AttachAsync(root))
            {
                IndexSchemaResponse schema = (await reopened.Server.GetSchemaAsync("fields")).Value!;
                Assert.Equal(extended.Fields, schema.Schema.Fields);
                Assert.Equal(SchemaHash.Compute(extended, new IndexTopologySettings(1, 0)), schema.SchemaHash);
                Assert.Equal(["b"], await reopened.IdsAsync(new RangeQueryDefinition("year", "2000")));
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SchemaChangesThatNeedAReindexAreReportedAndRefused()
    {
        await using Scope scope = await Scope.OpenAsync(
            [new IndexFieldDefinition("title", IndexFieldType.Text, true, true, Analyser: "folded"), new IndexFieldDefinition("code", IndexFieldType.Keyword, true, true)],
            analysis: new Dictionary<string, AnalysisDefinition> { ["folded"] = new("standard", [], ["lowercase"]), ["spare"] = new("whitespace", [], []) });
        IndexSchema current = (await scope.Server.GetSchemaAsync("fields")).Value!.Schema;

        IndexSchema changed = new(
            [current.Fields[0], current.Fields[1] with { Type = IndexFieldType.Text }],
            new Dictionary<string, AnalysisDefinition> { ["folded"] = new("standard", [], ["lowercase", "accent_folding"]), ["spare"] = new("whitespace", [], ["lowercase"]) });
        SchemaCompatibilityResponse check = (await scope.Server.CheckSchemaAsync(new UpdateIndexSchemaRequest("fields", changed))).Value!;
        Assert.False(check.Compatible);
        Assert.Contains(check.Changes, change => change is { Kind: SchemaChangeKind.FieldChanged, Name: "code", RequiresReindex: true });
        Assert.Contains(check.Changes, change => change is { Kind: SchemaChangeKind.AnalysisChanged, Name: "folded", RequiresReindex: true });
        Assert.Contains(check.Changes, change => change is { Kind: SchemaChangeKind.AnalysisChanged, Name: "spare", RequiresReindex: false });

        IndexSchema removed = current with { Fields = [current.Fields[0]] };
        Assert.Contains((await scope.Server.CheckSchemaAsync(new UpdateIndexSchemaRequest("fields", removed))).Value!.Changes,
            change => change is { Kind: SchemaChangeKind.FieldRemoved, RequiresReindex: true });

        string token = ConfirmationTokens.Create("update-schema", "fields");
        Assert.Equal("schema_incompatible", (await scope.Server.UpdateSchemaAsync(new UpdateIndexSchemaRequest("fields", changed, token))).Failure?.Code);
        Assert.Equal("invalid_schema", (await scope.Server.CheckSchemaAsync(new UpdateIndexSchemaRequest("fields", current with { Fields = [current.Fields[0] with { Similarity = "nope" }] }))).Failure?.Code);
        Assert.Equal(current.Fields, (await scope.Server.GetSchemaAsync("fields")).Value!.Schema.Fields);
    }

    #endregion

    #region Helpers

    private static JsonElement Json(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private sealed class Scope : IAsyncDisposable
    {
        private readonly string _root;
        private readonly bool _deleteRoot;

        private Scope(string root, LocalServerCore server, bool deleteRoot)
        {
            _root = root;
            Server = server;
            _deleteRoot = deleteRoot;
        }

        internal LocalServerCore Server { get; }

        internal static async Task<Scope> OpenAsync(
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
            Scope scope = new(root, server, deleteRoot);
            var created = await server.CreateAsync(new CreateIndexRequest(
                "fields",
                new IndexSchema(fields, analysis ?? new Dictionary<string, AnalysisDefinition>()),
                new IndexTopologySettings(1, 0),
                new MutableIndexSettings(null, null, null, null)));
            Assert.True(created.IsSuccess, created.Failure?.Message);
            return scope;
        }

        internal static async Task<Scope> AttachAsync(string root) =>
            new(root, await LocalServerCore.OpenAsync(new ServerCoreOptions { DataRoot = root, MaximumSearchResults = 100 }), deleteRoot: false);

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
            var result = await Server.SearchAsync("fields", request with { Size = 10 });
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

    #endregion
}
