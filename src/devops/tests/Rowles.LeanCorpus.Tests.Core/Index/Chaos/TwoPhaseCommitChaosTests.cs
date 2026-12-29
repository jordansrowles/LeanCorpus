using FsCheck.Xunit;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;

namespace Rowles.LeanCorpus.Tests.Core.Index;
[Category(TestCategory.Chaos)]
[Area(TestArea.Index)]
[Technique(TestTechnique.PropertyBased)]
public sealed class TwoPhaseCommitChaosTests : IClassFixture<ChaosDirectoryFixture>
{
    private readonly ChaosDirectoryFixture _fixture;

    public TwoPhaseCommitChaosTests(ChaosDirectoryFixture fixture) => _fixture = fixture;

    [Property(DisplayName = "An abandoned PrepareCommit is never published by the next writer")]
    public void AbandonedPrepareCommit_IsNeverPublished(int seed)
    {
        var dir = new MMapDirectory(System.IO.Path.Combine(_fixture.Path, $"twophase_crash_{Guid.NewGuid():N}"));
        var config = new IndexWriterConfig { MaxBufferedDocs = 5 };
        int committed = Math.Abs(seed % 7);

        using (var writer = new IndexWriter(dir, config))
        {
            for (int i = 0; i < committed; i++)
                writer.AddDocument(CreateDoc("body", $"committed {i}"));
            if (committed > 0)
                writer.Commit();
            for (int i = 0; i < 10; i++)
                writer.AddDocument(CreateDoc("body", $"staged {i}"));
            writer.PrepareCommit();
        }

        using (var writer = new IndexWriter(dir, config))
            writer.Commit();

        Assert.Empty(System.IO.Directory.GetFiles(dir.DirectoryPath, "segments_*.pending"));
        if (committed == 0 && !System.IO.Directory.GetFiles(dir.DirectoryPath, "segments_*").Any())
            return;
        using var searcher = new IndexSearcher(dir);
        Assert.Equal(committed, searcher.Search(new TermQuery("body", "committed"), 100, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(0, searcher.Search(new TermQuery("body", "staged"), 100, TestContext.Current.CancellationToken).TotalHits);
    }

    [Theory(DisplayName = "A Rollback whose pending marker cannot be deleted leaves an index that opens")]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void RollbackWithUndeletablePendingMarker_LeavesAnIndexThatOpens(bool earlierCommit, bool compound)
    {
        string path = System.IO.Path.Combine(_fixture.Path, $"twophase_rollback_stuck_{Guid.NewGuid():N}");
        var config = new IndexWriterConfig { UseCompoundFile = compound };
        if (earlierCommit)
        {
            using var first = new IndexWriter(new MMapDirectory(path), config);
            first.AddDocument(CreateDoc("body", "committed"));
            first.Commit();
        }

        using (var writer = new IndexWriter(new MMapDirectory(path), config))
        {
            writer.AddDocument(CreateDoc("body", "staged"));
            writer.PrepareCommit();
            // Every delete of the marker fails, including the retries.
            var rules = Enumerable.Range(1, 60)
                .Select(attempt => new StorageRule(FileOperation.Delete, StorageEffect.Fail, ".pending", attempt))
                .ToArray();
            using (new StorageFaultPlan(path, rules))
                writer.Rollback();

            Assert.False(writer.HasPreparedCommit);
            Assert.NotEmpty(System.IO.Directory.GetFiles(path, "segments_*.pending"));
        }

        using (var writer = new IndexWriter(new MMapDirectory(path), config))
        {
            writer.AddDocument(CreateDoc("body", "later"));
            writer.Commit();
        }

        Assert.Empty(System.IO.Directory.GetFiles(path, "segments_*.pending"));
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(earlierCommit ? 1 : 0, searcher.Search(new TermQuery("body", "committed"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(0, searcher.Search(new TermQuery("body", "staged"), 10, TestContext.Current.CancellationToken).TotalHits);
        Assert.Equal(1, searcher.Search(new TermQuery("body", "later"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    [Property(DisplayName = "Rollback followed by Commit produces consistent state")]
    public void RollbackThenCommit_KeepsOnlyTheLaterDocument(int seed)
    {
        var dir = new MMapDirectory(System.IO.Path.Combine(_fixture.Path, $"twophase_rb_{seed}_{Guid.NewGuid():N}"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig { MaxBufferedDocs = 3 });

        writer.AddDocument(CreateDoc("body", "rolled back"));
        writer.PrepareCommit();
        writer.Rollback();

        writer.AddDocument(CreateDoc("body", "after rollback"));
        writer.Commit();

        Assert.False(writer.HasPreparedCommit);
        using var searcher = new IndexSearcher(dir);
        Assert.Equal((0, 1), (searcher.Count(new TermQuery("body", "rolled")), searcher.Count(new TermQuery("body", "after"))));
    }

    private static LeanDocument CreateDoc(string field, string value)
    {
        var doc = new LeanDocument();
        doc.Add(new TextField(field, value));
        return doc;
    }
}
