using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.Services;

namespace Rowles.LeanCorpus.Server.Core.Tests;

[Area(TestArea.Server)]
public sealed class QueryLanguageTests
{
    [Fact]
    public async Task MatchQueriesAnalyseTextAndHonourOperatorsAndFuzziness()
    {
        await using Library library = await Library.OpenAsync();

        Assert.Equal(["a", "d"], await library.IdsAsync(new MatchQueryDefinition("title", "Quick FOX")));
        Assert.Equal(["a"], await library.IdsAsync(new MatchQueryDefinition("title", "quick fox", MatchOperator.And)));
        Assert.Equal(["a", "d"], await library.IdsAsync(new MatchQueryDefinition("title", "quik", Fuzziness: 1)));
        Assert.Equal(["a"], await library.IdsAsync(new MatchQueryDefinition("title", "quick brown fox", MinimumShouldMatch: 3)));
        Assert.Empty(await library.IdsAsync(new MatchQueryDefinition("title", "quick", MinimumShouldMatch: 2)));
        Assert.Empty(await library.IdsAsync(new MatchQueryDefinition("title", "quik", Fuzziness: 1, MinimumShouldMatch: 2)));
        Assert.Equal(["a", "d"], await library.IdsAsync(new MatchQueryDefinition("title", "quick", MinimumShouldMatch: 1)));
        Assert.Empty(await library.IdsAsync(new MatchQueryDefinition("title", "!!!")));
        Assert.Equal(["c", "d"], await library.IdsAsync(new MatchQueryDefinition("category", "tech")));

        Assert.Equal("invalid_query_field", await library.FailureAsync(new MatchQueryDefinition("year", "2001")));
        Assert.Equal("query_too_complex", await library.FailureAsync(new MatchQueryDefinition("title", "quick", Fuzziness: 3)));
        Assert.Equal("invalid_query", await library.FailureAsync(new MatchQueryDefinition("title", "quick", MatchOperator.And, MinimumShouldMatch: 1)));
    }

    [Fact]
    public async Task MultiMatchScoresBestOrCombinedFields()
    {
        await using Library library = await Library.OpenAsync();

        Assert.Equal(["a", "b"], await library.IdsAsync(new MultiMatchQueryDefinition(["title", "summary"], "dog")));
        Assert.Equal(["a", "b"], await library.IdsAsync(new MultiMatchQueryDefinition(["title", "summary"], "dog", MultiMatchType.CombinedFields)));
        Assert.Equal(["d"], await library.IdsAsync(new MultiMatchQueryDefinition(["title", "summary"], "quick tips", Operator: MatchOperator.And)));

        Assert.Equal("query_too_complex", await library.FailureAsync(new MultiMatchQueryDefinition(["title", "summary", "notes"], "dog")));
        Assert.Equal("invalid_query", await library.FailureAsync(new MultiMatchQueryDefinition(["title", "title"], "dog")));
        Assert.Equal("invalid_query", await library.FailureAsync(new MultiMatchQueryDefinition(["title"], "dog", TieBreaker: 2f)));
        Assert.Equal("invalid_query_field", await library.FailureAsync(new MultiMatchQueryDefinition(["title", "category"], "dog")));
    }

    [Fact]
    public async Task RangeQueriesInterpretBoundsByFieldType()
    {
        await using Library library = await Library.OpenAsync();

        Assert.Equal(["b", "c"], await library.IdsAsync(new RangeQueryDefinition("year", "2010", "2020")));
        Assert.Equal(["c"], await library.IdsAsync(new RangeQueryDefinition("year", "2010", "2020", IncludeFrom: false)));
        Assert.Equal(["c", "d"], await library.IdsAsync(new RangeQueryDefinition("year", From: "2020")));
        Assert.Equal(["a", "b"], await library.IdsAsync(new RangeQueryDefinition("price", "10", "20")));
        Assert.Equal(["a"], await library.IdsAsync(new RangeQueryDefinition("price", "10", "20", IncludeTo: false)));
        Assert.Equal(["c", "d"], await library.IdsAsync(new RangeQueryDefinition("published", From: "2020-01-01T00:00:00Z")));
        Assert.Equal(["c", "d"], await library.IdsAsync(new RangeQueryDefinition("category", From: "t")));

        Assert.Equal("invalid_range", await library.FailureAsync(new RangeQueryDefinition("year", "soon")));
        Assert.Equal("invalid_range", await library.FailureAsync(new RangeQueryDefinition("year", "2020", "2010")));
        Assert.Equal("invalid_range", await library.FailureAsync(new RangeQueryDefinition("published", "yesterday")));
        Assert.Equal("invalid_query", await library.FailureAsync(new RangeQueryDefinition("year")));
        Assert.Equal("invalid_query_field", await library.FailureAsync(new RangeQueryDefinition("title", "a", "b")));
    }

