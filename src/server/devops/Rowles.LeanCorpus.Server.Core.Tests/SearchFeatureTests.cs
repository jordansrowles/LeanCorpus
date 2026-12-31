using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using Rowles.LeanCorpus.Server.Core.Configuration;

namespace Rowles.LeanCorpus.Server.Core.Tests;

[Area(TestArea.Server)]
public sealed class SearchFeatureTests
{
    private static readonly IndexFieldDefinition[] CatalogueFields =
    [
        new("title", IndexFieldType.Text, true, true),
        new("body", IndexFieldType.Text, true, true),
        new("notes", IndexFieldType.Text, true, false),
        new("category", IndexFieldType.Keyword, true, true),
        new("price", IndexFieldType.Double, true, true),
        new("year", IndexFieldType.Int64, true, true),
        new("published", IndexFieldType.DateTime, true, true),
        new("location", IndexFieldType.GeoPoint, true, true),
    ];

    #region Facets

    [Fact]
    public async Task RangeAndDateHistogramFacetsCountEveryMatch()
    {
        await using IndexScope scope = await OpenCatalogueAsync();

        SearchResponse ranged = await scope.SearchAsync(new SearchRequest(new MatchAllQueryDefinition(), Facets:
        [
            new FacetDefinition("prices", "price", FacetKind.Range, Ranges: [new FacetRange("cheap", To: 10), new FacetRange("free", To: 0), new FacetRange("mid", 10, 20), new FacetRange("dear", From: 20)]),
            new FacetDefinition("eras", "year", FacetKind.Range, Ranges: [new FacetRange("old", To: 2010), new FacetRange("new", From: 2010)]),
        ]));
        Assert.Equal([("cheap", 2L), ("free", 0L), ("mid", 2L), ("dear", 2L)], Buckets(ranged.Facets![0]));
        Assert.Equal([("old", 2L), ("new", 4L)], Buckets(ranged.Facets[1]));

        SearchResponse monthly = await scope.SearchAsync(new SearchRequest(new MatchAllQueryDefinition(), Facets: [new FacetDefinition("months", "published", FacetKind.DateHistogram, Interval: "month")]));
        Assert.Equal(
            [("2024-01-01T00:00:00.0000000+00:00", 3L), ("2024-02-01T00:00:00.0000000+00:00", 1L), ("2024-03-01T00:00:00.0000000+00:00", 2L)],
            Buckets(monthly.Facets![0]));
        SearchResponse fixedWidth = await scope.SearchAsync(new SearchRequest(new MatchAllQueryDefinition(), Facets: [new FacetDefinition("fortnights", "published", FacetKind.DateHistogram, Interval: "14d")]));
        Assert.Equal(6, fixedWidth.Facets![0].Buckets.Sum(bucket => bucket.Count));

        Assert.Equal("invalid_facet", await FailureAsync(scope, new SearchRequest(new MatchAllQueryDefinition(), Facets: [new FacetDefinition("bad", "published", FacetKind.DateHistogram, Interval: "fortnight")])));
        Assert.Equal("invalid_facet", await FailureAsync(scope, new SearchRequest(new MatchAllQueryDefinition(), Facets: [new FacetDefinition("bad", "year", FacetKind.Range, Ranges: [new FacetRange("x", 1.5)])])));
        Assert.Equal("invalid_facet", await FailureAsync(scope, new SearchRequest(new MatchAllQueryDefinition(), Facets: [new FacetDefinition("bad", "year", FacetKind.Range)])));
        Assert.Equal("invalid_facet_field", await FailureAsync(scope, new SearchRequest(new MatchAllQueryDefinition(), Facets: [new FacetDefinition("bad", "category", FacetKind.DateHistogram, Interval: "day")])));
        Assert.Equal("invalid_facet", await FailureAsync(scope, new SearchRequest(new MatchAllQueryDefinition(), Facets: [new FacetDefinition("same", "category", FacetKind.Terms), new FacetDefinition("same", "year", FacetKind.Terms)])));
    }

