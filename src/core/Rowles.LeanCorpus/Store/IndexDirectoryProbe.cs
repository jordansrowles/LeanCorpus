namespace Rowles.LeanCorpus.Store;

/// <summary>File-system checks used before an index directory is opened.</summary>
internal static class IndexDirectoryProbe
{
    private static readonly AsyncLocal<Action<string>?> s_afterCreate = new();

    /// <summary>
    /// Gets or sets a callback run after <see cref="Create"/> in the current asynchronous flow. Tests use it to put a
    /// competing opener between the existence check and the writer lock.
    /// </summary>
    internal static Action<string>? AfterCreate
    {
        get => s_afterCreate.Value;
        set => s_afterCreate.Value = value;
    }

    /// <summary>Gets whether <paramref name="fullPath"/> is an existing directory.</summary>
    internal static bool Exists(string fullPath) => Directory.Exists(fullPath);

    /// <summary>Gets whether <paramref name="fullPath"/> contains a commit point.</summary>
    internal static bool HasCommit(string fullPath) => Directory.EnumerateFiles(fullPath, "segments_*").Any();

    /// <summary>Creates <paramref name="fullPath"/> and any missing parents.</summary>
    internal static void Create(string fullPath)
    {
        Directory.CreateDirectory(fullPath);
        AfterCreate?.Invoke(fullPath);
    }

    /// <summary>Deletes <paramref name="fullPath"/> and everything in it.</summary>
    internal static void Delete(string fullPath) => Directory.Delete(fullPath, recursive: true);

    /// <summary>Deletes <paramref name="fullPath"/> only when it is empty; a directory with any entry is kept.</summary>
    /// <returns><see langword="true"/> when the directory was removed.</returns>
    internal static bool DeleteIfEmpty(string fullPath)
    {
        if (!Directory.Exists(fullPath) || Directory.EnumerateFileSystemEntries(fullPath).Any())
            return false;
        try
        {
            Directory.Delete(fullPath, recursive: false);
            return true;
        }
        catch (IOException)
        {
            // Another opener wrote into the directory after the check, so it is theirs.
            return false;
        }
    }
}
