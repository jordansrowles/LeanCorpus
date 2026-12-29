using Rowles.LeanCorpus.Tests.Core.Fixtures;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Simd;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>Tests for Phase 3 features: parallel search, RangeQuery boost, VarInt postings end-to-end.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class Phase3SearchTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;
    private readonly ITestOutputHelper _output;

    public Phase3SearchTests(TestDirectoryFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    private string SubDir(string name)
    {
        var path = System.IO.Path.Combine(_fixture.Path, name);
        System.IO.Directory.CreateDirectory(path);
        return path;
    }

    [Fact(DisplayName = "Range Query: With Boost Scores Reflect Boost Multiplier")]
    public void RangeQuery_WithBoost_ScoresReflectBoostMultiplier()
    {
        var dir = new MMapDirectory(SubDir("range_boost"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());

        for (int i = 0; i < 5; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("title", $"doc{i}"));
            doc.Add(new NumericField("price", i * 10.0));
            writer.AddDocument(doc);
        }
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        var plain = searcher.Search(new RangeQuery("price", 10.0, 30.0), 10, TestContext.Current.CancellationToken);
        var boosted = searcher.Search(new RangeQuery("price", 10.0, 30.0) { Boost = 2.0f }, 10, TestContext.Current.CancellationToken);

        Assert.Equal([1, 2, 3], plain.ScoreDocs.Select(static hit => hit.DocId));
        Assert.Equal([1, 2, 3], boosted.ScoreDocs.Select(static hit => hit.DocId));
        Assert.All(plain.ScoreDocs, static hit => Assert.Equal(1f, hit.Score, 5));
        Assert.All(boosted.ScoreDocs, static hit => Assert.Equal(2f, hit.Score, 5));
    }

    [Fact(DisplayName = "Range Query: Default Boost Scores Unchanged")]
    public void RangeQuery_DefaultBoost_ScoresUnchanged()
    {
        using var index = SearchIndex.Of(SearchIndex.Document(new NumericField("val", 50.0)), SearchIndex.Document(new NumericField("val", 150.0)));
        var query = new RangeQuery("val", 0.0, 100.0);
        Assert.Equal(1.0f, query.Boost);

        index.AssertFinds(query, 0);
        Assert.Equal(1.0f, index.Score(query, 0));
    }

    [Fact(DisplayName = "Multi Segment: Parallel Search Returns Correct Results")]
    public void MultiSegment_ParallelSearch_ReturnsCorrectResults()
    {
        string[][] segments = [.. Enumerable.Range(0, 20).Select(static i => i % 3 == 0 ? "target keyword" : "other content").Chunk(5)];
        var query = new TermQuery("body", "target");

        using var oneAtATime = SearchIndex.OfSegments(new IndexSearcherConfig { ParallelSearch = false }, segments);
        using var together = SearchIndex.OfSegments(new IndexSearcherConfig { ParallelSearch = true }, segments);

        oneAtATime.AssertFinds(query, 0, 3, 6, 9, 12, 15, 18);
        together.AssertFinds(query, 0, 3, 6, 9, 12, 15, 18);
    }

    [Fact(DisplayName = "Postings: Positions Are Kept Through Indexing")]
    public void Positions_AreKeptThroughIndexing()
    {
        using var index = SearchIndex.OfTexts("alpha beta gamma alpha delta alpha");

        index.AssertFinds(new PhraseQuery("body", 0, "alpha", "beta"), 0);
        index.AssertFinds(new PhraseQuery("body", 0, "alpha", "gamma"));
        index.AssertFinds(new PhraseQuery("body", 1, "alpha", "gamma"), 0);
        index.AssertFinds(new PhraseQuery("body", 0, "alpha", "delta"), 0);
        index.AssertFinds(new PhraseQuery("body", 0, "beta", "delta"));
    }

    [Fact(DisplayName = "Postings: Term Frequencies Are Kept Through Indexing")]
    public void TermFrequencies_AreKeptThroughIndexing()
    {
        using var index = SearchIndex.OfTexts("hello hello hello world", "world world world hello");
        var hello = new TermQuery("body", "hello");
        var world = new TermQuery("body", "world");

        Assert.True(index.Score(hello, 0) > index.Score(hello, 1), "Three times scores higher than once.");
        Assert.Equal(index.Score(hello, 0), index.Score(world, 1));
        Assert.Equal(index.Score(hello, 1), index.Score(world, 0));
    }

    [Fact(DisplayName = "Large Postings List: Finds Every Document")]
    public void LargePostingsList_FindsEveryDocument()
    {
        using var index = SearchIndex.OfTexts([.. Enumerable.Repeat("common", 500)]);

        index.AssertFinds(new TermQuery("body", "common"), [.. Enumerable.Range(0, 500)]);
    }

    [Fact(DisplayName = "Segment Merge: Preserves Postings")]
    public void SegmentMerge_PreservesPostings()
    {
        using var dir = new MMapDirectory(SubDir("merge_postings"));
        WriteAndMerge(dir, Enumerable.Range(0, 12).Select(static i => i % 2 == 0 ? "even" : "odd").Chunk(3));

        using var searcher = new IndexSearcher(dir);
        searcher.AssertFinds(new TermQuery("body", "even"), 0, 2, 4, 6, 8, 10);
        searcher.AssertFinds(new TermQuery("body", "odd"), 1, 3, 5, 7, 9, 11);
    }

    [Fact(DisplayName = "Segment Merge: Preserves Positions After Merge")]
    public void SegmentMerge_PreservesPositionsAfterMerge()
    {
        using var dir = new MMapDirectory(SubDir("merge_positions"));
        WriteAndMerge(dir, [["quick brown fox"], ["brown quick fox"], ["the quick brown"]]);

        using var searcher = new IndexSearcher(dir);
        searcher.AssertFinds(new PhraseQuery("body", 0, "quick", "brown"), 0, 2);
    }

    private static void WriteAndMerge(MMapDirectory directory, IEnumerable<string[]> segments)
    {
        using var writer = new IndexWriter(directory, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance });
        int written = 0;
        foreach (string[] bodies in segments)
        {
            foreach (string body in bodies)
                writer.AddDocument(SearchIndex.Document(new TextField("body", body)));
            writer.Commit();
            written++;
        }

        Assert.Equal(written, writer.CommittedSegments.Count);
        writer.ForceMerge(1);
        writer.Commit();
        Assert.Single(writer.CommittedSegments);
    }
}
