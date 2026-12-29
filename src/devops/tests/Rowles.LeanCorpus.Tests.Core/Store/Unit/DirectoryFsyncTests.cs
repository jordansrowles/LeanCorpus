using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;
using Rowles.LeanCorpus.Tests.Core.Fixtures;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Store;

/// <summary>
/// Unit tests for <see cref="DirectoryFsync"/> covering short-circuits, strict and
/// best-effort error handling, directory sync and file sync with shared readers.
/// DirectoryFsync is internal but accessible via InternalsVisibleTo.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Store)]
[Scope(TestScope.Mutation)]
public sealed class DirectoryFsyncTests : IDisposable
{
    private readonly string _dir;
    private readonly string _file;

    public DirectoryFsyncTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "ll_fsync_");
        Directory.CreateDirectory(_dir);
        _file = Path.Combine(_dir, "test.dat");
        File.WriteAllText(_file, "hello");
    }

    public void Dispose()
    {
        TestDirectoryFixture.TryDeleteDirectory(_dir);
    }

    // Sync

    /// <summary>Verifies Sync with null path returns without throwing.</summary>
    [Theory(DisplayName = "DirectoryFsync: Sync Without A Path Is Not Attempted")]
    [InlineData(null)]
    [InlineData("")]
    public void DirectoryFsync_Sync_WithoutPath_IsNotAttempted(string? path)
    {
        Assert.Equal(DirectorySyncResult.NotAttempted, DirectoryFsync.Sync(path!));
        Assert.Equal(DirectorySyncResult.NotAttempted, DirectoryFsync.Sync(path!, strict: true));
    }

    /// <summary>Verifies strict sync with a valid directory completes.</summary>
    [Theory(DisplayName = "DirectoryFsync: Sync Syncs The Directory")]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectoryFsync_Sync_ValidPath_SyncsTheDirectory(bool strict)
    {
        using var log = new FileOperationLog(_dir);

        // Windows has no such operation for a directory.
        var result = DirectoryFsync.Sync(_dir, strict);

        Assert.Equal([Path.GetFileName(_dir)], log.Started(FileOperation.SyncDirectory));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(DirectorySyncResult.Succeeded, result);
            Assert.Equal([Path.GetFileName(_dir)], log.Completed(FileOperation.SyncDirectory));
        }
    }

    /// <summary>Verifies native path encoding handles non-ASCII directory names.</summary>
    [Fact(DisplayName = "DirectoryFsync: Sync Strict Unicode Path Completes")]
    public void DirectoryFsync_Sync_StrictUnicodePath_Completes()
    {
        string unicodeDirectory = Path.Combine(_dir, "café");
        Directory.CreateDirectory(unicodeDirectory);

        var result = DirectoryFsync.Sync(unicodeDirectory, strict: true);

        Assert.Equal(DirectoryFsync.Sync(_dir, strict: true), result);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(DirectorySyncResult.Succeeded, result);
    }

    // SyncFile

    /// <summary>Verifies SyncFile with empty string returns without throwing.</summary>
    [Theory(DisplayName = "DirectoryFsync: SyncFile Without A Path Is Not Attempted")]
    [InlineData(null)]
    [InlineData("")]
    public void DirectoryFsync_SyncFile_WithoutPath_IsNotAttempted(string? path)
    {
        var platform = new CountingPlatform();
        using var _ = PlatformFileSystem.OverrideForTesting(platform);

        DirectoryFsync.SyncFile(path!);
        DirectoryFsync.SyncFile(path!, strict: true);

        Assert.Equal(0, platform.Successes);
    }

    /// <summary>Verifies SyncFile with a non-existent path swallows the exception.</summary>
    [Fact(DisplayName = "DirectoryFsync: SyncFile Nonexistent Path Swallows Exception")]
    public void DirectoryFsync_SyncFile_NonexistentPath_SwallowsException()
    {
        using var log = new FileOperationLog(_dir);

        DirectoryFsync.SyncFile(Path.Combine(_dir, "does_not_exist.dat"));

        // It was tried, and did not work.
        Assert.Equal(["does_not_exist.dat"], log.Started(FileOperation.SyncFile));
        Assert.Empty(log.Completed(FileOperation.SyncFile));
    }

    /// <summary>Verifies SyncFile strict with a real file completes without throwing.</summary>
    [Theory(DisplayName = "DirectoryFsync: SyncFile Syncs The File")]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectoryFsync_SyncFile_SyncsTheFile(bool strict)
    {
        using var log = new FileOperationLog(_dir);

        DirectoryFsync.SyncFile(_file, strict);

        Assert.Equal(["test.dat"], log.Completed(FileOperation.SyncFile));
    }

    /// <summary>Verifies SyncFile strict with a non-existent path propagates the exception.</summary>
    [Fact(DisplayName = "DirectoryFsync: SyncFile Strict Nonexistent Path Throws")]
    public void DirectoryFsync_SyncFile_Strict_NonexistentPath_Throws()
    {
        var missing = Path.Combine(_dir, "ghost.dat");
        Assert.ThrowsAny<IOException>(() => DirectoryFsync.SyncFile(missing, strict: true));
    }

    /// <summary>Verifies a Windows sync handle can coexist with a facade reader.</summary>
    [Fact(DisplayName = "DirectoryFsync: SyncFile Strict Syncs A File That Is Being Read")]
    public void DirectoryFsync_SyncFile_Strict_SyncsAFileThatIsBeingRead()
    {
        using var reading = FileOpenRetry.OpenReadDelete(_file);
        using var log = new FileOperationLog(_dir);

        DirectoryFsync.SyncFile(_file, strict: true);

        Assert.Equal(["test.dat"], log.Completed(FileOperation.SyncFile));
    }
}
