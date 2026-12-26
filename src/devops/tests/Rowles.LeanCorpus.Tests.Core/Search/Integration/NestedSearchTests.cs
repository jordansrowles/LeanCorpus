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
        using var writer = new IndexWriter(directory, new IndexWriterConfig());
        for (int i = 0; i < DocumentCount; i++)
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", i % 3 == 0 ? "river bridge" : "river"));
            document.Add(new NumericField("rank", i + 1));
            writer.AddDocument(document);
            if (i % 10 == 9)
                writer.Commit();
        }

        return directory;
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