    [Fact]
    public async Task FacetsFollowSortedPagesAndCoverEveryMatch()
    {
        await using IndexScope scope = await OpenCatalogueAsync();
        FacetDefinition[] facets = [new FacetDefinition("categories", "category", FacetKind.Terms)];
        SearchResponse first = await scope.SearchAsync(new SearchRequest(new MatchAllQueryDefinition(), Size: 2, Sort: [new SortDefinition("price", SortDirection.Ascending)], Facets: facets));
        SearchResponse second = await scope.SearchAsync(new SearchRequest(new MatchAllQueryDefinition(), Size: 2, SearchAfter: first.NextSearchAfter, Sort: [new SortDefinition("price", SortDirection.Ascending)], Facets: facets));

        Assert.Equal(["cheap-paper", "budget-guide"], first.Hits.Select(hit => hit.DocumentId));
        Assert.Equal(["mid-novel", "mid-atlas"], second.Hits.Select(hit => hit.DocumentId));
        Assert.Equal([("books", 3L), ("maps", 2L), ("music", 1L)], Buckets(second.Facets![0]));
    }

    #endregion

    #region Aggregations

    [Fact]
    public async Task AggregationsSummariseEveryMatchingDocument()
    {
        await using IndexScope scope = await OpenCatalogueAsync();
        SearchResponse response = await scope.SearchAsync(new SearchRequest(new MatchAllQueryDefinition(), Size: 1, Aggregations:
        [
            new AggregationDefinition("price", "price", AggregationKind.Stats),
            new AggregationDefinition("decades", "year", AggregationKind.Histogram, Interval: 10),
            new AggregationDefinition("years", "year", AggregationKind.Cardinality),
            new AggregationDefinition("median", "price", AggregationKind.Percentiles, Percentiles: [50]),
            new AggregationDefinition("box", "location", AggregationKind.GeoBounds),
            new AggregationDefinition("centre", "location", AggregationKind.GeoCentroid),
        ]));

        AggregationResult[] results = [.. response.Aggregations!];
        Assert.Equal((6L, 5d, 40d, 108d, 18d), (results[0].Count, results[0].Min, results[0].Max, results[0].Sum, results[0].Average));
        Assert.Equal([(1990d, 1L), (2000d, 1L), (2010d, 2L), (2020d, 2L)], results[1].Buckets!.Select(bucket => (bucket.From, bucket.Count)));
        Assert.Equal(6d, results[2].Cardinality);
        Assert.InRange(Assert.Single(results[3].Percentiles!).Value, 12d, 18d);
        Assert.Equal(6, results[4].Count);
        Assert.Equal(51.5, results[4].Bounds!.Top, 3);
        Assert.Equal(40.7, results[4].Bounds!.Bottom, 3);
        Assert.InRange(results[5].Centroid!.Latitude, 40.7, 51.5);

        SearchResponse filtered = await scope.SearchAsync(new SearchRequest(new TermQueryDefinition("category", "maps"), Aggregations: [new AggregationDefinition("price", "price", AggregationKind.Stats)]));
        Assert.Equal((2L, 18d, 40d), (filtered.Aggregations![0].Count, filtered.Aggregations[0].Min, filtered.Aggregations[0].Max));
        SearchResponse empty = await scope.SearchAsync(new SearchRequest(new TermQueryDefinition("category", "none"), Aggregations: [new AggregationDefinition("price", "price", AggregationKind.Stats)]));
        Assert.Equal(0, empty.Aggregations![0].Count);
        Assert.Null(empty.Aggregations[0].Min);
    }

