using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>
/// Contains unit tests for RRF Query.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class RrfQueryTests : IClassFixture<TestDirectoryFixture>
{
    private readonly string _path;

    public RrfQueryTests(TestDirectoryFixture fixture) => _path = fixture.Path;

    /// <summary>
    /// Verifies the Combine: Fuses Ranked Lists scenario.
    /// </summary>
    [Fact(DisplayName = "Combine: Fuses Ranked Lists")]
    public void Combine_FusesRankedLists()
    {
        // Arrange — two result sets with overlapping docs
        var set1 = new TopDocs(3, [new ScoreDoc(1, 1000f), new ScoreDoc(2, 8f), new ScoreDoc(3, 5f)]);
        var set2 = new TopDocs(3, [new ScoreDoc(2, 9f), new ScoreDoc(3, 7f), new ScoreDoc(4, 3f)]);

        // Act
        var fused = RrfQuery.Combine([set1, set2], topN: 10, k: 60);

        // Assert — doc 2 appears in both lists so should have highest RRF score
        // Only the places count: the high score of document 1 does not help it.
        Assert.Equal([2, 3, 1, 4], fused.ScoreDocs.Select(static hit => hit.DocId));
        float[] expected = [1f / 62 + 1f / 61, 1f / 63 + 1f / 62, 1f / 61, 1f / 63];
        Assert.All(fused.ScoreDocs.Zip(expected), static pair => Assert.Equal(pair.Second, pair.First.Score, 6));
        Assert.Equal(4, fused.TotalHits);
    }

    /// <summary>
    /// Verifies the Combine: Empty Inputs Returns Empty scenario.
    /// </summary>
    [Fact(DisplayName = "Combine: Empty Inputs Returns Empty")]
    public void Combine_EmptyInputs_ReturnsEmpty()
    {
        var result = RrfQuery.Combine([], topN: 10);
        Assert.Equal(0, result.TotalHits);
        Assert.Empty(result.ScoreDocs);
        Assert.Empty(RrfQuery.Combine([TopDocs.Empty, TopDocs.Empty], topN: 10).ScoreDocs);
        Assert.Empty(RrfQuery.Combine([new TopDocs(1, [new ScoreDoc(1, 1f)])], topN: 0).ScoreDocs);
    }

    /// <summary>
    /// Verifies the Combine: Respects Top N scenario.
    /// </summary>
    [Fact(DisplayName = "Combine: Respects Top N")]
    public void Combine_RespectsTopN()
    {
        var set1 = new TopDocs(5,
        [
            new ScoreDoc(1, 10f), new ScoreDoc(2, 9f), new ScoreDoc(3, 8f),
            new ScoreDoc(4, 7f), new ScoreDoc(5, 6f)
        ]);

        var fused = RrfQuery.Combine([set1], topN: 3, k: 60);
        Assert.Equal([1, 2, 3], fused.ScoreDocs.Select(static hit => hit.DocId));
        Assert.Equal(5, fused.TotalHits);
    }

    /// <summary>
    /// Verifies the RRF Query: End-to-end Merges Text Queries scenario.
    /// </summary>
    [Fact(DisplayName = "RRF Query: End-to-end Merges Text Queries")]
    public void RrfQuery_EndToEnd_MergesTextQueries()
    {
        // Arrange
        var dir = Path.Combine(_path, nameof(RrfQuery_EndToEnd_MergesTextQueries));
        Directory.CreateDirectory(dir);
        var mmap = new MMapDirectory(dir);

        using (var writer = new IndexWriter(mmap, new IndexWriterConfig()))
        {
            // Doc 0: matches "hello" only
            var doc0 = new LeanDocument();
            doc0.Add(new TextField("title", "hello"));
            doc0.Add(new TextField("body", "greeting"));
            writer.AddDocument(doc0);

            // Doc 1: matches both "hello" and "world"
            var doc1 = new LeanDocument();
            doc1.Add(new TextField("title", "hello world"));
            doc1.Add(new TextField("body", "hello world"));
            writer.AddDocument(doc1);

            // Doc 2: matches "world" only
            var doc2 = new LeanDocument();
            doc2.Add(new TextField("title", "world"));
            doc2.Add(new TextField("body", "earth"));
            writer.AddDocument(doc2);

            writer.Commit();
        }

        using var searcher = new IndexSearcher(mmap);

        var rrf = new RrfQuery(k: 60)
            .Add(new TermQuery("title", "hello"))
            .Add(new TermQuery("body", "world"));

        // Act
        var results = searcher.Search(rrf, 10, TestContext.Current.CancellationToken);

        // Doc 1 is in both lists, so it is first although it is second for "hello".
        Assert.Equal(2, results.TotalHits);
        Assert.Equal([1, 0], results.ScoreDocs.Select(static hit => hit.DocId));
        Assert.Equal([1f / 61 + 1f / 62, 1f / 61], results.ScoreDocs.Select(static hit => hit.Score));
    }

    /// <summary>
    /// Verifies the RRF Query: Equality scenario.
    /// </summary>
    [Fact(DisplayName = "RRF Query: Equality")]
    public void RrfQuery_Equality()
    {
        var q1 = new RrfQuery(60).Add(new TermQuery("f", "a")).Add(new TermQuery("f", "b"));
        var q2 = new RrfQuery(60).Add(new TermQuery("f", "a")).Add(new TermQuery("f", "b"));
        var q3 = new RrfQuery(30).Add(new TermQuery("f", "a"));

        Assert.Equal(q1, q2);
        Assert.NotEqual(q1, q3);
        Assert.Equal(q1.GetHashCode(), q2.GetHashCode());
        Assert.NotEqual(q1, new RrfQuery(30).Add(new TermQuery("f", "a")).Add(new TermQuery("f", "b")));
        Assert.NotEqual(q1, new RrfQuery(60).Add(new TermQuery("f", "a")));
        Assert.NotEqual(q1, new RrfQuery(60).Add(new TermQuery("f", "a")).Add(new TermQuery("f", "c")));
    }
}
