namespace Rowles.LeanCorpus.Store;

/// <summary>File-system checks used before an index directory is opened.</summary>
internal static class IndexDirectoryProbe
{
    /// <summary>Gets whether <paramref name="fullPath"/> is an existing directory.</summary>
    internal static bool Exists(string fullPath) => Directory.Exists(fullPath);

    /// <summary>Gets whether <paramref name="fullPath"/> contains a commit point.</summary>
    internal static bool HasCommit(string fullPath) => Directory.EnumerateFiles(fullPath, "segments_*").Any();

    /// <summary>Creates <paramref name="fullPath"/> and any missing parents.</summary>
    internal static void Create(string fullPath) => Directory.CreateDirectory(fullPath);

    /// <summary>Deletes <paramref name="fullPath"/> and everything in it.</summary>
    internal static void Delete(string fullPath) => Directory.Delete(fullPath, recursive: true);
}