    [Fact]
    public async Task TermsExistsAndFuzzyQueriesMatchExactValues()
    {
        await using Library library = await Library.OpenAsync();

        Assert.Equal(["c", "d"], await library.IdsAsync(new TermsQueryDefinition("category", ["tech", "missing"])));
        Assert.Equal(["a", "d"], await library.IdsAsync(new TermsQueryDefinition("year", ["2001", "2026"])));
        Assert.Equal(["b"], await library.IdsAsync(new TermsQueryDefinition("_id", ["b"])));
        Assert.Equal(["a", "b", "c", "d"], await library.IdsAsync(new ExistsQueryDefinition("price")));
        Assert.Equal(["c", "d"], await library.IdsAsync(new FuzzyQueryDefinition("category", "teck", 1)));
        // Four letters allow one edit, and two letters none.
        Assert.Equal(["c", "d"], await library.IdsAsync(new FuzzyQueryDefinition("category", "teck")));
        Assert.Empty(await library.IdsAsync(new FuzzyQueryDefinition("category", "te")));

        Assert.Equal("query_too_complex", await library.FailureAsync(new TermsQueryDefinition("category", ["a", "b", "c", "d", "e"])));
        Assert.Equal("invalid_range", await library.FailureAsync(new TermsQueryDefinition("year", ["not a year"])));
        Assert.Equal("invalid_query", await library.FailureAsync(new TermsQueryDefinition("category", [])));
        Assert.Equal("invalid_query_field", await library.FailureAsync(new TermsQueryDefinition("price", ["1"])));
    }

    [Fact]
    public async Task ScoringWrappersCombineAndRescoreMatches()
    {
        await using Library library = await Library.OpenAsync();

        SearchResponse constant = await library.SearchAsync(new ConstantScoreQueryDefinition(new TermQueryDefinition("category", "tech"), 2f));
        Assert.All(constant.Hits, hit => Assert.Equal(2f, hit.Score));

        Assert.Equal(["a", "b"], await library.IdsAsync(new DisMaxQueryDefinition(
            [new MatchQueryDefinition("title", "dog"), new MatchQueryDefinition("summary", "dog")], 0.2f)));

        SearchResponse byYear = await library.SearchAsync(new FunctionScoreQueryDefinition(new TermQueryDefinition("category", "animals"), "year", FunctionScoreMode.Replace));
        Assert.Equal(["b", "a"], byYear.Hits.Select(hit => hit.DocumentId));
        SearchResponse byPrice = await library.SearchAsync(new FunctionScoreQueryDefinition(new TermQueryDefinition("category", "tech"), "price", FunctionScoreMode.Replace));
        Assert.Equal(["c", "d"], byPrice.Hits.Select(hit => hit.DocumentId));

        Assert.Equal("invalid_query_field", await library.FailureAsync(new FunctionScoreQueryDefinition(new MatchAllQueryDefinition(), "category")));
        Assert.Equal("invalid_query", await library.FailureAsync(new ConstantScoreQueryDefinition(new MatchAllQueryDefinition(), -1f)));
        Assert.Equal(5, (await library.SearchAsync(new MatchAllQueryDefinition())).TotalHits);
        Assert.Equal(0, (await library.SearchAsync(new MatchNoneQueryDefinition())).TotalHits);
    }

