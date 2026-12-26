using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Store;

/// <summary>Serialises tests that assert exact deltas on process-wide filesystem counters.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class FileSystemCounterCollection
{
    public const string Name = "Filesystem counters";
}

/// <summary>Tests atomic file publication and temporary-file isolation.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Store)]
[Collection(FileSystemCounterCollection.Name)]
[Scope(TestScope.Mutation)]
public sealed class IndexAtomicFileWriterTests : IDisposable
{
    private readonly string _directory = RepositoryTemporaryStorage.NewPath("tests", "leancorpus_atomic_");

    public IndexAtomicFileWriterTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => TestDirectoryFixture.TryDeleteDirectory(_directory);

    /// <summary>Verifies a legacy fixed-name temporary file is neither used nor overwritten.</summary>
    [Fact(DisplayName = "IndexAtomicFileWriter: Uses Unique Temporary File")]
    public void Write_UsesUniqueTemporaryFile()
    {
        var target = Path.Combine(_directory, "segments_1");
        var legacyTemp = target + ".tmp";
        File.WriteAllText(legacyTemp, "sentinel");

        var temporary = new List<string>();
        for (int i = 0; i < 3; i++)
        {
            IndexAtomicFileWriter.Write(target, durable: false, stream =>
            {
                temporary.Add(Assert.Single(Directory.GetFiles(_directory, "segments_1.*.tmp")));
                stream.Write("published"u8);
            });
        }
        Assert.Equal(3, temporary.Distinct(StringComparer.Ordinal).Count());

        Assert.Equal("published", File.ReadAllText(target));
        Assert.Equal("sentinel", File.ReadAllText(legacyTemp));
        Assert.Empty(Directory.GetFiles(_directory, "segments_1.*.tmp"));
        DirtyFileTracker.Forget(target);
    }

    [Fact(DisplayName = "IndexAtomicFileWriter: Two writes of one file at the same time do not meet")]
    public void Write_DuringAnotherWrite_IsPublishedOnItsOwn()
    {
        var target = Path.Combine(_directory, "segments_3");

        IndexAtomicFileWriter.Write(target, durable: false, stream =>
        {
            stream.Write("outer"u8);
            IndexAtomicFileWriter.Write(target, durable: false, static inner => inner.Write("inner"u8));
            Assert.Equal("inner", File.ReadAllText(target));
        });

        Assert.Equal("outer", File.ReadAllText(target));
        Assert.Equal([target], Directory.GetFiles(_directory));
        DirtyFileTracker.Forget(target);
    }

    [Fact(DisplayName = "Unsaved files: A file written again while it is saved stays unsaved")]
    public void MarkSynced_OfAnOlderVersion_KeepsTheFile()
    {
        var path = Path.Combine(_directory, "seg_0.pos");
        File.WriteAllText(path, "first");
        DirtyFileTracker.MarkWritten(path);
        var first = Assert.Single(DirtyFileTracker.Snapshot(_directory, static _ => true));

        File.WriteAllText(path, "second");
        DirtyFileTracker.MarkWritten(path);
        DirtyFileTracker.MarkSynced(first);

        var second = Assert.Single(DirtyFileTracker.Snapshot(_directory, static _ => true));
        Assert.Equal(first.Path, second.Path);
        Assert.NotEqual(first.Version, second.Version);
        DirtyFileTracker.MarkSynced(second);
        Assert.Empty(DirtyFileTracker.Snapshot(_directory, static _ => true));
    }

    /// <summary>Verifies an already-synchronised atomic publication does not remain dirty.</summary>
    [Fact(DisplayName = "IndexAtomicFileWriter: Durable Publication Clears Exact Dirty Version")]
    public void Write_DurablePublication_ClearsDirtyVersion()
    {
        var target = Path.Combine(_directory, "segments_2");
        var before = Rowles.LeanCorpus.Diagnostics.FileSystemDiagnostics.GetSnapshot();

        IndexAtomicFileWriter.WriteText(target, "published", durable: true);

        var after = Rowles.LeanCorpus.Diagnostics.FileSystemDiagnostics.GetSnapshot();
        Assert.Empty(DirtyFileTracker.Snapshot(_directory, static _ => true));
        // One file flush and one directory sync, each recorded once.
        Assert.Equal(1, after.FileSyncCount - before.FileSyncCount);
        Assert.Equal(1, after.DirectorySyncAttemptCount - before.DirectorySyncAttemptCount);
        Assert.Equal(2, after.SyncOperationCount - before.SyncOperationCount);
        Assert.True(after.SyncElapsedMilliseconds >= before.SyncElapsedMilliseconds);
        // A write that comes after the flushed one is still to be flushed.
        DirtyFileTracker.MarkWritten(target);
        var flushed = Assert.Single(DirtyFileTracker.Snapshot(_directory, static _ => true));
        DirtyFileTracker.MarkWritten(target);
        DirtyFileTracker.MarkSynced(flushed);
        var later = Assert.Single(DirtyFileTracker.Snapshot(_directory, static _ => true));
        Assert.True(later.Version > flushed.Version);
        DirtyFileTracker.MarkSynced(later);
        Assert.Empty(DirtyFileTracker.Snapshot(_directory, static _ => true));
    }
}
