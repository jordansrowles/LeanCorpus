namespace Rowles.LeanCorpus.Store;

/// <summary>Platform-specific durability and transient-error behaviour.</summary>
internal interface IPlatformFileSystem
{
    void SyncFile(string path);

    DirectorySyncResult SyncDirectory(string path);

    bool IsTransient(Exception exception);
}

internal enum DirectorySyncResult
{
    Failed,
    Succeeded,
    Unsupported,
    SkippedUnsupported,
    /// <summary>No directory was given, so no barrier ran.</summary>
    NotAttempted
}

/// <summary>Selects the filesystem implementation once for the current process.</summary>
internal static class PlatformFileSystem
{
    private const int SyncMaxRetries = 5;
    private const int SyncRetryDelayMilliseconds = 200;
    private static readonly IPlatformFileSystem s_default = OperatingSystem.IsWindows()
        ? WindowsFileSystem.Instance
        : PosixFileSystem.Instance;
    private static readonly AsyncLocal<IPlatformFileSystem?> s_override = new();

    internal static IPlatformFileSystem Current => s_override.Value ?? s_default;

    internal static void SyncFile(string path) =>
        SyncFile(Current, path, static delay => Thread.Sleep(delay));

    internal static DirectorySyncResult SyncDirectory(string path)
    {
        var observer = FileOperationInterception.Resolve(path);
        observer?.Before(FileOperation.SyncDirectory, path);
        var result = Current.SyncDirectory(path);
        if (result == DirectorySyncResult.Succeeded)
            FileOperationInterception.Complete(observer, FileOperation.SyncDirectory, path);
        return result;
    }

    internal static void SyncFile(
        IPlatformFileSystem fileSystem,
        string path,
        Action<int> delay)
    {
        int retries = SyncMaxRetries;
        while (true)
        {
            try
            {
                var observer = FileOperationInterception.Resolve(path);
                observer?.Before(FileOperation.SyncFile, path);
                fileSystem.SyncFile(path);
                FileOperationInterception.Complete(observer, FileOperation.SyncFile, path);
                return;
            }
            catch (Exception ex) when (retries > 0 && fileSystem.IsTransient(ex))
            {
                retries--;
                using var measurement = Diagnostics.FileSystemMeasurement.Start(Diagnostics.FileSystemMeasurement.Retry);
                measurement?.SetTag(Diagnostics.FileSystemMeasurement.RetryDelayTag, SyncRetryDelayMilliseconds);
                Diagnostics.FileSystemDiagnostics.RecordRetry("sync", SyncRetryDelayMilliseconds);
                delay(SyncRetryDelayMilliseconds);
            }
        }
    }

    internal static IDisposable OverrideForTesting(IPlatformFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        IPlatformFileSystem? previous = s_override.Value;
        s_override.Value = fileSystem;
        return new OverrideScope(previous);
    }

    private sealed class OverrideScope(IPlatformFileSystem? previous) : IDisposable
    {
        private IPlatformFileSystem? _previous = previous;
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            s_override.Value = _previous;
            _previous = null;
        }
    }
}