    [Fact]
    public async Task MoreLikeThisAndHybridRankTheWholeIndexAtTheTopLevelOnly()
    {
        await using Library library = await Library.OpenAsync();

        SearchResponse similar = await library.SearchAsync(new MoreLikeThisQueryDefinition("c", ["title", "summary"], MinWordLength: 1));
        Assert.NotEmpty(similar.Hits);
        Assert.DoesNotContain(similar.Hits, hit => hit.DocumentId == "c");
        Assert.Equal("d", similar.Hits[0].DocumentId);
        Assert.Equal("document_not_found", await library.FailureAsync(new MoreLikeThisQueryDefinition("missing", ["title"])));
        Assert.Equal("invalid_query_field", await library.FailureAsync(new MoreLikeThisQueryDefinition("c", ["notes"])));

        HybridQueryDefinition hybrid = new([new MatchQueryDefinition("title", "search"), new VectorQueryDefinition("embedding", [1f, 0f], 4)]);
        SearchResponse fused = await library.SearchAsync(hybrid);
        Assert.Contains(fused.Hits, hit => hit.DocumentId == "c");
        Assert.Contains(fused.Hits, hit => hit.DocumentId == "a");

        Assert.Equal("unsupported_query", await library.FailureAsync(new BooleanQueryDefinition(Must: [hybrid])));
        Assert.Equal("unsupported_query", await library.FailureAsync(new ConstantScoreQueryDefinition(new MoreLikeThisQueryDefinition("c", ["title"]))));
        Assert.Equal("unsupported_search", (await library.Server.SearchAsync("library", new SearchRequest(hybrid, Sort: [new SortDefinition("year", SortDirection.Ascending)]))).Failure?.Code);
        Assert.Equal("invalid_query", await library.FailureAsync(new HybridQueryDefinition([new MatchAllQueryDefinition()])));
        Assert.Equal("invalid_query", await library.FailureAsync(new HybridQueryDefinition(
            [new MatchAllQueryDefinition(), new MatchAllQueryDefinition(), new MatchAllQueryDefinition(), new MatchAllQueryDefinition()])));
    }

    [Fact]
    public async Task IntervalsMatchTermsByPositionAndGap()
    {
        await using Library library = await Library.OpenAsync();

        Assert.Equal(["a"], await library.IdsAsync(new IntervalsQueryDefinition("title", new IntervalsMatchRule("quick fox", MaxGaps: 1))));
        Assert.Empty(await library.IdsAsync(new IntervalsQueryDefinition("title", new IntervalsMatchRule("quick fox", MaxGaps: 0))));
        Assert.Empty(await library.IdsAsync(new IntervalsQueryDefinition("title", new IntervalsMatchRule("fox quick", MaxGaps: 1))));
        Assert.Equal(["a"], await library.IdsAsync(new IntervalsQueryDefinition("title", new IntervalsMatchRule("fox quick", Ordered: false, MaxGaps: 1))));
        Assert.Equal(["a", "d"], await library.IdsAsync(new IntervalsQueryDefinition("title", new IntervalsAllOfRule(
            [new IntervalsMatchRule("quick"), new IntervalsAnyOfRule([new IntervalsMatchRule("fox"), new IntervalsMatchRule("search")])]))));

        Assert.Equal("invalid_query", await library.FailureAsync(new IntervalsQueryDefinition("title", new IntervalsMatchRule("!!!"))));
        Assert.Equal("invalid_query", await library.FailureAsync(new IntervalsQueryDefinition("title", new IntervalsAnyOfRule([]))));
        Assert.Equal("invalid_query", await library.FailureAsync(new IntervalsQueryDefinition("title", new IntervalsMatchRule("fox", MaxGaps: -2))));
        Assert.Equal("invalid_query_field", await library.FailureAsync(new IntervalsQueryDefinition("category", new IntervalsMatchRule("tech"))));
    }

    [Fact]
    public async Task StructuredQueriesCountTowardsTheClauseBudget()
    {
        await using Library library = await Library.OpenAsync(maximumBooleanClauses: 4);

        Assert.Equal("query_too_complex", await library.FailureAsync(new MatchQueryDefinition("title", "one two three four five")));
        Assert.Equal("query_too_complex", await library.FailureAsync(new DisMaxQueryDefinition(
            [new TermQueryDefinition("title", "a"), new TermQueryDefinition("title", "b"), new TermQueryDefinition("title", "c"), new TermQueryDefinition("title", "d"), new TermQueryDefinition("title", "e")])));
        Assert.Equal(["a"], await library.IdsAsync(new MatchQueryDefinition("title", "quick fox", MatchOperator.And)));
    }

