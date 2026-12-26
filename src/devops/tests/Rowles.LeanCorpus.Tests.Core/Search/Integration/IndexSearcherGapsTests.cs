using Rowles.LeanCorpus.Tests.Core.Fixtures;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Search.Searcher;

/// <summary>
/// Gap-coverage tests for <see cref="IndexSearcher"/> targeting branches not yet
/// covered: topN guard, SearchOptions validation, cancellation, timeout,
/// streaming, query-string overloads, BooleanQuery fast path, pattern queries,
/// and query cache hits.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Search)]
public sealed class IndexSearcherGapsTests : IDisposable
{
    private readonly string _dir;

    public IndexSearcherGapsTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "ll_is_");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        TestDirectoryFixture.TryDeleteDirectory(_dir);
    }

    private MMapDirectory BuildIndex(params string[] bodies)
    {
        var mmap = new MMapDirectory(_dir);
        using var writer = new IndexWriter(mmap, new IndexWriterConfig());
        foreach (var body in bodies)
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", body));
            writer.AddDocument(doc);
        }
        writer.Commit();
        return mmap;
    }

    private MMapDirectory EmptyIndex()
    {
        var mmap = new MMapDirectory(_dir);
        using var writer = new IndexWriter(mmap, new IndexWriterConfig());
        writer.Commit();
        return mmap;
    }

    // Guard paths

    [Fact(DisplayName = "IndexSearcher: Search TopN Zero Returns Empty")]
    public void Search_TopNZero_ReturnsEmpty()
    {
        using var dir = BuildIndex("hello world");
        using var searcher = new IndexSearcher(dir);
        var result = searcher.Search(new TermQuery("body", "hello"), 0, TestContext.Current.CancellationToken);
        Assert.Empty(result.ScoreDocs);
    }

    [Fact(DisplayName = "IndexSearcher: Search Empty Index Returns Empty")]
    public void Search_EmptyIndex_ReturnsEmpty()
    {
        using var dir = EmptyIndex();
        using var searcher = new IndexSearcher(dir);
        var result = searcher.Search(new TermQuery("body", "hello"), 10, TestContext.Current.CancellationToken);
        result.AssertDocuments();
    }

    // SearchOptions validation

    [Fact(DisplayName = "IndexSearcher: SearchOptions MaxResultBytes Too Small Throws")]
    public void Search_WithOptions_MaxResultBytesTooSmall_Throws()
    {
        using var dir = BuildIndex("hello");
        using var searcher = new IndexSearcher(dir);
        // topN=10 needs 10 * 12 = 120 bytes; we give only 1.
        var opts = new SearchOptions { MaxResultBytes = 1 };
        Assert.Throws<ArgumentException>(
            () => searcher.Search(new TermQuery("body", "hello"), 10, opts));
    }

    [Fact(DisplayName = "IndexSearcher: SearchOptions Default Returns Results")]
    public void Search_WithOptions_Default_ReturnsResults()
    {
        using var dir = BuildIndex("hello world", "hello mars");
        using var searcher = new IndexSearcher(dir);
        var result = searcher.Search(new TermQuery("body", "hello"), 10, SearchOptions.Default);
        Assert.True(result.TotalHits > 0);
    }

    // Cancellation

    [Fact(DisplayName = "IndexSearcher: Search Pre-Cancelled Token Throws")]
    public void Search_PreCancelledToken_Throws()
    {
        using var dir = BuildIndex("hello");
        using var searcher = new IndexSearcher(dir);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(
            () => searcher.Search(new TermQuery("body", "hello"), 10, cts.Token));
    }

    [Fact(DisplayName = "IndexSearcher: SearchOptions Pre-Cancelled Token Returns Partial")]
    public void Search_WithOptions_PreCancelledToken_ReturnsPartial()
    {
        using var index = SearchIndex.OfTexts("hello world", "hello mars", "hello venus");
        var query = new TermQuery("body", "hello");
        using var cts = new CancellationTokenSource();
        var opts = new SearchOptions { CancellationToken = cts.Token };
        var whole = index.Searcher.Search(query, 10, opts);
        whole.AssertDocuments(0, 1, 2);
        Assert.False(whole.IsPartial);

        cts.Cancel();
        var stopped = index.Searcher.Search(query, 10, opts);
        stopped.AssertDocuments();
        Assert.True(stopped.IsPartial);
    }

    // Timeout

    [Fact(DisplayName = "IndexSearcher: SearchOptions Expired Timeout Returns Partial")]
    public void Search_WithOptions_ExpiredTimeout_ReturnsPartialOrEmpty()
    {
        using var index = SearchIndex.OfTexts("hello world");

        var result = index.Searcher.Search(new TermQuery("body", "hello"), 10, SearchOptions.WithTimeout(TimeSpan.Zero));

        result.AssertDocuments();
        Assert.True(result.IsPartial);
    }

    // SearchStreaming

    [Fact(DisplayName = "IndexSearcher: SearchStreaming Returns Docs In Segment Order")]
    public void SearchStreaming_ReturnsDocs()
    {
        using var index = SearchIndex.OfSegments(null, ["hello world", "goodbye"], ["farewell"], ["hello", "hello hello hello"]);

        var hits = index.Searcher.SearchStreaming(new TermQuery("body", "hello")).ToList();

        // The best of each segment first, but no segment before an earlier one.
        Assert.Equal([0, 4, 3], hits.Select(static hit => hit.DocId));
    }

    [Fact(DisplayName = "IndexSearcher: SearchStreaming Empty Index Yields Nothing")]
    public void SearchStreaming_EmptyIndex_YieldsNothing()
    {
        using var dir = EmptyIndex();
        using var searcher = new IndexSearcher(dir);
        var docs = searcher.SearchStreaming(new TermQuery("body", "hello")).ToList();
        Assert.Empty(docs);
    }

    [Fact(DisplayName = "IndexSearcher: SearchStreaming Pre-Cancelled Token Yields Nothing")]
    public void SearchStreaming_PreCancelledToken_YieldsNothing()
    {
        using var dir = BuildIndex("hello");
        using var searcher = new IndexSearcher(dir);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var opts = new SearchOptions { CancellationToken = cts.Token };
        var docs = searcher.SearchStreaming(new TermQuery("body", "hello"), options: opts).ToList();
        Assert.Empty(docs);
    }

    [Fact(DisplayName = "IndexSearcher: SearchStreaming MaxResultBytes Tiny Yields Nothing")]
    public void SearchStreaming_MaxResultBytesTooSmall_YieldsNothing()
    {
        using var dir = BuildIndex("hello world");
        using var searcher = new IndexSearcher(dir);
        // perSegmentTopN=10 needs 10 * 12 = 120 bytes; budget=1 stops before the first segment.
        var opts = new SearchOptions { MaxResultBytes = 1 };
        var docs = searcher.SearchStreaming(new TermQuery("body", "hello"), perSegmentTopN: 10, options: opts).ToList();
        Assert.Empty(docs);
    }

    // Query string overloads

    [Fact(DisplayName = "IndexSearcher: Search String Overload Returns Results")]
    public void Search_StringOverload_ReturnsResults()
    {
        using var index = SearchIndex.OfTexts("the quick brown fox", "the lazy dog");

        index.Searcher.Search("quick", "body", 10, analyser: null, cancellationToken: TestContext.Current.CancellationToken).AssertDocuments(0);
        index.Searcher.Search("lazy OR fox", "body", 10, analyser: null, cancellationToken: TestContext.Current.CancellationToken).AssertDocuments(0, 1);
    }

    [Fact(DisplayName = "IndexSearcher: Search String With A Cancelled Token Throws")]
    public void Search_StringOverloadWithCancellation_Throws()
    {
        using var index = SearchIndex.OfTexts("the quick brown fox");
        using var cts = new CancellationTokenSource();
        index.Searcher.Search("quick", "body", 10, null, cts.Token).AssertDocuments(0);

        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => index.Searcher.Search("quick", "body", 10, null, cts.Token));
    }

    // Query type dispatchers

    [Fact(DisplayName = "IndexSearcher: BooleanQuery Of One Term Finds What The Term Finds")]
    public void Search_BooleanQueryOfOneTerm_FindsWhatTheTermFinds()
    {
        using var index = SearchIndex.OfTexts("quick brown fox", "lazy dog", "lazy brown dog");
        var term = new TermQuery("body", "brown");
        var query = new BooleanQuery.Builder().Add(term, Occur.Must).Build();

        index.AssertFinds(query, 0, 2);
        Assert.Equal(index.Score(term, 0), index.Score(query, 0));
        Assert.Equal(index.Score(term, 2), index.Score(query, 2));
    }

    [Fact(DisplayName = "IndexSearcher: PrefixQuery Finds Every Word With The Prefix")]
    public void Search_PrefixQuery_FindsEveryWordWithThePrefix()
    {
        using var index = SearchIndex.OfTexts("programming language", "python rocks", "prolog fun");

        index.AssertFinds(new PrefixQuery("body", "pro"), 0, 2);
    }

    [Fact(DisplayName = "IndexSearcher: WildcardQuery Finds Every Word That Fits")]
    public void Search_WildcardQuery_FindsEveryWordThatFits()
    {
        using var index = SearchIndex.OfTexts("jumper cable", "junk", "jumping jacks");

        index.AssertFinds(new WildcardQuery("body", "jump*"), 0, 2);
    }

    [Fact(DisplayName = "IndexSearcher: FuzzyQuery Finds Every Word Within The Distance")]
    public void Search_FuzzyQuery_FindsEveryWordWithinTheDistance()
    {
        using var index = SearchIndex.OfTexts("colour theory", "color wheel", "collar", "colours");

        index.AssertFinds(new FuzzyQuery("body", "colour", 1), 0, 1, 3);
        index.AssertFinds(new FuzzyQuery("body", "colour", 0), 0);
    }

    // Constructor with segment list

    [Fact(DisplayName = "IndexSearcher: Segment List Constructor Returns Same Results")]
    public void SegmentListConstructor_ReturnsSameResults()
    {
        using var dir = new MMapDirectory(_dir);
        using (var writer = new IndexWriter(dir, new IndexWriterConfig { MaxBufferedDocs = 1, MergePolicy = NoMergePolicy.Instance }))
        {
            foreach (string body in new[] { "hello world", "goodbye world", "hello again" })
            {
                var document = new LeanDocument();
                document.Add(new TextField("body", body));
                writer.AddDocument(document);
            }
            writer.Commit();
        }

        using var searcher1 = new IndexSearcher(dir);
        var segments = searcher1.GetSegmentReaders().Select(r => r.Info).ToList();
        Assert.Equal(3, segments.Count);
        var query = new TermQuery("body", "hello");

        using var searcher2 = new IndexSearcher(dir, segments);
        var r1 = searcher1.Search(query, 10, TestContext.Current.CancellationToken);
        var r2 = searcher2.Search(query, 10, TestContext.Current.CancellationToken);
        Assert.Equal([0, 2], r1.ScoreDocs.Select(static hit => hit.DocId).Order());
        Assert.Equal(
            r1.ScoreDocs.Select(static hit => (hit.DocId, hit.Score)),
            r2.ScoreDocs.Select(static hit => (hit.DocId, hit.Score)));

        // Only the segments passed in are searched.
        using var partial = new IndexSearcher(dir, segments.Take(2).ToList());
        Assert.Equal(1, partial.Search(query, 10, TestContext.Current.CancellationToken).TotalHits);
    }

    // Query cache

    [Fact(DisplayName = "IndexSearcher: Query Cache Returns Hit On Repeat Call")]
    public void QueryCache_ReturnsCachedResultOnRepeatCall()
    {
        using var dir = BuildIndex("cache test document");
        var cfg = new IndexSearcherConfig { EnableQueryCache = true, QueryCacheMaxEntries = 16 };
        using var searcher = new IndexSearcher(dir, cfg);
        var query = new TermQuery("body", "cache");

        Assert.Equal(1, searcher.Search(query, 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal((0L, 1L, 1), (searcher.Cache!.Hits, searcher.Cache.Misses, searcher.Cache.Count));

        Assert.Equal(1, searcher.Search(query, 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal((1L, 1L, 1), (searcher.Cache.Hits, searcher.Cache.Misses, searcher.Cache.Count));
    }

    // GetIndexSize

    [Fact(DisplayName = "IndexSearcher: GetIndexSize Returns Non-Zero For Populated Index")]
    public void GetIndexSize_NonEmptyIndex_ReturnsNonZeroBytes()
    {
        using var dir = BuildIndex("some content here");
        using var searcher = new IndexSearcher(dir);
        var size = searcher.GetIndexSize();
        Assert.True(size.TotalSizeBytes > 0);
    }
}