    [Fact]
    public async Task InvalidAggregationsAreRejectedBeforeRunning()
    {
        await using IndexScope scope = await OpenCatalogueAsync(options => options.MaximumAggregations = 2);
        Assert.Equal("invalid_aggregation", await FailureAsync(scope, new SearchRequest(new MatchAllQueryDefinition(), Aggregations: [new AggregationDefinition("h", "year", AggregationKind.Histogram)])));
        Assert.Equal("invalid_aggregation", await FailureAsync(scope, new SearchRequest(new MatchAllQueryDefinition(), Aggregations: [new AggregationDefinition("s", "title", AggregationKind.Stats)])));
        Assert.Equal("invalid_aggregation", await FailureAsync(scope, new SearchRequest(new MatchAllQueryDefinition(), Aggregations: [new AggregationDefinition("g", "price", AggregationKind.GeoBounds)])));
        Assert.Equal("invalid_aggregation", await FailureAsync(scope, new SearchRequest(new MatchAllQueryDefinition(), Aggregations: [new AggregationDefinition("p", "price", AggregationKind.Percentiles, Percentiles: [101])])));
        Assert.Equal("invalid_aggregation", await FailureAsync(scope, new SearchRequest(new MatchAllQueryDefinition(), Aggregations: [new AggregationDefinition("x", "price", AggregationKind.Stats), new AggregationDefinition("x", "year", AggregationKind.Stats)])));
        Assert.Equal("invalid_search_request", await FailureAsync(scope, new SearchRequest(new MatchAllQueryDefinition(),
            Facets: [new FacetDefinition("c", "category", FacetKind.Terms)],
            Aggregations: [new AggregationDefinition("a", "price", AggregationKind.Stats), new AggregationDefinition("b", "year", AggregationKind.Stats)])));
    }

    [Fact]
    public async Task HistogramsOverTheBucketBudgetAreRefused()
    {
        await using IndexScope scope = await OpenCatalogueAsync(options => options.MaximumAggregationBuckets = 3);
        Assert.Equal("aggregation_too_large", await FailureAsync(scope, new SearchRequest(new MatchAllQueryDefinition(), Aggregations: [new AggregationDefinition("h", "year", AggregationKind.Histogram, Interval: 1)])));
        Assert.Equal("aggregation_too_large", await FailureAsync(scope, new SearchRequest(new MatchAllQueryDefinition(), Facets: [new FacetDefinition("d", "published", FacetKind.DateHistogram, Interval: "day")])));
        Assert.Equal(2, (await scope.SearchAsync(new SearchRequest(new MatchAllQueryDefinition(), Facets: [new FacetDefinition("d", "published", FacetKind.DateHistogram, Size: 2, Interval: "day")]))).Facets![0].Buckets.Count);
    }

    #endregion

    #region Highlights and collapse

    [Fact]
    public async Task HighlightsMarkOnlyTheTermsThatMatchedEachField()
    {
        await using IndexScope scope = await OpenCatalogueAsync();
        QueryDefinition query = new BooleanQueryDefinition(
            Should: [new MatchQueryDefinition("title", "atlas"), new MatchQueryDefinition("body", "coast")],
            MustNot: [new MatchQueryDefinition("body", "inland")]);

        SearchResponse defaults = await scope.SearchAsync(new SearchRequest(query, IncludeHighlights: true));
        SearchHit atlas = Assert.Single(defaults.Hits, hit => hit.DocumentId == "mid-atlas");
        Assert.Equal(["Road <em>Atlas</em> of Europe"], atlas.Highlights!["title"]);
        Assert.Contains("<em>coast</em>", Assert.Single(atlas.Highlights["body"]));
        Assert.DoesNotContain("atlas", atlas.Highlights["body"][0], StringComparison.OrdinalIgnoreCase);

        SearchResponse custom = await scope.SearchAsync(new SearchRequest(query, IncludeDocuments: false, Highlight: new HighlightDefinition(["body"], "[", "]", FragmentLength: 40)));
        SearchHit customAtlas = Assert.Single(custom.Hits, hit => hit.DocumentId == "mid-atlas");
        Assert.Null(customAtlas.Document);
        Assert.Equal(["body"], customAtlas.Highlights!.Keys);
        Assert.Contains("[coast]", customAtlas.Highlights["body"][0]);
        Assert.True(customAtlas.Highlights["body"][0].Length <= 60);

        Assert.Equal("invalid_highlight", await FailureAsync(scope, new SearchRequest(query, Highlight: new HighlightDefinition(["notes"]))));
        Assert.Equal("invalid_highlight", await FailureAsync(scope, new SearchRequest(query, Highlight: new HighlightDefinition(["category"]))));
        Assert.Equal("invalid_highlight", await FailureAsync(scope, new SearchRequest(query, Highlight: new HighlightDefinition(PreTag: ""))));
        Assert.Equal("invalid_highlight", await FailureAsync(scope, new SearchRequest(query, Highlight: new HighlightDefinition(FragmentCount: 0))));
    }

