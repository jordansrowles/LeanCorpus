using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Search.Integration;

/// <summary>Sorted pages of the queries that work over a whole index: block joins, combined rankings and similar documents.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class SortedCombinedQueryTests : IClassFixture<SortedCombinedQueryTests.Shelves>
{
    private const int Blocks = 20_000;
    private readonly IndexSearcher _searcher;

    public SortedCombinedQueryTests(Shelves shelves) => _searcher = shelves.Searcher;

    public static TheoryData<string> Kinds => ["join", "fusion", "similar"];

    [Theory(DisplayName = "Sorted combined queries: every page has the right documents in the right order")]
    [MemberData(nameof(Kinds))]
    public void Pages_MatchAFullSort(string kind)
    {
        Query query = CreateQuery(kind);
        var all = _searcher.Search(query, int.MaxValue);
        SortField[] sorts = [SortField.Int64("price"), SortField.DocId];
        Assert.InRange(all.TotalHits, 31, 2 * Blocks);
        int[] expected = [.. all.ScoreDocs
            .OrderBy(hit => long.Parse(_searcher.GetStoredFields(hit.DocId)["price"][0], System.Globalization.CultureInfo.InvariantCulture))
            .ThenBy(static hit => hit.DocId)
            .Select(static hit => hit.DocId)
            .Take(30)];

        var first = _searcher.Search(query, 10, sorts);
        var second = _searcher.SearchAfter(first.ScoreDocs[^1], query, 10, sorts);
        var third = _searcher.SearchAfter(second.ScoreDocs[^1], query, 10, sorts);

        Assert.Equal(all.TotalHits, first.TotalHits);
        Assert.Equal(expected, first.ScoreDocs.Concat(second.ScoreDocs).Concat(third.ScoreDocs).Select(static hit => hit.DocId));
        var scores = all.ScoreDocs.ToDictionary(static hit => hit.DocId, static hit => hit.Score);
        Assert.All(first.ScoreDocs, hit => Assert.Equal(scores[hit.DocId], hit.Score));
    }

    [Fact(DisplayName = "Sorted combined queries: a small page of a block join takes little memory")]
    public void SmallPage_TakesLittleMemory()
    {
        var query = CreateQuery("join");
        SortField[] sorts = [SortField.Int64("price"), SortField.DocId];
        _searcher.Search(query, 10, sorts);

        long before = GC.GetAllocatedBytesForCurrentThread();
        _searcher.Search(query, 10, sorts);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // One result for every document of the index would be more than 300 KB.
        Assert.InRange(allocated, 0, 60_000);
    }

    [Theory(DisplayName = "Sorting: a whole number field sorts the same as floating-point numbers")]
    [InlineData("price")]
    [InlineData("pages")]
    public void NumericSort_ReadsWholeNumberFields(string field)
    {
        var query = new TermQuery("shelf", "3");

        var whole = _searcher.Search(query, 50, [SortField.Int64(field), SortField.DocId]);
        var floating = _searcher.Search(query, 50, [SortField.Numeric(field), SortField.DocId]);

        Assert.Equal(whole.ScoreDocs.Select(static hit => hit.DocId), floating.ScoreDocs.Select(static hit => hit.DocId));
        Assert.NotEqual(whole.ScoreDocs.Select(static hit => hit.DocId).Order(), whole.ScoreDocs.Select(static hit => hit.DocId));
    }

    private static Query CreateQuery(string kind) => kind switch
    {
        "join" => new BlockJoinQuery(new TermQuery("text", "harbour")),
        "fusion" => new RrfQuery().Add(new TermQuery("shelf", "3")).Add(new TermQuery("shelf", "5")),
        "similar" => new MoreLikeThisQuery(1, ["subject"], new MoreLikeThisParameters { MinDocFreq = 1, MinTermFreq = 1, MinWordLength = 1 }),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public sealed class Shelves : IDisposable
    {
        private readonly TestDirectoryFixture _files = new();
        private readonly MMapDirectory _directory;

        public Shelves()
        {
            _directory = new MMapDirectory(_files.Path);
            using (var writer = new IndexWriter(_directory, new IndexWriterConfig { DurableCommits = false, MaxBufferedDocs = 15_000, StoreTermVectors = true, Schema = FieldUsageSchemas.SortAndFacet }))
            {
                for (int i = 0; i < Blocks; i++)
                {
                    var chapter = new LeanDocument();
                    chapter.Add(new TextField("text", i % 2 == 0 ? "the harbour at Whitby" : "the moors above Haworth"));
                    var book = new LeanDocument();
                    book.Add(new StringField("shelf", $"{i % 7}", stored: true));
                    book.Add(new Int64Field("price", i * 7_919L % 1_000, stored: true));
                    book.Add(new TextField("subject", i % 5 == 0 ? "sailing" : "walking"));
                    book.Add(new Int64Field("pages", i * 6_101L % 900, stored: false));
                    writer.AddDocumentBlock([chapter, book]);
                }

                writer.Commit();
            }

            Searcher = new IndexSearcher(_directory);
        }

        public IndexSearcher Searcher { get; }

        public void Dispose()
        {
            Searcher.Dispose();
            _directory.Dispose();
            _files.Dispose();
        }
    }
}
