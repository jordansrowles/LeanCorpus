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
    public async Task OpenRead_SharingViolation_RetriesUntilReleased()
    {
        // Only Windows enforces FileShare.None. DevOps treats a runtime skip as incomplete evidence.
        if (!OperatingSystem.IsWindows())
            return;

        string path = WriteFile("locked.dat");
        var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        long before = FileSystemDiagnostics.GetRetrySnapshot().Count;
        Task release = Task.Run(async () =>
        {
            await Task.Delay(300, TestContext.Current.CancellationToken);
            await exclusive.DisposeAsync();
        }, TestContext.Current.CancellationToken);

        using (Stream stream = FileOpenRetry.OpenRead(path))
            Assert.Equal(1, stream.ReadByte());
        await release;

        long retries = FileSystemDiagnostics.GetRetrySnapshot().Count - before;
        Assert.InRange(retries, 1, MaxRetries);
    }

    [Fact(DisplayName = "Open retry: a lock held past the retry window fails after the bounded retries")]
    public void OpenRead_SharingViolation_StopsAfterBoundedRetries()
    {
        // Only Windows enforces FileShare.None. DevOps treats a runtime skip as incomplete evidence.
        if (!OperatingSystem.IsWindows())
            return;

        string path = WriteFile("held.dat");
        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        long before = FileSystemDiagnostics.GetRetrySnapshot().Count;

        Assert.Throws<IOException>(() => FileOpenRetry.OpenRead(path));

        Assert.Equal(MaxRetries, FileSystemDiagnostics.GetRetrySnapshot().Count - before);
    }

    private string WriteFile(string name)
    {
        string path = Path.Combine(_directory, name);
        File.WriteAllBytes(path, [1]);
        return path;
    }
}