    [Fact]
    public async Task CollapseKeepsTheBestHitForEachValue()
    {
        await using IndexScope scope = await OpenCatalogueAsync();
        SearchResponse collapsed = await scope.SearchAsync(new SearchRequest(new MatchAllQueryDefinition(), Collapse: new CollapseDefinition("category")));
        Assert.Equal(3, collapsed.Hits.Count);
        Assert.Equal(["books", "maps", "music"], collapsed.Hits.Select(hit => hit.Document!.Value.GetProperty("category").GetString()).Order(StringComparer.Ordinal));
        Assert.Null(collapsed.NextSearchAfter);

        Assert.Equal("unsupported_search", await FailureAsync(scope, new SearchRequest(new MatchAllQueryDefinition(), Sort: [new SortDefinition("price")], Collapse: new CollapseDefinition("category"))));
        Assert.Equal("invalid_collapse", await FailureAsync(scope, new SearchRequest(new MatchAllQueryDefinition(), Collapse: new CollapseDefinition("title"))));
    }

    #endregion

    #region Count and validation

    [Fact]
    public async Task CountAndValidateDoNotReturnHits()
    {
        await using IndexScope scope = await OpenCatalogueAsync();
        CountResponse counted = (await scope.Server.CountAsync(IndexScope.IndexName, new CountRequest(new TermQueryDefinition("category", "books")))).Value!;
        Assert.Equal(3, counted.Count);
        Assert.True(counted.CommitGeneration > 0);
        Assert.Equal("invalid_query_field", (await scope.Server.CountAsync(IndexScope.IndexName, new CountRequest(new TermQueryDefinition("missing", "x")))).Failure?.Code);
        Assert.Equal("index_not_found", (await scope.Server.CountAsync("other", new CountRequest(new MatchAllQueryDefinition()))).Failure?.Code);

        ValidateQueryResponse valid = (await scope.Server.ValidateQueryAsync(IndexScope.IndexName, new ValidateQueryRequest(new MatchQueryDefinition("title", "Road Atlas")))).Value!;
        Assert.True(valid.Valid);
        Assert.Equal("title:road title:atlas", valid.Description);
        ValidateQueryResponse nested = (await scope.Server.ValidateQueryAsync(IndexScope.IndexName, new ValidateQueryRequest(new BooleanQueryDefinition(
            Must: [new TermQueryDefinition("category", "books")], MustNot: [new PhraseQueryDefinition("body", ["inland", "trails"])])))).Value!;
        Assert.Equal("+category:books -body:\"inland trails\"", nested.Description);
        Assert.Null(valid.Failure);

        ValidateQueryResponse invalid = (await scope.Server.ValidateQueryAsync(IndexScope.IndexName, new ValidateQueryRequest(new RangeQueryDefinition("title", "a", "b")))).Value!;
        Assert.False(invalid.Valid);
        Assert.Equal("invalid_query_field", invalid.Failure!.Code);
    }

    #endregion

    #region Sessions

