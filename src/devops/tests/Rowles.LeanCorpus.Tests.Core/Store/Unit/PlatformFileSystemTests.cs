using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Store;

/// <summary>Validates platform error classification and versioned dirty-file tracking.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Store)]
[Scope(TestScope.Mutation)]
public sealed class PlatformFileSystemTests
{
    [Theory(DisplayName = "Windows filesystem: retries only transient sharing errors")]
    [InlineData(unchecked((int)0x80070020), true)]
    [InlineData(unchecked((int)0x80070021), true)]
    [InlineData(unchecked((int)0x8007012F), true)]
    [InlineData(unchecked((int)0x80070005), false)]
    [InlineData(unchecked((int)0x80070002), false)]
    public void WindowsFileSystem_IsTransient_ClassifiesWin32Errors(int hResult, bool expected)
    {
        var exception = new IOException("Injected filesystem error.", hResult);

        Assert.Equal(expected, WindowsFileSystem.Instance.IsTransient(exception));
    }

    [Fact(DisplayName = "Windows filesystem: a non-IO exception is never transient")]
    public void WindowsFileSystem_IsTransient_NonIoException_IsFalse()
    {
        var exception = new InvalidOperationException("Injected error.") { HResult = unchecked((int)0x80070020) };

        Assert.False(WindowsFileSystem.Instance.IsTransient(exception));
    }

    [Fact(DisplayName = "POSIX filesystem: does not retry BCL filesystem errors")]
    public void PosixFileSystem_IsTransient_IsAlwaysFalse()
    {
        // Also with the codes that mean "in use" on Windows.
        Exception[] errors =
        [
            new IOException("Injected filesystem error."), new IOException("Sharing violation", unchecked((int)0x80070020)), new IOException("Lock violation", unchecked((int)0x80070021)),
            new UnauthorizedAccessException(), new FileNotFoundException(), new DirectoryNotFoundException(), new InvalidOperationException(),
        ];
        Assert.All(errors, static error => Assert.False(PosixFileSystem.Instance.IsTransient(error)));
    }

    [Fact(DisplayName = "POSIX filesystem: open failure reports the operation and errno")]
    public void PosixFileSystem_SyncFile_MissingPath_ReportsOpenErrno()
    {
        // POSIX descriptor sync only. DevOps treats a runtime skip as incomplete evidence.
        if (OperatingSystem.IsWindows())
            return;

        string missing = Path.Combine(RepositoryTemporaryStorage.NewPath("tests", "lc_posix_"), "missing.dat");

        var exception = Assert.Throws<IOException>(() => PosixFileSystem.Instance.SyncFile(missing));

        Assert.StartsWith("open(", exception.Message, StringComparison.Ordinal);
        Assert.Equal(2, exception.HResult);
    }

    [Fact(DisplayName = "Posix file system: A sync that fails is told apart from a file that cannot be opened")]
    public void PosixFileSystem_FailedSync_HasItsOwnException()
    {
        if (!OperatingSystem.IsLinux())
            return; // Linux refuses to sync this device, which any user can open.

        var exception = Assert.Throws<DiskSyncException>(() => PosixFileSystem.Instance.SyncFile("/dev/null"));
        Assert.Contains("fsync('/dev/null')", exception.Message);
        Assert.Throws<DiskSyncException>(() => PosixFileSystem.Instance.SyncDirectory("/dev/null"));
    }

    [Fact(DisplayName = "Dirty files: an older sync cannot clear a concurrent rewrite")]
    public void DirtyFileTracker_MarkSynced_PreservesNewerVersion()
    {
        string directory = RepositoryTemporaryStorage.NewPath("tests", "lc_dirty_");
        string path = Path.Combine(directory, "seg_0.pos");
        DirtyFileTracker.MarkWritten(path);
        var original = Assert.Single(DirtyFileTracker.Snapshot(directory, static _ => true));

        DirtyFileTracker.MarkWritten(path);
        DirtyFileTracker.MarkSynced(original);

        Assert.Single(DirtyFileTracker.Snapshot(directory, static _ => true));
        DirtyFileTracker.Delete(path);
    }

    [Fact(DisplayName = "Dirty files: move transfers dirtiness to the published path")]
    public void DirtyFileTracker_Move_TransfersDirtyState()
    {
        string directory = RepositoryTemporaryStorage.NewPath("tests", "lc_dirty_");
        string temporary = Path.Combine(directory, "seg_0.pos.tmp");
        string published = Path.Combine(directory, "seg_0.pos");
        DirtyFileTracker.MarkWritten(temporary);

        DirtyFileTracker.Move(temporary, published);

        var dirty = Assert.Single(DirtyFileTracker.Snapshot(directory, static _ => true));
        Assert.Equal(Path.GetFullPath(published), dirty.Path);
        DirtyFileTracker.Delete(published);
    }

