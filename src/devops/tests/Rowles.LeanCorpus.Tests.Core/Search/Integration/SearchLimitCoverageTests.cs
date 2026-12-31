using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>Every kind of query ends between two segments once its token is cancelled.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class SearchLimitCoverageTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    private const int SegmentCount = 6;

    private static readonly string[] Kinds = ["term", "boolean", "function", "similar", "fusion", "join"];

    public static TheoryData<string, int> Searches
    {
        get
        {
            var data = new TheoryData<string, int>();
            foreach (string kind in Kinds)
            {
                data.Add(kind, 1);
                data.Add(kind, 4);
            }

            return data;
        }
    }

    [Theory(DisplayName = "Search Limits: A Cancelled Token Stops Every Kind Of Query Between Segments")]
    [MemberData(nameof(Searches))]
    public void Token_StopsBetweenSegments(string kind, int concurrency)
    {
        using var cancellation = new CancellationTokenSource();
        var similarity = new CancellingSimilarity(cancellation);
        using var directory = Create($"token_{kind}_{concurrency}");
        using var searcher = new IndexSearcher(directory, new IndexSearcherConfig { Similarity = similarity, MaxConcurrency = concurrency });

        Assert.ThrowsAny<OperationCanceledException>(() => searcher.Search(QueryFor(kind), 10, cancellation.Token));

        // Searches that already run on other threads may each finish their segment.
        Assert.InRange(similarity.Scored, 1, concurrency);
    }

    [Theory(DisplayName = "Search Limits: A Token In The Options Gives A Partial Result For Every Kind Of Query")]
    [InlineData("term")]
    [InlineData("boolean")]
    [InlineData("function")]
    [InlineData("similar")]
    [InlineData("fusion")]
    [InlineData("join")]
    public void OptionsToken_GivesPartialResult(string kind)
    {
        using var cancellation = new CancellationTokenSource();
        var similarity = new CancellingSimilarity(cancellation);
        using var directory = Create($"options_{kind}");
        using var searcher = new IndexSearcher(directory, new IndexSearcherConfig { Similarity = similarity, MaxConcurrency = 1 });

        var results = searcher.Search(QueryFor(kind), 10, new SearchOptions { CancellationToken = cancellation.Token });

        Assert.True(results.IsPartial);
        Assert.Equal(1, similarity.Scored);
    }

    [Theory(DisplayName = "Search Limits: A Token In The Options Stops Sorted Searches Too")]
    [InlineData("similar")]
    [InlineData("fusion")]
    [InlineData("join")]
    public void OptionsToken_StopsSortedSearch(string kind)
    {
        using var cancellation = new CancellationTokenSource();
        var similarity = new CancellingSimilarity(cancellation);
        using var directory = Create($"sorted_{kind}");
        using var searcher = new IndexSearcher(directory, new IndexSearcherConfig { Similarity = similarity, MaxConcurrency = 1 });

        var results = searcher.Search(QueryFor(kind), 10, SortField.Numeric("rank"),
            new SearchOptions { CancellationToken = cancellation.Token });

        Assert.True(results.IsPartial);
        Assert.Equal(1, similarity.Scored);
    }

    [Fact(DisplayName = "Search Limits: Options Do Not Lower The Total With Block-Max Scoring")]
    public void Options_KeepTheTotalWithBlockMaxScoring()
    {
        using var directory = new MMapDirectory(Folder("block_max"));
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            for (int i = 0; i < 4_000; i++)
            {
                var document = new LeanDocument();
                document.Add(new TextField("body", i % 400 == 0 ? "river river river bridge" : "river and a long line of other words here"));
                writer.AddDocument(document);
            }

            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory, new IndexSearcherConfig { EnableBlockMaxWand = true });
        var query = new BooleanQuery.Builder()
            .Add(new TermQuery("body", "river"), Occur.Should)
            .Add(new TermQuery("body", "bridge"), Occur.Should)
            .Build();

        Assert.Equal(4_000, searcher.Search(query, 5).TotalHits);
        Assert.Equal(4_000, searcher.Search(query, 5, new SearchOptions { Timeout = TimeSpan.FromMinutes(5) }).TotalHits);
    }

    [Fact(DisplayName = "Search Limits: A Query That Rewrites Itself Gives The Same Results With Options")]
    public void Options_RewriteTheQueryFirst()
    {
        using var directory = Create("rewrite");
        using var searcher = new IndexSearcher(directory);

        foreach (string kind in Kinds)
        {
            var query = new RewritingQuery(QueryFor(kind));
            var plain = searcher.Search(query, 10);
            var limited = searcher.Search(query, 10, new SearchOptions { Timeout = TimeSpan.FromMinutes(5) });

            Assert.NotEqual(0, plain.TotalHits);
            Assert.Equal(plain.TotalHits, limited.TotalHits);
            Assert.Equal(plain.ScoreDocs, limited.ScoreDocs);
        }
    }

    private static Query QueryFor(string kind) => kind switch
    {
        "term" => new TermQuery("body", "river"),
        "boolean" => new BooleanQuery.Builder()
            .Add(new TermQuery("body", "river"), Occur.Should)
            .Add(new TermQuery("body", "absent"), Occur.Should)
            .Build(),
        "function" => new FunctionScoreQuery(new TermQuery("body", "river"), "rank"),
        "similar" => new MoreLikeThisQuery(0, ["body"], new MoreLikeThisParameters { MaxQueryTerms = 1 }),
        "fusion" => new RrfQuery().Add(new TermQuery("body", "river")).Add(new TermQuery("body", "river")),
        "join" => new BlockJoinQuery(new DisjunctionMaxQuery().Add(new TermQuery("body", "river"))),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private MMapDirectory Create(string name)
    {
        var directory = new MMapDirectory(Folder(name));
        using var writer = new IndexWriter(directory, new IndexWriterConfig { StoreTermVectors = true, Schema = FieldUsageSchemas.SortAndFacet });
        for (int i = 0; i < SegmentCount; i++)
        {
            var child = new LeanDocument();
            child.Add(new TextField("body", "river"));
            var parent = new LeanDocument();
            parent.Add(new TextField("title", $"place {i}"));
            parent.Add(new NumericField("rank", i));
            writer.AddDocumentBlock([child, parent]);
            writer.Commit();
        }

        return directory;
    }

    private string Folder(string name)
    {
        string path = System.IO.Path.Combine(fixture.Path, name);
        System.IO.Directory.CreateDirectory(path);
        return path;
    }

    private sealed class RewritingQuery(Query target) : Query
    {
        public override string Field => target.Field;
        public override Query Rewrite() => target;
        public override bool Equals(object? obj) => ReferenceEquals(this, obj);
        public override int GetHashCode() => target.GetHashCode();
    }

    /// <summary>Cancels the search as soon as the first document is scored.</summary>
    private sealed class CancellingSimilarity(CancellationTokenSource cancellation) : ISimilarity
    {
        private int _scored;

        public int Scored => Volatile.Read(ref _scored);

        public float Score(int termFreq, int docLength, float avgDocLength, int totalDocCount, int docFreq)
            => ScorePrecomputed(1, 0, termFreq, docLength);

        public (float Factor1, float Factor2) PrecomputeFactors(int totalDocCount, int docFreq, float avgDocLength) => (1, 0);

        public float ScorePrecomputed(float factor1, float factor2, float termFreq, int docLength)
        {
            Interlocked.Increment(ref _scored);
            cancellation.Cancel();
            return 1;
        }
    }
}