    [Fact]
    public async Task SessionsReadOneSnapshotWhileWritesContinue()
    {
        await using IndexScope scope = await OpenCatalogueAsync();
        SearchSessionResponse session = (await scope.Server.OpenSearchSessionAsync(IndexScope.IndexName, new OpenSearchSessionRequest())).Value!;
        Assert.Equal(32, session.SessionId.Length);
        Assert.True(session.ExpiresUtc > DateTimeOffset.UtcNow);

        await scope.IndexAsync(("late-arrival", """{"title":"Late arrival","category":"books","price":1,"year":2025,"published":"2024-04-01T00:00:00Z","location":{"lat":0,"lon":0}}"""));
        Assert.Equal(7, (await scope.SearchAsync(new SearchRequest(new MatchAllQueryDefinition()))).TotalHits);

        SortDefinition[] byPrice = [new SortDefinition("price", SortDirection.Ascending)];
        SearchResponse first = await scope.SearchAsync(new SearchRequest(new MatchAllQueryDefinition(), Size: 4, Sort: byPrice, SessionId: session.SessionId));
        SearchResponse second = await scope.SearchAsync(new SearchRequest(new MatchAllQueryDefinition(), Size: 4, Sort: byPrice, SearchAfter: first.NextSearchAfter, SessionId: session.SessionId));
        Assert.Equal(6, first.TotalHits);
        Assert.DoesNotContain(first.Hits.Concat(second.Hits), hit => hit.DocumentId == "late-arrival");
        Assert.Equal(6, first.Hits.Count + second.Hits.Count);
        CountResponse counted = (await scope.Server.CountAsync(IndexScope.IndexName, new CountRequest(new MatchAllQueryDefinition(), session.SessionId))).Value!;
        Assert.Equal((6L, session.CommitGeneration), (counted.Count, counted.CommitGeneration));

        Assert.Equal("invalid_search_request", (await scope.Server.SearchAsync(IndexScope.IndexName, new SearchRequest(new MatchAllQueryDefinition(), Consistency: RequestedConsistency.ReadYourWrites, SessionId: session.SessionId))).Failure?.Code);
        Assert.True((await scope.Server.CloseSearchSessionAsync(IndexScope.IndexName, session.SessionId)).IsSuccess);
        Assert.Equal("search_session_not_found", (await scope.Server.SearchAsync(IndexScope.IndexName, new SearchRequest(new MatchAllQueryDefinition(), SessionId: session.SessionId))).Failure?.Code);
        Assert.Equal("search_session_not_found", (await scope.Server.CloseSearchSessionAsync(IndexScope.IndexName, session.SessionId)).Failure?.Code);
    }

    [Fact]
    public async Task SessionsExpireAndStayWithinTheBudget()
    {
        await using IndexScope scope = await OpenCatalogueAsync(options => options.MaximumSearchSessions = 1);
        Assert.Equal("invalid_search_request", (await scope.Server.OpenSearchSessionAsync(IndexScope.IndexName, new OpenSearchSessionRequest(TimeSpan.FromHours(1)))).Failure?.Code);

        SearchSessionResponse brief = (await scope.Server.OpenSearchSessionAsync(IndexScope.IndexName, new OpenSearchSessionRequest(TimeSpan.FromMilliseconds(300)))).Value!;
        ServiceResult<SearchSessionResponse> refused = await scope.Server.OpenSearchSessionAsync(IndexScope.IndexName, new OpenSearchSessionRequest());
        Assert.Equal("search_session_limit_reached", refused.Failure?.Code);
        Assert.True(refused.Failure!.Retryable);

        await Task.Delay(TimeSpan.FromMilliseconds(800));
        Assert.Equal("search_session_not_found", (await scope.Server.CountAsync(IndexScope.IndexName, new CountRequest(new MatchAllQueryDefinition(), brief.SessionId))).Failure?.Code);
        Assert.True((await scope.Server.OpenSearchSessionAsync(IndexScope.IndexName, new OpenSearchSessionRequest())).IsSuccess);
    }

    [Fact]
    public async Task SchemaChangesCloseSessionsInsteadOfWaitingForThem()
    {
        await using IndexScope scope = await OpenCatalogueAsync();
        SearchSessionResponse session = (await scope.Server.OpenSearchSessionAsync(IndexScope.IndexName, new OpenSearchSessionRequest(TimeSpan.FromMinutes(5)))).Value!;
        IndexSchema current = (await scope.Server.GetSchemaAsync(IndexScope.IndexName)).Value!.Schema;
        IndexSchema extended = current with { Fields = [.. current.Fields, new IndexFieldDefinition("isbn", IndexFieldType.Keyword, true, true)] };

        Task<ServiceResult<SchemaCompatibilityResponse>> update = scope.Server.UpdateSchemaAsync(new UpdateIndexSchemaRequest(IndexScope.IndexName, extended, ConfirmationTokens.Create("update-schema", IndexScope.IndexName))).AsTask();
        Assert.Same(update, await Task.WhenAny(update, Task.Delay(TimeSpan.FromSeconds(30))));
        Assert.True((await update).IsSuccess);
        Assert.Equal("search_session_not_found", (await scope.Server.SearchAsync(IndexScope.IndexName, new SearchRequest(new MatchAllQueryDefinition(), SessionId: session.SessionId))).Failure?.Code);
    }

