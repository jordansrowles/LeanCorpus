using System.Collections.Concurrent;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Contains unit tests for Write Lock.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class WriteLockTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;
    public WriteLockTests(TestDirectoryFixture fixture) => _fixture = fixture;

    private string SubDir(string name)
    {
        var path = System.IO.Path.Combine(_fixture.Path, name);
        System.IO.Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>
    /// Verifies the Write Lock: Acquired On Construction scenario.
    /// </summary>
    [Fact(DisplayName = "Write Lock: Acquired On Construction")]
    public void WriteLock_AcquiredOnConstruction()
    {
        var dir = new MMapDirectory(SubDir("lock_acquired"));
        using var writer = new IndexWriter(dir, new IndexWriterConfig());
        Assert.True(File.Exists(Path.Combine(dir.DirectoryPath, "write.lock")));
        // The file is held, not only there.
        Assert.ThrowsAny<IOException>(() => new FileStream(Path.Combine(dir.DirectoryPath, "write.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose());
    }

    /// <summary>
    /// Verifies the Write Lock: Released On Dispose scenario.
    /// </summary>
    [Fact(DisplayName = "Write Lock: Released On Dispose")]
    public void WriteLock_ReleasedOnDispose()
    {
        var dir = new MMapDirectory(SubDir("lock_released"));
        using (var writer = new IndexWriter(dir, new IndexWriterConfig()))
        {
            // lock held
        }
        // After dispose: lock file should be removed
        Assert.False(File.Exists(Path.Combine(dir.DirectoryPath, "write.lock")));
        // Linux lists the open files of the process, also those that were deleted.
        if (OperatingSystem.IsLinux())
        {
            string lockFile = Path.Combine(Path.GetFullPath(dir.DirectoryPath), "write.lock");
            Assert.DoesNotContain(Directory.EnumerateFileSystemEntries("/proc/self/fd"), handle => new FileInfo(handle).LinkTarget?.StartsWith(lockFile, StringComparison.Ordinal) == true);
        }
        using var next = new IndexWriter(dir, new IndexWriterConfig());
    }

    /// <summary>
    /// Verifies the Write Lock: Second Writer Same Directory Throws Write Lock Exception scenario.
    /// </summary>
    [Fact(DisplayName = "Write Lock: Second Writer Same Directory Throws Write Lock Exception")]
    public void WriteLock_SecondWriter_SameDirectory_ThrowsWriteLockException()
    {
        var dir = new MMapDirectory(SubDir("lock_conflict"));
        using var writer1 = new IndexWriter(dir, new IndexWriterConfig());

        Assert.Throws<WriteLockException>(() =>
            new IndexWriter(dir, new IndexWriterConfig()));
    }

    /// <summary>
    /// A writer removes its lock file when it closes. Another that opened the file just before must not take the
    /// removed file for the lock.
    /// </summary>
    [Fact(DisplayName = "Write Lock: Writers opening and closing at the same time never overlap")]
    public void WriteLock_OpeningAndClosingTogether_NeverOverlaps()
    {
        string path = Path.Combine(SubDir("lock_overlap"), "write.lock");
        int held = 0, overlaps = 0, taken = 0;
        long end = Environment.TickCount64 + 1_000;
        var threads = Enumerable.Range(0, 6).Select(_ => new Thread(() =>
        {
            while (Environment.TickCount64 < end)
            {
                Stream writeLock;
                try { writeLock = FileOpenRetry.OpenWriteLock(path); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { continue; }
                if (Interlocked.Increment(ref held) > 1)
                    Interlocked.Increment(ref overlaps);
                Interlocked.Increment(ref taken);
                Thread.SpinWait(300);
                Interlocked.Decrement(ref held);
                FileOpenRetry.ReleaseWriteLock(writeLock, path);
            }
        })).ToArray();
        foreach (var thread in threads)
            thread.Start();
        foreach (var thread in threads)
            thread.Join();

        Assert.True(taken > 0);
        Assert.True(overlaps == 0, $"{overlaps} of {taken} locks were taken while another was held.");
    }

    /// <summary>
    /// Verifies the Write Lock: Failed Second Writer Does Not Release First Writer Lock scenario.
    /// </summary>
    [Fact(DisplayName = "Write Lock: Failed Second Writer Does Not Release First Writer Lock")]
    public void WriteLock_FailedSecondWriter_DoesNotReleaseFirstWriterLock()
    {
        var dir = new MMapDirectory(SubDir("lock_failed_second_writer"));
        using var writer1 = new IndexWriter(dir, new IndexWriterConfig());

        Assert.Throws<WriteLockException>(() => new IndexWriter(dir, new IndexWriterConfig()));

        var doc = new LeanDocument();
        doc.Add(new TextField("body", "first writer still owns lock"));
        writer1.AddDocument(doc);
        writer1.Commit();

        Assert.Throws<WriteLockException>(() => new IndexWriter(dir, new IndexWriterConfig()));
    }

    /// <summary>
    /// Verifies the Write Lock: Stale Lock File Without Handle Does Not Block Writer scenario.
    /// </summary>
    [Fact(DisplayName = "Write Lock: Stale Lock File Without Handle Does Not Block Writer")]
    public void WriteLock_StaleLockFileWithoutHandle_DoesNotBlockWriter()
    {
        var dir = new MMapDirectory(SubDir("lock_stale_file"));
        File.WriteAllText(Path.Combine(dir.DirectoryPath, "write.lock"), "stale");

        using var writer = new IndexWriter(dir, new IndexWriterConfig());
        var doc = new LeanDocument();
        doc.Add(new TextField("body", "stale lock ignored"));
        writer.AddDocument(doc);
        writer.Commit();

        using var searcher = new IndexSearcher(dir);
        Assert.Equal(1, searcher.Search(new TermQuery("body", "stale"), 10, TestContext.Current.CancellationToken).TotalHits);
    }

    /// <summary>
    /// Verifies the Write Lock: Concurrent Writer Construction Allows Exactly One Writer scenario.
    /// </summary>
    [Fact(DisplayName = "Write Lock: Concurrent Writer Construction Allows Exactly One Writer", Timeout = 10_000)]
    public async Task WriteLock_ConcurrentWriterConstruction_AllowsExactlyOneWriter()
    {
        var dir = new MMapDirectory(SubDir("lock_concurrent_construction"));
        var successes = new ConcurrentBag<IndexWriter>();
        var failures = new ConcurrentBag<Exception>();

        var tasks = Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() =>
            {
                try
                {
                    successes.Add(new IndexWriter(dir, new IndexWriterConfig()));
                }
                catch (Exception ex)
                {
                    failures.Add(ex);
                }
            }))
            .ToArray();

        await Task.WhenAll(tasks);

        try
        {
            Assert.Single(successes);
            Assert.Equal(15, failures.Count);
            Assert.All(failures, failure => Assert.IsType<WriteLockException>(failure));
        }
        finally
        {
            foreach (var writer in successes)
                writer.Dispose();
        }
    }

    /// <summary>
    /// Verifies the Write Lock: After First Writer Disposed Second Writer Succeeds scenario.
    /// </summary>
    [Fact(DisplayName = "Write Lock: After First Writer Disposed Second Writer Succeeds")]
    public void WriteLock_AfterFirstWriterDisposed_SecondWriterSucceeds()
    {
        var dir = new MMapDirectory(SubDir("lock_reacquire"));
        using (var writer1 = new IndexWriter(dir, new IndexWriterConfig()))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "hello"));
            writer1.AddDocument(doc);
            writer1.Commit();
        }

        // Should not throw — first writer released the lock
        using var writer2 = new IndexWriter(dir, new IndexWriterConfig());
        Assert.NotNull(writer2);
    }
}
