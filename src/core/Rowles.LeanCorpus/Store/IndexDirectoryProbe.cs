namespace Rowles.LeanCorpus.Store;

/// <summary>File-system checks used before an index directory is opened.</summary>
internal static class IndexDirectoryProbe
{
    private const string WriteLockFileName = "write.lock";

    private static readonly AsyncLocal<Action<string>?> s_afterCreate = new();
    private static readonly AsyncLocal<Action<string>?> s_beforeFirstCommit = new();
    private static readonly AsyncLocal<Action<string>?> s_afterFailedCreationRelease = new();

    /// <summary>
    /// Gets or sets a callback run after <see cref="Create"/> in the current asynchronous flow. Tests use it to put a
    /// competing opener between the existence check and the writer lock.
    /// </summary>
    internal static Action<string>? AfterCreate
    {
        get => s_afterCreate.Value;
        set => s_afterCreate.Value = value;
    }

    /// <summary>Gets or sets a callback run before a creating open's first commit; tests use it to fail that commit.</summary>
    internal static Action<string>? BeforeFirstCommit
    {
        get => s_beforeFirstCommit.Value;
        set => s_beforeFirstCommit.Value = value;
    }

    /// <summary>
    /// Gets or sets a callback run after a failed creating open released the writer lock and before it cleans up. Tests
    /// use it to put a competing writer into that gap.
    /// </summary>
    internal static Action<string>? AfterFailedCreationRelease
    {
        get => s_afterFailedCreationRelease.Value;
        set => s_afterFailedCreationRelease.Value = value;
    }

    /// <summary>Gets whether <paramref name="fullPath"/> is an existing directory.</summary>
    internal static bool Exists(string fullPath) => Directory.Exists(fullPath);

    /// <summary>Gets whether <paramref name="fullPath"/> contains a commit point.</summary>
    internal static bool HasCommit(string fullPath) => Directory.EnumerateFiles(fullPath, "segments_*").Any();

    /// <summary>Creates <paramref name="fullPath"/> and any missing parents.</summary>
    internal static void Create(string fullPath)
    {
        FileOpenRetry.CreateDirectory(fullPath);
        AfterCreate?.Invoke(fullPath);
    }

    /// <summary>Records every file in <paramref name="fullPath"/> apart from the writer lock, with its size and write time.</summary>
    internal static Dictionary<string, (long Length, DateTime LastWriteUtc)> Snapshot(string fullPath)
    {
        Dictionary<string, (long Length, DateTime LastWriteUtc)> files = new(StringComparer.Ordinal);
        foreach (FileInfo file in new DirectoryInfo(fullPath).EnumerateFiles())
        {
            if (!string.Equals(file.Name, WriteLockFileName, StringComparison.Ordinal))
                files[file.Name] = (file.Length, file.LastWriteTimeUtc);
        }
        return files;
    }

    /// <summary>
    /// Removes a directory that a failed creating open wrote into, but only if it can take the writer lock again and
    /// the files are exactly those it recorded while it still held the lock. A directory another writer holds or has
    /// changed is theirs and is kept.
    /// </summary>
    /// <returns><see langword="true"/> when the directory was removed.</returns>
    internal static bool DeleteOwned(string fullPath, IReadOnlyDictionary<string, (long Length, DateTime LastWriteUtc)> owned)
    {
        if (!Directory.Exists(fullPath))
            return false;
        string lockPath = Path.Combine(fullPath, WriteLockFileName);
        Stream writeLock;
        try
        {
            writeLock = FileOpenRetry.Open(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        }
        catch (IOException)
        {
            // Another writer holds the lock, so the directory is in use.
            return false;
        }
        using (writeLock)
        {
            Dictionary<string, (long Length, DateTime LastWriteUtc)> current = Snapshot(fullPath);
            bool unchanged = current.Count == owned.Count
                && current.All(file => owned.TryGetValue(file.Key, out (long Length, DateTime LastWriteUtc) recorded) && recorded == file.Value)
                && !new DirectoryInfo(fullPath).EnumerateDirectories().Any();
            if (!unchanged)
                return false;
            foreach (string name in current.Keys)
                FileOpenRetry.Delete(Path.Combine(fullPath, name));
        }
        FileOpenRetry.Delete(lockPath);
        return DeleteIfEmpty(fullPath);
    }

    /// <summary>Deletes <paramref name="fullPath"/> only when it is empty; a directory with any entry is kept.</summary>
    /// <returns><see langword="true"/> when the directory was removed.</returns>
    internal static bool DeleteIfEmpty(string fullPath)
    {
        if (!Directory.Exists(fullPath) || Directory.EnumerateFileSystemEntries(fullPath).Any())
            return false;
        try
        {
            FileOpenRetry.DeleteDirectory(fullPath, recursive: false);
            return true;
        }
        catch (IOException)
        {
            // Another opener wrote into the directory after the check, so it is theirs.
            return false;
        }
    }
}