    [Fact(DisplayName = "Dirty files: cross-directory move leaves nothing dirty at the source")]
    public void DirtyFileTracker_Move_AcrossDirectories_ForgetsSource()
    {
        string root = RepositoryTemporaryStorage.NewPath("tests", "lc_dirty_");
        string source = Path.Combine(root, "staging", "seg_0.pos");
        string destination = Path.Combine(root, "index", "seg_0.pos");
        DirtyFileTracker.MarkWritten(source);

        var moved = DirtyFileTracker.Move(source, destination);

        Assert.Empty(DirtyFileTracker.Snapshot(Path.Combine(root, "staging"), static _ => true));
        var dirty = Assert.Single(DirtyFileTracker.Snapshot(Path.Combine(root, "index"), static _ => true));
        Assert.Equal(moved, dirty);
        Assert.Equal(Path.GetFullPath(destination), dirty.Path);
        DirtyFileTracker.ForgetDirectory(root);
    }

    [Fact(DisplayName = "Dirty files: durability baseline registers only untracked referenced files")]
    public void DirtyFileTracker_RequireDurabilityBaseline_ReportsExaminedAndRegistered()
    {
        string directory = RepositoryTemporaryStorage.NewPath("tests", "lc_dirty_");
        DirtyFileTracker.MarkWritten(Path.Combine(directory, "seg_0.pos"));

        var first = DirtyFileTracker.RequireDurabilityBaseline(directory, 3, ["seg_0.pos", "seg_0.dic", "segments_3"]);
        DirtyFileTracker.MarkDurableGeneration(directory, 3);
        var repeated = DirtyFileTracker.RequireDurabilityBaseline(directory, 3, ["seg_0.pos", "seg_0.dic", "segments_3"]);

        Assert.Equal(new DirtyFileTracker.DurabilityBaselineResult(Required: true, FilesExamined: 3, FilesRegistered: 2), first);
        Assert.Equal(new DirtyFileTracker.DurabilityBaselineResult(Required: false, FilesExamined: 0, FilesRegistered: 0), repeated);
        Assert.Equal(3, DirtyFileTracker.Snapshot(directory, static _ => true).Count);
        DirtyFileTracker.ForgetDirectory(directory);
    }

    [Fact(DisplayName = "Directory delete: removes the tree and forgets its dirty files")]
    public void FileOpenRetry_DeleteDirectory_RemovesTreeAndForgetsDirtyFiles()
    {
        string root = RepositoryTemporaryStorage.NewPath("tests", "lc_delete_dir_");
        string nested = Path.Combine(root, "nested");
        Directory.CreateDirectory(nested);
        string file = Path.Combine(nested, "seg_0.pos");
        File.WriteAllBytes(file, [1]);
        DirtyFileTracker.MarkWritten(file);

        FileOpenRetry.DeleteDirectory(root, recursive: true);

        Assert.False(Directory.Exists(root));
        Assert.Empty(DirtyFileTracker.Snapshot(nested, static _ => true));
    }

    [Fact(DisplayName = "Directory delete: a missing directory is ignored")]
    public void FileOpenRetry_DeleteDirectory_MissingDirectory_DoesNotThrow()
    {
        string missing = RepositoryTemporaryStorage.NewPath("tests", "lc_delete_missing_");

        FileOpenRetry.DeleteDirectory(missing, recursive: true);

        Assert.False(Directory.Exists(missing));
    }

    [Fact(DisplayName = "Append text: each write is visible before the writer is disposed")]
    public void FileOpenRetry_OpenAppendText_FlushesEachWrite()
    {
        string directory = RepositoryTemporaryStorage.NewPath("tests", "lc_append_");
        string path = Path.Combine(directory, "slow-query.log");
        Directory.CreateDirectory(directory);
        try
        {
            using var writer = FileOpenRetry.OpenAppendText(path);
            writer.Write("first");

            using var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var text = new StreamReader(reader);
            Assert.Equal("first", text.ReadToEnd());
        }
        finally
        {
            FileOpenRetry.DeleteDirectory(directory, recursive: true);
        }
    }

    /// <summary>Verifies recursive directory cleanup cannot retain stale process-wide dirty entries.</summary>
    [Fact(DisplayName = "Dirty files: deleting a directory forgets nested files only")]
    public void DirtyFileTracker_ForgetDirectory_RemovesNestedFilesOnly()
    {
        string root = RepositoryTemporaryStorage.NewPath("tests", "lc_dirty_");
        string nestedDirectory = Path.Combine(root, "nested");
        string siblingDirectory = root + "-sibling";
        string nestedFile = Path.Combine(nestedDirectory, "seg_0.pos");
        string siblingFile = Path.Combine(siblingDirectory, "seg_1.pos");
        DirtyFileTracker.MarkWritten(nestedFile);
        DirtyFileTracker.MarkWritten(siblingFile);

        DirtyFileTracker.ForgetDirectory(root);

        Assert.Empty(DirtyFileTracker.Snapshot(nestedDirectory, static _ => true));
        Assert.Single(DirtyFileTracker.Snapshot(siblingDirectory, static _ => true));
        DirtyFileTracker.Delete(siblingFile);
    }

