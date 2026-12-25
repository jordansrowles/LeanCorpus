using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Store;

/// <summary>Validates the bounded transient retry around facade file opens.</summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Store)]
[Collection(FileSystemCounterCollection.Name)]
[Scope(TestScope.Mutation)]
public sealed class FileOpenRetryTests : IDisposable
{
    private const int MaxRetries = 5;
    private readonly string _directory = RepositoryTemporaryStorage.NewPath("tests", "lc_open_retry_");

    public FileOpenRetryTests() => Directory.CreateDirectory(_directory);

    public void Dispose() => TestDirectoryFixture.TryDeleteDirectory(_directory);

    [Fact(DisplayName = "Open retry: a non-transient failure is not retried")]
    public void OpenRead_MissingFile_ThrowsWithoutRetry()
    {
        long before = FileSystemDiagnostics.GetRetrySnapshot().Count;

        Assert.Throws<FileNotFoundException>(() => FileOpenRetry.OpenRead(Path.Combine(_directory, "missing.dat")));

        Assert.Equal(0, FileSystemDiagnostics.GetRetrySnapshot().Count - before);
    }

    [Fact(DisplayName = "Open retry: a sharing violation is retried until the lock is released")]
    public void OpenRead_SharingViolation_RetriesUntilReleased()
    {
        string path = WriteFile("locked.dat");
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var platform = PlatformFileSystem.OverrideForTesting(new SharingPlatform(attempt =>
        {
            if (attempt == 3)
                exclusive.Dispose();
        }));
        long before = FileSystemDiagnostics.GetRetrySnapshot().Count;

        using (Stream stream = FileOpenRetry.OpenRead(path))
            Assert.Equal(1, stream.ReadByte());

        Assert.Equal(3, FileSystemDiagnostics.GetRetrySnapshot().Count - before);
    }

    [Fact(DisplayName = "Open retry: a lock held past the retry window fails after the bounded retries")]
    public void OpenRead_SharingViolation_StopsAfterBoundedRetries()
    {
        string path = WriteFile("held.dat");
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var platform = PlatformFileSystem.OverrideForTesting(new SharingPlatform(static _ => { }));
        long before = FileSystemDiagnostics.GetRetrySnapshot().Count;

        Assert.Throws<IOException>(() => FileOpenRetry.OpenRead(path));

        Assert.Equal(MaxRetries, FileSystemDiagnostics.GetRetrySnapshot().Count - before);
    }

    /// <summary>
    /// Only Windows treats a sharing violation as worth retrying, but .NET refuses a second open on
    /// every platform. Windows keeps its own classification here; elsewhere the refusal counts as one.
    /// </summary>
    private sealed class SharingPlatform(Action<int> onRefused) : IPlatformFileSystem
    {
        private readonly IPlatformFileSystem _inner = PlatformFileSystem.Current;
        private int _attempts;

        public void SyncFile(string path) => _inner.SyncFile(path);

        public DirectorySyncResult SyncDirectory(string path) => _inner.SyncDirectory(path);

        public bool IsTransient(Exception exception)
        {
            bool transient = OperatingSystem.IsWindows() ? _inner.IsTransient(exception) : exception.GetType() == typeof(IOException);
            if (transient)
                onRefused(++_attempts);
            return transient;
        }
    }

    private string WriteFile(string name)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, [1]);
        return path;
    }
}
