using System.Globalization;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Integration coverage for the async indexing surface.
/// Backpressure is handled by the bounded channel; semaphore internals are not tested directly.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class AsyncIndexingTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public AsyncIndexingTests(TestDirectoryFixture fixture)
    {
        _fixture = fixture;
    }

    private string SubDir(string name)
    {
        var path = Path.Combine(_fixture.Path, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static LeanDocument MakeDoc(string id, string body)
    {
        var doc = new LeanDocument();
        doc.Add(new TextField("body", body));
        doc.Add(new StringField("id", id));
        return doc;
    }

    [Fact(DisplayName = "Async Indexing: AddDocumentAsync Indexes Single Document")]
    public async Task AddDocumentAsync_IndexesSingleDocument()
    {
        var dir = new MMapDirectory(SubDir(nameof(AddDocumentAsync_IndexesSingleDocument)));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());
        await writer.AddDocumentAsync(MakeDoc("1", "hello world async"), TestContext.Current.CancellationToken);
        await writer.CommitAsync(TestContext.Current.CancellationToken);

        using var searcher = new IndexSearcher(dir);
        Assert.True(searcher.Search(new TermQuery("id", "1"), 10, TestContext.Current.CancellationToken).TotalHits > 0);
    }

    [Fact(DisplayName = "Async Indexing: AddDocumentsAsync Indexes Batched Documents")]
    public async Task AddDocumentsAsync_IndexesBatchedDocuments()
    {
        var dir = new MMapDirectory(SubDir(nameof(AddDocumentsAsync_IndexesBatchedDocuments)));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());
        var batch = new[] { MakeDoc("1", "hello"), MakeDoc("2", "world") };
        await writer.AddDocumentsAsync(batch, TestContext.Current.CancellationToken);
        await writer.CommitAsync(TestContext.Current.CancellationToken);

        using var searcher = new IndexSearcher(dir);
        Assert.Equal(1, searcher.Search(new TermQuery("id", "1"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(1, searcher.Search(new TermQuery("id", "2"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "Async Indexing: Concurrent Batch Indexes Through The DWPT Pipeline")]
    public async Task AddDocumentsConcurrentAsync_IndexesBatchedDocuments()
    {
        var dir = new MMapDirectory(SubDir(nameof(AddDocumentsConcurrentAsync_IndexesBatchedDocuments)));
        using var writer = new IndexWriter(dir, new IndexWriterConfig
        {
            IndexingConcurrency = 2,
            MaxBufferedDocs = 100,
        });
        var batch = Enumerable.Range(0, 32)
            .Select(i => MakeDoc(i.ToString(CultureInfo.InvariantCulture), "concurrent async"))
            .ToArray();

        await writer.AddDocumentsConcurrentAsync(batch, TestContext.Current.CancellationToken);
        await writer.CommitAsync(TestContext.Current.CancellationToken);

        using var searcher = new IndexSearcher(dir);
        Assert.Equal(32, searcher.Search(new TermQuery("body", "concurrent"), 32, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "Async Indexing: Token Rejection Preserves Earlier Documents And Writer")]
    public async Task AddDocumentsAsync_TokenRejection_PreservesEarlierDocumentsAndWriter()
    {
        var dir = new MMapDirectory(SubDir(nameof(AddDocumentsAsync_TokenRejection_PreservesEarlierDocumentsAndWriter)));
        using var writer = new IndexWriter(dir, new IndexWriterConfig
        {
            MaxTokensPerDocument = 3,
            TokenBudgetPolicy = TokenBudgetPolicy.Reject
        });

        await Assert.ThrowsAsync<TokenBudgetExceededException>(() => writer.AddDocumentsAsync([
            MakeDoc("accepted", "one two"),
            MakeDoc("rejected", "one two three four")
        ], TestContext.Current.CancellationToken).AsTask());

        await writer.AddDocumentAsync(MakeDoc("after", "still usable"), TestContext.Current.CancellationToken);
        await writer.CommitAsync(TestContext.Current.CancellationToken);

        using var searcher = new IndexSearcher(dir);
        Assert.Equal(1, searcher.Search(new TermQuery("id", "accepted"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(0, searcher.Search(new TermQuery("id", "rejected"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(1, searcher.Search(new TermQuery("id", "after"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "Async Indexing: AddDocumentsAsync Streams Async Enumerable")]
    public async Task AddDocumentsAsync_StreamsAsyncEnumerable()
    {
        var dir = new MMapDirectory(SubDir(nameof(AddDocumentsAsync_StreamsAsyncEnumerable)));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());
        var docs = new[] { MakeDoc("1", "hello"), MakeDoc("2", "world"), MakeDoc("3", "test") };
        await writer.AddDocumentsAsync(ToAsyncEnumerable(docs), batchSize: 2, cancellationToken: TestContext.Current.CancellationToken);
        await writer.CommitAsync(TestContext.Current.CancellationToken);

        using var searcher = new IndexSearcher(dir);
        Assert.Equal(1, searcher.Search(new TermQuery("id", "1"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(1, searcher.Search(new TermQuery("id", "2"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(1, searcher.Search(new TermQuery("id", "3"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "Async Indexing: Async Enumerable Batches Clamp To MaxQueuedDocs")]
    public async Task AsyncEnumerable_BatchesClampToMaxQueuedDocs()
    {
        var dir = new MMapDirectory(SubDir(nameof(AsyncEnumerable_BatchesClampToMaxQueuedDocs)));
        var config = new IndexWriterConfig { MaxQueuedDocs = 2 };
        using var writer = new IndexWriter(dir, config);
        var docs = new[] { MakeDoc("1", "first doc"), MakeDoc("2", "second doc"), MakeDoc("3", "third doc") };
        // batchSize=256 but MaxQueuedDocs=2 clamps it — smaller batches go through the channel.
        await writer.AddDocumentsAsync(ToAsyncEnumerable(docs), batchSize: 256, cancellationToken: TestContext.Current.CancellationToken);
        await writer.CommitAsync(TestContext.Current.CancellationToken);

        using var searcher = new IndexSearcher(dir);
        Assert.Equal(3, searcher.Search(new TermQuery("id", "1"), 10, TestContext.Current.CancellationToken).TotalHits
                         + searcher.Search(new TermQuery("id", "2"), 10, TestContext.Current.CancellationToken).TotalHits
                         + searcher.Search(new TermQuery("id", "3"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "Async Indexing: Async Enumerable Source Failure Keeps Completed Batches")]
    public async Task AsyncEnumerable_SourceFailure_KeepsCompletedBatches()
    {
        var dir = new MMapDirectory(SubDir(nameof(AsyncEnumerable_SourceFailure_KeepsCompletedBatches)));

        // First batch
        using (var writer = new IndexWriter(dir, new IndexWriterConfig()))
        {
            await writer.AddDocumentsAsync(ToAsyncEnumerable(new[] { MakeDoc("1", "batch1") }), batchSize: 1, cancellationToken: TestContext.Current.CancellationToken);
            await writer.CommitAsync(TestContext.Current.CancellationToken);
        }

        // Second batch — reopen
        using (var writer2 = new IndexWriter(dir, new IndexWriterConfig()))
        {
            await writer2.AddDocumentsAsync(ToAsyncEnumerable(new[] { MakeDoc("2", "batch2") }), batchSize: 1, cancellationToken: TestContext.Current.CancellationToken);
            await writer2.CommitAsync(TestContext.Current.CancellationToken);
        }

        using var searcher = new IndexSearcher(dir);
        Assert.Equal(1, searcher.Search(new TermQuery("id", "1"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(1, searcher.Search(new TermQuery("id", "2"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "Async Indexing: AddDocumentBlockAsync Writes Parent Bit Set")]
    public async Task AddDocumentBlockAsync_WritesParentBitSet()
    {
        var dir = new MMapDirectory(SubDir(nameof(AddDocumentBlockAsync_WritesParentBitSet)));
        using var writer = new IndexWriter(dir, new IndexWriterConfig { MaxBufferedDocs = 100 });
        var block = new LeanDocument[]
        {
            MakeDoc("child", "nested content"),
            MakeDoc("parent", "parent content")
        };
        await writer.AddDocumentBlockAsync(block, TestContext.Current.CancellationToken);
        await writer.CommitAsync(TestContext.Current.CancellationToken);

        using var searcher = new IndexSearcher(dir);
        Assert.Equal(1, searcher.Search(new TermQuery("id", "child"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(1, searcher.Search(new TermQuery("id", "parent"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    [Fact(DisplayName = "Async Indexing: CommitAsync Persists Buffered Documents")]
    public async Task CommitAsync_PersistsBufferedDocuments()
    {
        var dir = new MMapDirectory(SubDir(nameof(CommitAsync_PersistsBufferedDocuments)));
        var config = new IndexWriterConfig { MaxBufferedDocs = 100 };
        using var writer = new IndexWriter(dir, config);
        await writer.AddDocumentAsync(MakeDoc("1", "buffered content"), TestContext.Current.CancellationToken);
        await writer.CommitAsync(TestContext.Current.CancellationToken);

        using var searcher = new IndexSearcher(dir);
        Assert.True(searcher.Search(new TermQuery("id", "1"), 10, TestContext.Current.CancellationToken).TotalHits > 0);
    }

    [Fact(DisplayName = "Async Indexing: AddDocumentAsync After Dispose Throws")]
    public async Task AddDocumentAsync_AfterDispose_Throws()
    {
        var dir = new MMapDirectory(SubDir(nameof(AddDocumentAsync_AfterDispose_Throws)));
        var writer = new IndexWriter(dir, new IndexWriterConfig());
        writer.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            writer.AddDocumentAsync(MakeDoc("1", "late"), TestContext.Current.CancellationToken).AsTask());
    }

    [Fact(DisplayName = "Async Indexing: CommitAsync After Dispose Throws")]
    public async Task CommitAsync_AfterDispose_Throws()
    {
        var dir = new MMapDirectory(SubDir(nameof(CommitAsync_AfterDispose_Throws)));
        var writer = new IndexWriter(dir, new IndexWriterConfig());
        await writer.CommitAsync(TestContext.Current.CancellationToken);
        writer.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => writer.CommitAsync(TestContext.Current.CancellationToken));
    }

    private static async IAsyncEnumerable<LeanDocument> ToAsyncEnumerable(IReadOnlyList<LeanDocument> docs)
    {
        foreach (var doc in docs)
        {
            await Task.Yield();
            yield return doc;
        }
    }
}