    [Fact(DisplayName = "Tracked index write: close automatically registers the file")]
    public void CreateTrackedIndexFile_Dispose_RegistersDirtyFile()
    {
        string directory = RepositoryTemporaryStorage.NewPath("tests", "lc_tracked_");
        string path = Path.Combine(directory, "seg_0.pos");
        Directory.CreateDirectory(directory);
        try
        {
            using (var stream = FileOpenRetry.CreateTrackedIndexFile(path))
            {
                stream.WriteByte(1);
                stream.Flush();
                Assert.Empty(DirtyFileTracker.Snapshot(directory, static _ => true));
            }

            var dirty = Assert.Single(DirtyFileTracker.Snapshot(directory, static _ => true));
            Assert.Equal(Path.GetFullPath(path), dirty.Path);
        }
        finally
        {
            FileOpenRetry.DeleteDirectory(directory, recursive: true);
        }
    }

    [Fact(DisplayName = "Untracked diagnostic write: does not enter commit durability state")]
    public void OpenAppendText_DiagnosticWrite_DoesNotRegisterDirtyFile()
    {
        string directory = RepositoryTemporaryStorage.NewPath("tests", "lc_untracked_");
        string path = Path.Combine(directory, "slow-query.log");
        Directory.CreateDirectory(directory);
        try
        {
            using (var writer = FileOpenRetry.OpenAppendText(path))
                writer.WriteLine("diagnostic");

            Assert.Empty(DirtyFileTracker.Snapshot(directory, static _ => true));
        }
        finally
        {
            FileOpenRetry.DeleteDirectory(directory, recursive: true);
        }
    }

    [Fact(DisplayName = "File sync: retries a transient failure then succeeds")]
    public void PlatformFileSystem_SyncFile_RetriesTransientFailure()
    {
        var fileSystem = new ScriptedFileSystem(transientFailures: 1);
        var delays = new List<int>();

        PlatformFileSystem.SyncFile(fileSystem, "index-file", delays.Add);

        Assert.Equal(2, fileSystem.FileSyncAttempts);
        Assert.Equal([200], delays);
    }

    [Fact(DisplayName = "File sync: stops after the bounded transient retry window")]
    public void PlatformFileSystem_SyncFile_StopsAfterRetryBound()
    {
        var fileSystem = new ScriptedFileSystem(transientFailures: int.MaxValue);
        var delays = new List<int>();

        Assert.Throws<IOException>(() =>
            PlatformFileSystem.SyncFile(fileSystem, "index-file", delays.Add));

        Assert.Equal(6, fileSystem.FileSyncAttempts);
        Assert.Equal(5, delays.Count);
        Assert.All(delays, delay => Assert.Equal(200, delay));
    }

    [Fact(DisplayName = "File sync: permanent failures propagate without retry")]
    public void PlatformFileSystem_SyncFile_DoesNotRetryPermanentFailure()
    {
        var fileSystem = new ScriptedFileSystem(permanentFailure: true);
        var delays = new List<int>();

        Assert.Throws<IOException>(() =>
            PlatformFileSystem.SyncFile(fileSystem, "index-file", delays.Add));

        Assert.Equal(1, fileSystem.FileSyncAttempts);
        Assert.Empty(delays);
    }

    [Fact(DisplayName = "Windows filesystem: caches unsupported directory flush by volume")]
    public void WindowsFileSystem_SyncDirectory_CachesUnsupportedResultByVolume()
    {
        int nativeCalls = 0;
        var fileSystem = new WindowsFileSystem((_, isDirectory) =>
        {
            Assert.True(isDirectory);
            nativeCalls++;
            return DirectorySyncResult.Unsupported;
        });
        string root = Path.GetPathRoot(Path.GetFullPath(RepositoryTemporaryStorage.GetAreaRoot("tests")))!;

        var first = fileSystem.SyncDirectory(Path.Combine(root, "one"));
        var second = fileSystem.SyncDirectory(Path.Combine(root, "two"));

        Assert.Equal(DirectorySyncResult.Unsupported, first);
        Assert.Equal(DirectorySyncResult.SkippedUnsupported, second);
        Assert.Equal(1, nativeCalls);
        // Another volume is asked for itself. Only Windows has more than one.
        if (OperatingSystem.IsWindows())
        {
            string other = root.StartsWith('Q') ? @"R:\" : @"Q:\";
            Assert.Equal(DirectorySyncResult.Unsupported, fileSystem.SyncDirectory(other + "one"));
            Assert.Equal(DirectorySyncResult.SkippedUnsupported, fileSystem.SyncDirectory(other + "two"));
            Assert.Equal(2, nativeCalls);
        }
    }

    private sealed class ScriptedFileSystem(int transientFailures = 0, bool permanentFailure = false)
        : IPlatformFileSystem
    {
        private int _transientFailures = transientFailures;

        internal int FileSyncAttempts { get; private set; }

        public void SyncFile(string path)
        {
            FileSyncAttempts++;
            if (permanentFailure)
                throw new IOException("Permanent injected failure.");
            if (_transientFailures-- > 0)
                throw new IOException("Transient injected failure.", unchecked((int)0x80070020));
        }

        public DirectorySyncResult SyncDirectory(string path) => DirectorySyncResult.Succeeded;

        public bool IsTransient(Exception exception) =>
            (exception.HResult & 0xFFFF) == 32;
    }
}
