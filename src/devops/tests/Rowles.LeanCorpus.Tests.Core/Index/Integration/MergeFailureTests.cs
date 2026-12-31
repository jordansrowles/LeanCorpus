using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class MergeFailureTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public MergeFailureTests(TestDirectoryFixture fixture) => _fixture = fixture;

    private string SubDir(string name)
    {
        var path = Path.Combine(_fixture.Path, name);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact(DisplayName = "Background merge failure marks writer failed and gates next AddDocument")]
    public async Task BackgroundMergeFailure_MarksWriterFailed()
    {
        var dirPath = SubDir("bg_merge_fail");
        var dir = new MMapDirectory(dirPath);

        // TieredMergePolicy(2) ensures 2+ segments trigger a merge.
        var config = new IndexWriterConfig { MaxBufferedDocs = 1, MergePolicy = new TieredMergePolicy(2), DurableCommits = false };

        using (var writer = new IndexWriter(dir, config))
        {
            // Detachment is asynchronous, so commit the first physical segment
            // before deliberately removing one of its files.
            writer.AddDocument(MakeDoc("doc-0", "hello world first"));
            writer.Commit();

            // The merge starts when doc-1 is flushed or at the commit. The file goes once that commit no longer needs it,
            // and before the merge reads it.
            var seg0Dic = Path.Combine(dirPath, "seg_0.dic");
            Assert.True(File.Exists(seg0Dic), "Expected seg_0.dic to exist before it is removed.");
            using var committed = new ManualResetEventSlim();
            using var observer = writer.RegisterSyncSink((in WriterSyncContext context) =>
            {
                if (context.Point != WriterSyncPoint.MergeStarting)
                    return;
                committed.Wait(TimeSpan.FromSeconds(30));
                File.Delete(seg0Dic);
            });

            writer.AddDocument(MakeDoc("doc-1", "hello world second"));

            // The merge runs on a thread-pool thread, fails because seg_0.dic is missing, and marks the writer failed.
            writer.Commit();
            committed.Set();

            // Wait for the background merge to complete (or fault).
            var task = writer.MergeTask;
            if (task is not null)
            {
                try { await task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken); }
                catch (Exception) { /* expected: merge failed */ }
            }

            // Writer should now be gated.
            var ex = Assert.Throws<InvalidOperationException>(() =>
                writer.AddDocument(MakeDoc("doc-2", "should be gated")));
            Assert.Contains("unusable", ex.Message, StringComparison.OrdinalIgnoreCase);
            var inner = Assert.IsType<FileNotFoundException>(ex.InnerException);
            Assert.Contains("seg_0.dic", inner.Message, StringComparison.Ordinal);
        }
    }

    [Theory(DisplayName = "Background merge that cannot write its output leaves the writer usable and is retried")]
    [InlineData(false, "postings")]
    [InlineData(true, "finalise")]
    public void BackgroundMergeWriteFailure_IsRetried(bool denied, string stage)
    {
        var token = TestContext.Current.CancellationToken;
        var dirPath = SubDir($"bg_merge_retry_{denied}");
        using var dir = new MMapDirectory(dirPath);
        using (var writer = new IndexWriter(dir, new IndexWriterConfig { MergePolicy = new TieredMergePolicy(2) }))
        {
            int failures = 0;
            bool failing = true;
            using var hooks = new WriterTestHooks(writer);
            // Both the finished segment and the commit can start the merge, so more than one attempt may fail.
            hooks.MergeCheckpoint = reached =>
            {
                if (reached != stage || !Volatile.Read(ref failing))
                    return;
                Interlocked.Increment(ref failures);
                throw denied ? new UnauthorizedAccessException("injected") : new IOException("injected: disk full");
            };
            writer.AddDocument(MakeDoc("doc-0", "first"));
            writer.Commit();
            writer.AddDocument(MakeDoc("doc-1", "second"));
            writer.Commit();
            writer.WaitForMerges(token);

            Assert.True(failures > 0);
            Assert.Equal(2, writer.CommittedSegments.Count);
            Assert.Equal(2, Directory.GetFiles(dirPath, "*.seg").Length);
            Assert.Equal(2, Directory.GetFiles(dirPath, "*.dic").Length);

            Volatile.Write(ref failing, false);
            writer.AddDocument(MakeDoc("doc-2", "third"));
            writer.Commit();
            writer.WaitForMerges(token);
            writer.Commit();
            Assert.True(writer.CommittedSegments.Count < 3, "The merge was not tried again.");
        }

        using var searcher = new IndexSearcher(new MMapDirectory(dirPath));
        Assert.Equal(3, searcher.Search(new MatchAllDocsQuery(), 10, token).TotalHits);
    }

    [Fact(DisplayName = "Damaged or missing merge sources are not treated as a failed write")]
    public void DamagedSources_AreNotRetryable()
    {
        Assert.True(MergeScheduler.CouldNotWriteOutput(new IOException()));
        Assert.True(MergeScheduler.CouldNotWriteOutput(new UnauthorizedAccessException()));
        Assert.False(MergeScheduler.CouldNotWriteOutput(new FileNotFoundException()));
        Assert.False(MergeScheduler.CouldNotWriteOutput(new EndOfStreamException()));
        Assert.False(MergeScheduler.CouldNotWriteOutput(new InvalidDataException()));
        Assert.False(MergeScheduler.CouldNotWriteOutput(new OutOfMemoryException()));
    }

    [Fact(DisplayName = "Background merge of fully deleted segments drops them")]
    public void BackgroundMerge_DropsFullyDeletedSegments()
    {
        var token = TestContext.Current.CancellationToken;
        var dirPath = SubDir("bg_merge_dead");
        using var dir = new MMapDirectory(dirPath);
        using (var writer = new IndexWriter(dir, new IndexWriterConfig { MergePolicy = NoMergePolicy.Instance }))
        {
            for (int i = 0; i < 2; i++)
            {
                writer.AddDocument(MakeDoc($"doc-{i}", "text"));
                writer.Commit();
            }
        }
        using (var writer = new IndexWriter(dir, new IndexWriterConfig { MergePolicy = new TieredMergePolicy(2) }))
        {
            writer.DeleteDocuments(new MatchAllDocsQuery());
            writer.Commit();
            writer.WaitForMerges(token);
            Assert.Empty(writer.CommittedSegments);
            writer.Commit();
            Assert.Empty(Directory.GetFiles(dirPath, "seg_*"));
            writer.AddDocument(MakeDoc("doc-9", "text"));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(new MMapDirectory(dirPath));
        Assert.Equal(1, searcher.Search(new MatchAllDocsQuery(), 10, token).TotalHits);
    }

    private static LeanDocument MakeDoc(string id, string body)
    {
        var doc = new LeanDocument();
        doc.Add(new TextField("body", body));
        doc.Add(new StringField("id", id));
        return doc;
    }
}
