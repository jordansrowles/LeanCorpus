using System.Diagnostics;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Simd;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Highlighting;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Search.Suggestions;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Performance;

/// <summary>
/// Contains unit tests for Allocation Profile.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public class AllocationProfileTest : IDisposable
{
    private readonly string _path;
    private readonly MMapDirectory _dir;
    private readonly IndexSearcher _searcher;
    private readonly ITestOutputHelper _output;

    public AllocationProfileTest(ITestOutputHelper output)
    {
        _output = output;
        _path = RepositoryTemporaryStorage.NewPath("tests", "leancorpus-alloc-");
        Directory.CreateDirectory(_path);
        _dir = new MMapDirectory(_path);

        using var writer = new IndexWriter(_dir, new IndexWriterConfig { MaxBufferedDocs = 10000, RamBufferSizeMB = 256 });
        for (int i = 0; i < 10_000; i++)
        {
            var doc = new LeanDocument();
            doc.Add(new StringField("id", i.ToString()));
            var kw = (i % 3) switch { 0 => "search", 1 => "vector", _ => "performance" };
            doc.Add(new TextField("body", $"doc {i} {kw} benchmark dotnet segment index bm25 retrieval latency throughput memory mapped files"));
            writer.AddDocument(doc);
        }
        writer.Commit();
        _searcher = new IndexSearcher(_dir);
    }

    public void Dispose()
    {
        _searcher.Dispose();
        if (Directory.Exists(_path)) Directory.Delete(_path, true);
    }

    /// <summary>
    /// Verifies the Term Query: Allocation Per Query Under 5 KB scenario.
    /// </summary>
    [Fact(DisplayName = "Term Query: Allocation Per Query Under 5 KB")]
    public void TermQuery_AllocationPerQuery_Under5KB()
    {
        for (int w = 0; w < 50; w++) _searcher.Search(new TermQuery("body", "search"), 25, TestContext.Current.CancellationToken);

        GC.Collect(2, GCCollectionMode.Forced, true, true);
        long before = GC.GetAllocatedBytesForCurrentThread();

        const int iterations = 1000;
        for (int q = 0; q < iterations; q++)
            _searcher.Search(new TermQuery("body", "search"), 25, TestContext.Current.CancellationToken);

        long totalAlloc = GC.GetAllocatedBytesForCurrentThread() - before;
        long perQuery = totalAlloc / iterations;

        _output.WriteLine($"TermQuery: {perQuery} B/query, total {totalAlloc / 1024.0:F1} KB for {iterations} queries");
        Assert.True(perQuery < 5120, $"TermQuery allocates {perQuery} B/query (expected < 5120)");
        // The searches that were measured found something.
        Assert.Equal(3334, _searcher.Count(new TermQuery("body", "search")));
        Assert.Equal(25, _searcher.Search(new TermQuery("body", "search"), 25, TestContext.Current.CancellationToken).ScoreDocs.Length);
    }

    /// <summary>
    /// Verifies the Boolean Query: Allocation Per Query Under 20 KB scenario.
    /// </summary>
    [Fact(DisplayName = "Boolean Query: Allocation Per Query Under 20 KB")]
    public void BooleanQuery_AllocationPerQuery_Under20KB()
    {
        var warmBq = new BooleanQuery.Builder()
            .Add(new TermQuery("body", "search"), Occur.Must)
            .Add(new TermQuery("body", "benchmark"), Occur.Must)
            .Build();
        for (int w = 0; w < 50; w++)
            _searcher.Search(warmBq, 25, TestContext.Current.CancellationToken);

        GC.Collect(2, GCCollectionMode.Forced, true, true);
        long before = GC.GetAllocatedBytesForCurrentThread();

        const int iterations = 1000;
        for (int q = 0; q < iterations; q++)
        {
            var bq = new BooleanQuery.Builder()
                .Add(new TermQuery("body", "search"), Occur.Must)
                .Add(new TermQuery("body", "benchmark"), Occur.Must)
                .Build();
            _searcher.Search(bq, 25, TestContext.Current.CancellationToken);
        }

        long totalAlloc = GC.GetAllocatedBytesForCurrentThread() - before;
        long perQuery = totalAlloc / iterations;

        _output.WriteLine($"BooleanQuery: {perQuery} B/query, total {totalAlloc / 1024.0:F1} KB for {iterations} queries");
        Assert.True(perQuery < 20480, $"BooleanQuery allocates {perQuery} B/query (expected < 20480)");
        // The searches that were measured found something.
        Assert.Equal(3334, _searcher.Count(warmBq));
        Assert.Equal(25, _searcher.Search(warmBq, 25, TestContext.Current.CancellationToken).ScoreDocs.Length);
    }

    /// <summary>
    /// Verifies the Phrase Query: Allocation Per Query Under 20 KB scenario.
    /// </summary>
    [Fact(DisplayName = "Phrase Query: Allocation Per Query Under 20 KB")]
    public void PhraseQuery_AllocationPerQuery_Under20KB()
    {
        for (int w = 0; w < 50; w++) _searcher.Search(new PhraseQuery("body", "dotnet", "segment"), 25, TestContext.Current.CancellationToken);

        GC.Collect(2, GCCollectionMode.Forced, true, true);
        long before = GC.GetAllocatedBytesForCurrentThread();

        const int iterations = 1000;
        for (int q = 0; q < iterations; q++)
            _searcher.Search(new PhraseQuery("body", "dotnet", "segment"), 25, TestContext.Current.CancellationToken);

        long totalAlloc = GC.GetAllocatedBytesForCurrentThread() - before;
        long perQuery = totalAlloc / iterations;

        _output.WriteLine($"PhraseQuery: {perQuery} B/query, total {totalAlloc / 1024.0:F1} KB for {iterations} queries");
        Assert.True(perQuery < 20480, $"PhraseQuery allocates {perQuery} B/query (expected < 20480)");
        // The searches that were measured found something.
        Assert.Equal(10000, _searcher.Count(new PhraseQuery("body", "dotnet", "segment")));
        Assert.Equal(25, _searcher.Search(new PhraseQuery("body", "dotnet", "segment"), 25, TestContext.Current.CancellationToken).ScoreDocs.Length);
    }

    /// <summary>
    /// Verifies the Wildcard Query: Allocation Per Query Under 100 KB scenario.
    /// </summary>
    [Fact(DisplayName = "Wildcard Query: Allocation Per Query Under 100 KB")]
    public void WildcardQuery_AllocationPerQuery_Under100KB()
    {
        for (int w = 0; w < 50; w++) _searcher.Search(new WildcardQuery("body", "search*"), 25, TestContext.Current.CancellationToken);

        GC.Collect(2, GCCollectionMode.Forced, true, true);
        long before = GC.GetAllocatedBytesForCurrentThread();

        const int iterations = 1000;
        for (int q = 0; q < iterations; q++)
            _searcher.Search(new WildcardQuery("body", "search*"), 25, TestContext.Current.CancellationToken);

        long totalAlloc = GC.GetAllocatedBytesForCurrentThread() - before;
        long perQuery = totalAlloc / iterations;

        _output.WriteLine($"WildcardQuery: {perQuery} B/query, total {totalAlloc / 1024.0:F1} KB for {iterations} queries");
        Assert.True(perQuery < 102400, $"WildcardQuery allocates {perQuery} B/query (expected < 100KB)");
        // The searches that were measured found something.
        Assert.Equal(3334, _searcher.Count(new WildcardQuery("body", "search*")));
        Assert.Equal(25, _searcher.Search(new WildcardQuery("body", "search*"), 25, TestContext.Current.CancellationToken).ScoreDocs.Length);
    }

    /// <summary>
    /// Verifies the Fuzzy Query: Allocation Per Query Under 100 KB scenario.
    /// </summary>
    [Fact(DisplayName = "Fuzzy Query: Allocation Per Query Under 100 KB")]
    public void FuzzyQuery_AllocationPerQuery_Under100KB()
    {
        for (int w = 0; w < 50; w++) _searcher.Search(new FuzzyQuery("body", "serch"), 25, TestContext.Current.CancellationToken);

        GC.Collect(2, GCCollectionMode.Forced, true, true);
        long before = GC.GetAllocatedBytesForCurrentThread();

        const int iterations = 1000;
        for (int q = 0; q < iterations; q++)
            _searcher.Search(new FuzzyQuery("body", "serch"), 25, TestContext.Current.CancellationToken);

        long totalAlloc = GC.GetAllocatedBytesForCurrentThread() - before;
        long perQuery = totalAlloc / iterations;

        _output.WriteLine($"FuzzyQuery: {perQuery} B/query, total {totalAlloc / 1024.0:F1} KB for {iterations} queries");
        Assert.True(perQuery < 102400, $"FuzzyQuery allocates {perQuery} B/query (expected < 100KB)");
        // The searches that were measured found something.
        Assert.Equal(3334, _searcher.Count(new FuzzyQuery("body", "serch")));
        Assert.Equal(25, _searcher.Search(new FuzzyQuery("body", "serch"), 25, TestContext.Current.CancellationToken).ScoreDocs.Length);
    }

    /// <summary>
    /// Verifies the Indexing 10 K: Allocation Under 50 MB scenario.
    /// </summary>
    [Fact(DisplayName = "Indexing 10 K: Allocation Under 50 MB")]
    public void Indexing10K_AllocationUnder50MB()
    {
        var testPath = RepositoryTemporaryStorage.NewPath("tests", "leancorpus-idx-alloc-");
        Directory.CreateDirectory(testPath);

        try
        {
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            long before = GC.GetAllocatedBytesForCurrentThread();

            var testDir = new MMapDirectory(testPath);
            using var writer = new IndexWriter(testDir, new IndexWriterConfig { MaxBufferedDocs = 10000, RamBufferSizeMB = 256 });
            for (int i = 0; i < 10_000; i++)
            {
                var doc = new LeanDocument();
                doc.Add(new StringField("id", i.ToString()));
                doc.Add(new TextField("body", $"doc {i} search benchmark dotnet segment index bm25"));
                writer.AddDocument(doc);
            }
            writer.Commit();

            long totalAlloc = GC.GetAllocatedBytesForCurrentThread() - before;
            double mb = totalAlloc / 1024.0 / 1024.0;

            _output.WriteLine($"Indexing 10K: {mb:F1} MB total allocation");
            using var searcher = new IndexSearcher(testDir);
            Assert.Equal(10_000, searcher.Count(new TermQuery("body", "benchmark")));
            Assert.True(mb < 50, $"Indexing 10K docs allocates {mb:F1} MB (expected < 50 MB)");
        }
        finally
        {
            if (Directory.Exists(testPath)) Directory.Delete(testPath, true);
        }
    }
}
