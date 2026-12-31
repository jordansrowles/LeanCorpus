using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Indexing;
using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos;

/// <summary>What a writer does after the system could not force something to disk. It may report that only once.</summary>
[Category(TestCategory.Chaos)]
[Area(TestArea.Index)]
public sealed class CommitSyncFailureTests(ChaosDirectoryFixture fixture) : IClassFixture<ChaosDirectoryFixture>
{
    [Theory(DisplayName = "Commit: A writer that could not force a file or folder to disk stops, and does not report success later")]
    [InlineData(nameof(FileOperation.SyncFile), ".pos", 1, false)]
    [InlineData(nameof(FileOperation.SyncFile), ".pos", 1, true)]
    [InlineData(nameof(FileOperation.SyncDirectory), "", 1, false)]
    [InlineData(nameof(FileOperation.SyncDirectory), "", 1, true)]
    [InlineData(nameof(FileOperation.SyncDirectory), "", 2, false)]
    [InlineData(nameof(FileOperation.SyncDirectory), "", 2, true)]
    public void FailedSync_StopsTheWriter(string operation, string suffix, int occurrence, bool prepared)
    {
        string root = NewIndex();
        using (new StorageFaultPlan(root, new StorageRule(Enum.Parse<FileOperation>(operation), StorageEffect.Fail, suffix, occurrence)))
        {
            var writer = new IndexWriter(new MMapDirectory(root), ChaosIndexes.Config());
            ChaosIndexes.Add(writer, "second");
            Assert.Throws<DiskSyncException>(prepared ? writer.PrepareCommit : writer.Commit);

            Assert.True(writer.IsFaulted);
            Assert.Throws<DiskSyncException>(writer.Commit);
            Assert.Throws<DiskSyncException>(writer.PrepareCommit);
            var refused = Assert.Throws<InvalidOperationException>(() => ChaosIndexes.Add(writer, "third"));
            Assert.IsType<DiskSyncException>(refused.InnerException);
            Assert.Null(Record.Exception(writer.Dispose));
        }

        // Only a marker whose folder could not be forced to disk can still be there, with all its files.
        bool written = occurrence == 2 && !prepared;
        Assert.Equal(written ? 2 : 1, ChaosIndexes.Generation(root));
        Assert.Equal(written ? 1 : 0, ChaosIndexes.Hits(root, "second"));

        using (var writer = new IndexWriter(new MMapDirectory(root), ChaosIndexes.Config()))
        {
            ChaosIndexes.Add(writer, "third");
            writer.Commit();
        }

        Assert.Equal(1, ChaosIndexes.Hits(root, "first"));
        Assert.Equal(1, ChaosIndexes.Hits(root, "third"));
    }

    [Theory(DisplayName = "Commit: A file that could not be opened to force it to disk is tried again by the next commit")]
    [InlineData(false)]
    [InlineData(true)]
    public void FileThatCannotBeOpened_IsTriedAgain(bool prepared)
    {
        string root = NewIndex();
        using (var plan = new StorageFaultPlan(root, new StorageRule(FileOperation.SyncFile, StorageEffect.Deny, ".pos")))
        using (var writer = new IndexWriter(new MMapDirectory(root), ChaosIndexes.Config()))
        {
            ChaosIndexes.Add(writer, "second");
            Assert.Throws<UnauthorizedAccessException>(prepared ? writer.PrepareCommit : writer.Commit);
            Assert.False(writer.IsFaulted);
            Assert.Equal(0, ChaosIndexes.Hits(root, "second"));

            writer.Commit();
            Assert.Equal(2, plan.HitCount(0));
        }

        Assert.Equal(1, ChaosIndexes.Hits(root, "first"));
        Assert.Equal(1, ChaosIndexes.Hits(root, "second"));
    }

    private string NewIndex()
    {
        string root = Directory.CreateDirectory(Path.Combine(fixture.Path, Guid.NewGuid().ToString("N"))).FullName;
        Assert.Equal(1, ChaosIndexes.Create(root, ChaosIndexes.Config(), "first"));
        return root;
    }
}
