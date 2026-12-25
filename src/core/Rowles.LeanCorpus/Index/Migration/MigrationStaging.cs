using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Migration;

/// <summary>
/// Tells a staging directory that a migration created from any other directory at the same path. A migration marker only
/// names a path, which can hold somebody else's files before the migration starts or after it has finished.
/// </summary>
internal static class MigrationStaging
{
    private const string OwnerPrefix = "migration_owner_";

    /// <summary>Whether a file marks who owns a staging directory, so it is not part of the index in it.</summary>
    internal static bool IsOwnerFile(string fileName) => fileName.StartsWith(OwnerPrefix, StringComparison.Ordinal);

    /// <summary>
    /// Records in a directory that the migration identified by <paramref name="owner"/> owns it. The name of an empty
    /// file says so, because a name is there completely or not at all when the process stops.
    /// </summary>
    internal static void Claim(string stagingDirectory, string owner)
    {
        FileOpenRetry.Open(Path.Combine(stagingDirectory, OwnerPrefix + owner), FileMode.Create, FileAccess.Write, FileShare.None).Dispose();
        DirectoryFsync.Sync(stagingDirectory, strict: true);
    }

    /// <summary>
    /// Removes the staging directory named by a marker if the migration that wrote the marker created it. Any other
    /// directory is left alone.
    /// </summary>
    internal static void RemoveIfOwned(IndexMigrationMarker marker)
    {
        string path = marker.StagingDirectory;
        if (string.IsNullOrWhiteSpace(path) || !FileOpenRetry.DirectoryExists(path) || IndexMigrationRecovery.PathsEqual(path, marker.SourceDirectory))
            return;

        if (IsOwned(marker))
            FileOpenRetry.DeleteDirectory(path, recursive: true);
        else if (marker.State is not IndexMigrationState.Published && FileOpenRetry.DirectoryIsEmpty(path))
            // The process may have stopped between creating the directory and claiming it.
            FileOpenRetry.DeleteDirectory(path, recursive: false);
    }

    /// <summary>Whether the migration that wrote a marker created the staging directory that it names.</summary>
    internal static bool IsOwned(IndexMigrationMarker marker)
        => marker.StagingOwner is { Length: > 0 } owner
            ? FileOpenRetry.FileExists(Path.Combine(marker.StagingDirectory, OwnerPrefix + owner))
            // Markers written before 4.3 have no owner. Only a name the migrator made up itself is certain to be its own.
            : HasGeneratedName(marker);

    /// <summary>The path of a new staging directory beside the index.</summary>
    internal static string NewPath(string sourceDirectory) => GeneratedPrefix(sourceDirectory) + $"{Guid.NewGuid():N}";

    private static bool HasGeneratedName(IndexMigrationMarker marker)
    {
        string prefix = Path.GetFullPath(GeneratedPrefix(marker.SourceDirectory));
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(marker.StagingDirectory));
        return path.StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(path.AsSpan(prefix.Length), "N", out _);
    }

    private static string GeneratedPrefix(string sourceDirectory)
    {
        var parent = FileOpenRetry.GetParentDirectory(sourceDirectory) ?? Path.GetFullPath(sourceDirectory);
        var directoryName = Path.GetFileName(Path.TrimEndingDirectorySeparator(sourceDirectory));
        return Path.Combine(parent, $"{directoryName}.migration-");
    }
}
