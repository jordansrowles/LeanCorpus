using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>Caller code that runs during a search can search itself, or fail, without spoiling the outer search.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class NestedSearchTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private const int DocumentCount = 40;

    public static TheoryData<string> Approximations => ["term", "prefix", "set", "boolean", "mixed", "spans"];

    [Theory(DisplayName = "Nested Search: A Scorer That Searches Leaves The Outer Search As It Was")]
    [MemberData(nameof(Approximations))]
    public void ScorerThatSearches_LeavesTheOuterSearchAsItWas(string kind)
    {
        using var directory = Create($"nested_{kind}");
        using var searcher = new IndexSearcher(directory, new IndexSearcherConfig { MaxConcurrency = 1 });
        Query approximation = QueryFor(kind);
        var plain = searcher.Search(approximation, DocumentCount);
        Assert.Equal(DocumentCount, plain.TotalHits);

        var nested = searcher.Search(new SearchingQuery(approximation), DocumentCount);

        Assert.Equal(DocumentCount, nested.TotalHits);
        Assert.Equal(Enumerable.Range(0, DocumentCount), nested.ScoreDocs.Select(static hit => hit.DocId).Order());
        Assert.Equal(plain.ScoreDocs, nested.ScoreDocs);
    }

    [Theory(DisplayName = "Custom Query: Gives what its approximation gives on every route")]
    [MemberData(nameof(Approximations))]
    public void CustomQuery_GivesWhatItsApproximationGives(string kind)
    {
        using var directory = Create($"routes_{kind}");
        foreach (int concurrency in new[] { 1, 4 })
        {
            using var searcher = new IndexSearcher(directory, new IndexSearcherConfig { MaxConcurrency = concurrency, ParallelSearch = concurrency > 1 });
            Query word = new TermQuery("body", "bridge");
            foreach (var (plain, custom) in new[]
                     {
                         (QueryFor(kind), new PassingQuery(QueryFor(kind))),
                         (QueryFor(kind), new RewritingQuery(QueryFor(kind))),
                         (Both(QueryFor(kind), word), Both(new PassingQuery(QueryFor(kind)), word)),
                         (Both(QueryFor(kind), word), Both(new RewritingQuery(QueryFor(kind)), word)),
                     })
                CompareRoutes(searcher, plain, custom);
        }

        static Query Both(Query first, Query second)
            => new BooleanQuery.Builder().Add(first, Occur.Must).Add(second, Occur.Should).Build();
    }

    private static void CompareRoutes(IndexSearcher searcher, Query plain, Query custom)
    {
        SortField[] sorts = [SortField.Numeric("rank", descending: true), SortField.DocId];
        var budget = SearchOptions.WithBudget(1 << 20);

        Same(static (searcher, query, _) => searcher.Search(query, 7));
        Same(static (searcher, query, _) => searcher.Search(query, DocumentCount, SortField.Numeric("rank", descending: true)));
        Same(static (searcher, query, sorts) => searcher.Search(query, 7, sorts));
        Same((searcher, query, sorts) => searcher.Search(query, 7, sorts, budget));
        Same((searcher, query, _) => searcher.Search(query, 7, SortField.Numeric("rank"), budget));
        Same((searcher, query, _) => searcher.Search(query, 7, budget));
        Same(static (searcher, query, sorts) => searcher.SearchAfter(searcher.Search(query, 7, sorts).ScoreDocs[^1], query, 7, sorts));
        Same(static (searcher, query, _) => searcher.SearchWithCollapse(query, 7, new CollapseField("group")));
        Assert.Equal(searcher.Count(plain), searcher.Count(custom));

        var (_, facets) = searcher.SearchWithFacets(custom, 7, "group");
        Assert.Equal(DocumentCount, Assert.Single(facets).Buckets.Sum(static bucket => bucket.Count));

        void Same(Func<IndexSearcher, Query, SortField[], TopDocs> search)
        {
            TopDocs expected = search(searcher, plain, sorts), actual = search(searcher, custom, sorts);
            Assert.Equal(expected.ScoreDocs, actual.ScoreDocs);
            Assert.Equal(expected.TotalHits, actual.TotalHits);
            Assert.NotEmpty(actual.ScoreDocs);
        }
    }

    [Theory(DisplayName = "Custom Query: The limit on expanded words counts for its approximation too")]
    [InlineData(false)]
    [InlineData(true)]
    public void CustomQuery_KeepsTheLimitOnExpandedWords(bool rewrites)
    {
        using var directory = Create($"limit_{rewrites}");
        using var searcher = new IndexSearcher(directory);
        // "river" and "bridge" both match.
        var words = new WildcardQuery("body", "*ri*", maximumExpansions: 1);
        Query custom = rewrites ? new RewritingQuery(words) : new PassingQuery(words);
        Query combined = new BooleanQuery.Builder().Add(custom, Occur.Must).Add(new TermQuery("body", "river"), Occur.Should).Build();

        var expected = Assert.ThrowsAny<Exception>(() => searcher.Search(words, 5));
        foreach (Query query in new[] { custom, combined })
        {
            Assert.IsType(expected.GetType(), Record.Exception(() => searcher.Search(query, 5)));
            Assert.IsType(expected.GetType(), Record.Exception(() => searcher.Search(query, 5, SortField.Numeric("rank"))));
        }
    }

    [Theory(DisplayName = "Nested Search: A Similarity That Throws Leaves No Postings Open")]
    [InlineData(false)]
    [InlineData(true)]
    public void SimilarityThatThrows_LeavesNoPostingsOpen(bool functionScore)
    {
        using var directory = Create($"throws_{functionScore}");
        using var searcher = new IndexSearcher(directory, new IndexSearcherConfig { Similarity = new FailingSimilarity(), MaxConcurrency = 1 });
        Query query = QueryFor("term");
        if (functionScore)
            query = new FunctionScoreQuery(query, "rank");
        int before = directory.CaptureDiagnostics().ActiveOperationLeases;

        Assert.Throws<InvalidOperationException>(() => searcher.Search(query, 5));

        Assert.Equal(before, directory.CaptureDiagnostics().ActiveOperationLeases);
    }

    private static Query QueryFor(string kind) => kind switch
    {
        "term" => new TermQuery("body", "river"),
        "prefix" => new PrefixQuery("body", "riv"),
        "set" => new TermInSetQuery("body", ["river", "bridge"]),
        "boolean" => new BooleanQuery.Builder()
            .Add(new TermQuery("body", "river"), Occur.Must)
            .Add(new TermQuery("body", "bridge"), Occur.Should)
            .Build(),
        "mixed" => new BooleanQuery.Builder()
            .Add(new PrefixQuery("body", "riv"), Occur.Must)
            .Add(new PrefixQuery("body", "bri"), Occur.Should)
            .Build(),
        "spans" => new SpanOrQuery(new SpanTermQuery("body", "river"), new SpanTermQuery("body", "bridge")),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private MMapDirectory Create(string name)
    {
        string path = System.IO.Path.Combine(fixture.Path, name);
        System.IO.Directory.CreateDirectory(path);
        var directory = new MMapDirectory(path);
        using var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet });
        for (int i = 0; i < DocumentCount; i++)
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", i % 3 == 0 ? "river bridge" : "river"));
            document.Add(new NumericField("rank", i + 1));
            document.Add(new StringField("group", $"{i % 4}"));
            writer.AddDocument(document);
            if (i % 10 == 9)
                writer.Commit();
        }

        return directory;
    }

    /// <summary>A query of its own that leaves every score as it was.</summary>
    private sealed class PassingQuery(Query approximation) : Query
    {
        public override string Field => approximation.Field;
        public override Weight CreateWeight(IndexSearcher searcher) => new PassingWeight(approximation);
        public override bool Equals(object? obj) => ReferenceEquals(this, obj);
        public override int GetHashCode() => approximation.GetHashCode();
    }

    /// <summary>A query of its own that stands for another one.</summary>
    private sealed class RewritingQuery(Query other) : Query
    {
        public override string Field => other.Field;
        public override Query Rewrite() => other;
        public override bool Equals(object? obj) => ReferenceEquals(this, obj);
        public override int GetHashCode() => other.GetHashCode();
    }

    private sealed class PassingWeight(Query approximation) : Weight(approximation)
    {
        public override Scorer CreateScorer(IndexSearcher searcher) => new PassingScorer();
    }

    private sealed class PassingScorer : Scorer
    {
        public override float Score(int docId, float approximationScore) => approximationScore;
    }

    private sealed class SearchingQuery(Query approximation) : Query
    {
        public override string Field => approximation.Field;
        public override Weight CreateWeight(IndexSearcher searcher) => new SearchingWeight(approximation);
        public override bool Equals(object? obj) => ReferenceEquals(this, obj);
        public override int GetHashCode() => approximation.GetHashCode();
    }

    private sealed class SearchingWeight(Query approximation) : Weight(approximation)
    {
        public override Scorer CreateScorer(IndexSearcher searcher) => new SearchingScorer(searcher);
    }

    private sealed class SearchingScorer(IndexSearcher searcher) : Scorer
    {
        public override float Score(int docId, float approximationScore)
        {
            foreach (string kind in Approximations.Select(static row => row.Data))
                Assert.Equal(DocumentCount, searcher.Search(QueryFor(kind), 3).TotalHits);
            return approximationScore;
        }
    }

    private sealed class FailingSimilarity : ISimilarity
    {
        public float Score(int termFreq, int docLength, float avgDocLength, int totalDocCount, int docFreq) => 1;

        public (float Factor1, float Factor2) PrecomputeFactors(int totalDocCount, int docFreq, float avgDocLength)
            => throw new InvalidOperationException("No factors.");

        public float ScorePrecomputed(float factor1, float factor2, float termFreq, int docLength) => 1;
    }
}