    [Fact]
    public async Task ASchemaChangeCheckedAgainstAnOlderSchemaIsRefused()
    {
        await using IndexScope scope = await OpenCatalogueAsync();
        IndexSchema current = (await scope.Server.GetSchemaAsync(IndexScope.IndexName)).Value!.Schema;
        Task<ServiceResult<SchemaCompatibilityResponse>> Add(string field) => scope.Server.UpdateSchemaAsync(new UpdateIndexSchemaRequest(
            IndexScope.IndexName, current with { Fields = [.. current.Fields, new IndexFieldDefinition(field, IndexFieldType.Keyword, true, true)] },
            ConfirmationTokens.Create("update-schema", IndexScope.IndexName))).AsTask();

        // An open scan holds the first change back after its check, so that the second is checked against the same schema.
        IScanCursor cursor = (await scope.Server.OpenScanAsync(IndexScope.IndexName, new ScanRequest(new MatchAllQueryDefinition()))).Value!;
        Task<ServiceResult<SchemaCompatibilityResponse>> first = Add("isbn");
        Task<ServiceResult<SchemaCompatibilityResponse>> second = Add("shelf");
        await Task.Delay(200);
        Assert.False(first.IsCompleted);
        await cursor.DisposeAsync();
        ServiceResult<SchemaCompatibilityResponse>[] results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("schema_incompatible", Assert.Single(results, static result => !result.IsSuccess).Failure!.Code);
        string kept = results[0].IsSuccess ? "isbn" : "shelf";
        Assert.Contains((await scope.Server.GetSchemaAsync(IndexScope.IndexName)).Value!.Schema.Fields, field => field.Name == kept);
    }

    #endregion

    #region Helpers

    private static async Task<IndexScope> OpenCatalogueAsync(Action<ServerCoreOptions>? configure = null)
    {
        IndexScope scope = await IndexScope.OpenAsync(CatalogueFields, configure);
        await scope.IndexAsync(
            ("cheap-paper", """{"title":"Paperback Search Basics","body":"An introduction to search engines","notes":"atlas","category":"books","price":5,"year":1999,"published":"2024-01-05T10:00:00Z","location":{"lat":51.5,"lon":-0.12}}"""),
            ("budget-guide", """{"title":"Budget Travel Guide","body":"Walks along the coast and inland trails","category":"books","price":8,"year":2005,"published":"2024-01-20T10:00:00Z","location":{"lat":48.85,"lon":2.35}}"""),
            ("mid-novel", """{"title":"A Coastal Novel","body":"Fiction set on a rugged coast","category":"books","price":12,"year":2010,"published":"2024-01-31T23:59:59Z","location":{"lat":40.7,"lon":-74.0}}"""),
            ("mid-atlas", """{"title":"Road Atlas of Europe","body":"Maps of every coast road","category":"maps","price":18,"year":2015,"published":"2024-02-14T08:00:00Z","location":{"lat":50.1,"lon":8.7}}"""),
            ("dear-atlas", """{"title":"World Atlas Deluxe","body":"Large-format maps of inland regions","category":"maps","price":40,"year":2021,"published":"2024-03-01T00:00:00Z","location":{"lat":45.0,"lon":7.0}}"""),
            ("dear-record", """{"title":"Vinyl Record","body":"Songs about the sea","category":"music","price":25,"year":2024,"published":"2024-03-15T12:00:00Z","location":{"lat":41.9,"lon":12.5}}"""));
        return scope;
    }

    private static (string, long)[] Buckets(FacetResult facet) => facet.Buckets.Select(bucket => (bucket.Key, bucket.Count)).ToArray();

    private static async Task<string?> FailureAsync(IndexScope scope, SearchRequest request)
    {
        ServiceResult<SearchResponse> result = await scope.Server.SearchAsync(IndexScope.IndexName, request);
        Assert.False(result.IsSuccess, "Expected the search to be refused.");
        return result.Failure!.Code;
    }

    #endregion
}