    private sealed class Library : IAsyncDisposable
    {
        private readonly string _root;

        private Library(string root, LocalServerCore server)
        {
            _root = root;
            Server = server;
        }

        internal LocalServerCore Server { get; }

        internal static async Task<Library> OpenAsync(int maximumBooleanClauses = 1_024)
        {
            string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-dsl-");
            LocalServerCore server = await LocalServerCore.OpenAsync(new ServerCoreOptions
            {
                DataRoot = root,
                MaximumSearchResults = 100,
                MaximumBooleanClauses = maximumBooleanClauses,
                MaximumTermsQueryValues = 4,
                MaximumMultiMatchFields = 2,
                MaximumHybridQueries = 3,
            });
            Library library = new(root, server);
            CreateIndexRequest request = new(
                "library",
                new IndexSchema(
                [
                    new IndexFieldDefinition("title", IndexFieldType.Text, true, true, TermVectors: true),
                    new IndexFieldDefinition("summary", IndexFieldType.Text, true, true, TermVectors: true),
                    new IndexFieldDefinition("notes", IndexFieldType.Text, true, true),
                    new IndexFieldDefinition("category", IndexFieldType.Keyword, true, true),
                    new IndexFieldDefinition("year", IndexFieldType.Int64, true, true),
                    new IndexFieldDefinition("price", IndexFieldType.Double, true, true),
                    new IndexFieldDefinition("published", IndexFieldType.DateTime, true, true),
                    new IndexFieldDefinition("embedding", IndexFieldType.Vector, true, false, VectorDimensions: 2),
                ], new Dictionary<string, AnalysisDefinition>()),
                new IndexTopologySettings(1, 0),
                new MutableIndexSettings(null, null, "title", null));
            Assert.True((await server.CreateAsync(request)).IsSuccess);

            BulkDocumentOperation Document(string id, string json)
            {
                using JsonDocument parsed = JsonDocument.Parse(json);
                return new BulkDocumentOperation(DocumentOperationKind.Index, id, parsed.RootElement.Clone());
            }

            var written = await server.BulkAsync(new BulkDocumentsRequest("library",
            [
                Document("a", """{"title":"quick brown fox","summary":"a fox jumps over the lazy dog","category":"animals","year":2001,"price":10.5,"published":"2001-01-01T00:00:00Z","embedding":[1,0]}"""),
                Document("b", """{"title":"lazy brown dog","summary":"sleeps all day","category":"animals","year":2010,"price":20,"published":"2010-06-01T00:00:00Z","embedding":[0,1]}"""),
                Document("c", """{"title":"search engines explained","summary":"how a search engine ranks documents","category":"tech","year":2020,"price":30.25,"published":"2020-03-01T00:00:00Z","embedding":[0.9,0.1]}"""),
                Document("d", """{"title":"quick search tips","summary":"tips for a quick search engine","category":"tech","year":2026,"price":5,"published":"2026-01-01T00:00:00Z","embedding":[0.5,0.5]}"""),
                Document("e", """{"title":"untitled notes"}"""),
            ], Refresh: true));
            Assert.True(written.IsSuccess, written.Failure?.Message);
            Assert.All(written.Value!.Items, item => Assert.True(item.Accepted, item.Failure?.Message));
            return library;
        }

        internal async Task<SearchResponse> SearchAsync(QueryDefinition query)
        {
            var result = await Server.SearchAsync("library", new SearchRequest(query, Size: 10));
            Assert.True(result.IsSuccess, result.Failure?.Code + ": " + result.Failure?.Message);
            return result.Value!;
        }

        internal async Task<string[]> IdsAsync(QueryDefinition query) =>
            (await SearchAsync(query)).Hits.Select(hit => hit.DocumentId).Order(StringComparer.Ordinal).ToArray();

        internal async Task<string?> FailureAsync(QueryDefinition query)
        {
            var result = await Server.SearchAsync("library", new SearchRequest(query, Size: 10));
            Assert.False(result.IsSuccess, "Expected a failure.");
            return result.Failure!.Code;
        }

        public ValueTask DisposeAsync()
        {
            Server.Dispose();
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
