using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search;

/// <summary>Span and interval queries keep their own clauses, and alternatives score alike in any order.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class SpanQueryModelTests(TestDirectoryFixture fixture) : IClassFixture<TestDirectoryFixture>
{
    [Fact(DisplayName = "Span Queries: Changing The Given Array Does Not Change The Query")]
    public void ChangingTheArray_DoesNotChangeTheQuery()
    {
        SpanQuery[] near = [new SpanTermQuery("body", "stone"), new SpanTermQuery("body", "bridge")];
        SpanQuery[] either = [.. near];
        IntervalsSource[] ordered = [new IntervalsTermSource("body", "stone"), new IntervalsTermSource("body", "bridge")];
        IntervalsSource[] unordered = [.. ordered];
        IntervalsSource[] any = [.. ordered];
        object[] queries =
        [
            new SpanNearQuery(near, 0), new SpanOrQuery(either), new IntervalsOrderedSource(0, ordered),
            new IntervalsUnorderedSource(0, unordered), new IntervalsOrSource(any),
        ];
        int[] hashes = [.. queries.Select(static query => query.GetHashCode())];

        near[0] = either[0] = new SpanTermQuery("body", "wood");
        ordered[0] = unordered[0] = any[0] = new IntervalsTermSource("body", "wood");

        Assert.Equal(hashes, queries.Select(static query => query.GetHashCode()));
    }

    [Fact(DisplayName = "Span Or: The Order Of The Words Does Not Change The Scores")]
    public void OrderOfWords_DoesNotChangeScores()
    {
        string path = System.IO.Path.Combine(fixture.Path, "span_or_order");
        System.IO.Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
        {
            foreach (string text in (string[])["stone bridge", "stone wall", "stone path", "wooden bridge", "stone stone house"])
            {
                var document = new LeanDocument();
                document.Add(new TextField("body", text));
                writer.AddDocument(document);
            }

            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        var stone = new SpanTermQuery("body", "stone");
        var bridge = new SpanTermQuery("body", "bridge");
        var first = searcher.Search(new SpanOrQuery(stone, bridge), 10);
        var second = searcher.Search(new SpanOrQuery(bridge, stone), 10);

        Assert.Equal(5, first.TotalHits);
        Assert.Equal(first.ScoreDocs.Select(static hit => hit.DocId), second.ScoreDocs.Select(static hit => hit.DocId));
        foreach (var (left, right) in first.ScoreDocs.Zip(second.ScoreDocs))
            Assert.Equal(left.Score, right.Score, 1e-5f);
        Assert.Equal(0, first.ScoreDocs[0].DocId);
    }
}
