using System.Collections.Concurrent;

namespace Rowles.LeanCorpus.Store;

/// <summary>
/// Tracks process-written index files by directory so a commit inspects only its own files.
/// Versions prevent a concurrent rewrite from being cleared by an older synchronisation.
/// </summary>
internal static class DirtyFileTracker
{
    private static readonly StringComparer s_pathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
    private static readonly StringComparison s_pathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
    private static readonly ConcurrentDictionary<string, DirectoryDirtyState> s_directories =
        new(s_pathComparer);
    internal static void MarkWritten(string path)
    {
        Diagnostics.FileSystemDiagnostics.RecordDirtyRegistration();
        SplitPath(path, out string directory, out string fileName);
        var stamp = StampOf(path);
        var state = s_directories.GetOrAdd(directory, static _ => new DirectoryDirtyState());
        lock (state.SyncRoot)
            state.Files[fileName] = new Entry(++state.NextVersion, stamp);
    }

    /// <summary>
    /// Gets the size and time that a file had when this process finished writing it. Unavailable once the file has
    /// been persisted, or when this process did not write it.
    /// </summary>
    internal static bool TryGetWrittenStamp(string directoryPath, string fileName, out FileStamp stamp)
    {
        stamp = default;
        if (!s_directories.TryGetValue(CanonicaliseDirectory(directoryPath), out var state))
            return false;
        lock (state.SyncRoot)
        {
            if (!state.Files.TryGetValue(fileName, out var entry) || entry.Written is not { } written)
                return false;
            stamp = written;
            return true;
        }
    }

    private static FileStamp? StampOf(string path)
    {
        try { return FileStamp.Of(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static DirtyFile Move(string sourcePath, string destinationPath)
    {
        SplitPath(sourcePath, out string sourceDirectory, out string sourceName);
        SplitPath(destinationPath, out string destinationDirectory, out string destinationName);

        if (s_pathComparer.Equals(sourceDirectory, destinationDirectory))
        {
            var state = s_directories.GetOrAdd(destinationDirectory, static _ => new DirectoryDirtyState());
            lock (state.SyncRoot)
            {
                state.Files.Remove(sourceName, out var written);
                long version = ++state.NextVersion;
                state.Files[destinationName] = new Entry(version, written.Written);
                return new DirtyFile(Path.Combine(destinationDirectory, destinationName), version);
            }
        }

        ForgetCore(sourceDirectory, sourceName);
        var destinationState = s_directories.GetOrAdd(destinationDirectory, static _ => new DirectoryDirtyState());
        lock (destinationState.SyncRoot)
        {
            long version = ++destinationState.NextVersion;
            destinationState.Files[destinationName] = new Entry(version, Written: null);
            return new DirtyFile(Path.Combine(destinationDirectory, destinationName), version);
        }
    }

    internal static void Forget(string path)
    {
        SplitPath(path, out string directory, out string fileName);
        ForgetCore(directory, fileName);
    }

    internal static void Delete(string path) => Forget(path);

    internal static void ForgetDirectory(string directoryPath)
    {
        string directory = CanonicaliseDirectory(directoryPath);
        string prefix = directory + Path.DirectorySeparatorChar;
        foreach (string candidate in s_directories.Keys)
        {
            if (s_pathComparer.Equals(candidate, directory) || candidate.StartsWith(prefix, s_pathComparison))
                s_directories.TryRemove(candidate, out _);
        }
    }

    internal static List<DirtyFile> Snapshot(string directoryPath, Func<string, bool> includeFileName)
    {
        string directory = CanonicaliseDirectory(directoryPath);
        if (!s_directories.TryGetValue(directory, out var state))
        {
            Diagnostics.FileSystemDiagnostics.RecordDirtySnapshot(0, 0);
            return [];
        }

        List<DirtyFile> result;
        int scanned;
        lock (state.SyncRoot)
        {
            scanned = state.Files.Count;
            result = new List<DirtyFile>(scanned);
            foreach (var (fileName, entry) in state.Files)
            {
                if (includeFileName(fileName))
                    result.Add(new DirtyFile(Path.Combine(directory, fileName), entry.Version));
            }
        }

        Diagnostics.FileSystemDiagnostics.RecordDirtySnapshot(scanned, result.Count);
        return result;
    }

    /// <summary>
    /// Establishes the one-time baseline required when a process first opens an existing commit.
    /// A commit already made durable by this process does not need to be registered again. The same generation in a
    /// commit file of another size, time or content is not that commit: another index can have taken the place of this one.
    /// </summary>
    /// <returns>Whether a baseline was required and how many inherited files it examined and registered.</returns>
    internal static DurabilityBaselineResult RequireDurabilityBaseline(
        string directoryPath,
        int generation,
        IEnumerable<string> referencedFileNames)
    {
        string directory = CanonicaliseDirectory(directoryPath);
        var state = s_directories.GetOrAdd(directory, static _ => new DirectoryDirtyState());
        int examined = 0;
        int registered = 0;
        lock (state.SyncRoot)
        {
            if (state.DurableCommit is { } durable && durable == ReadCommit(directory, generation))
                return new DurabilityBaselineResult(Required: false, FilesExamined: 0, FilesRegistered: 0);

            foreach (string fileName in referencedFileNames)
            {
                examined++;
                if (state.Files.ContainsKey(fileName))
                    continue;
                Diagnostics.FileSystemDiagnostics.RecordDirtyRegistration();
                state.Files[fileName] = new Entry(++state.NextVersion, Written: null);
                registered++;
            }
        }

        Diagnostics.StoreTelemetry.RecordDurabilityBaseline(registered);
        return new DurabilityBaselineResult(Required: true, examined, registered);
    }

    internal static void MarkDurableGeneration(string directoryPath, int generation)
    {
        string directory = CanonicaliseDirectory(directoryPath);
        var state = s_directories.GetOrAdd(directory, static _ => new DirectoryDirtyState());
        lock (state.SyncRoot)
            state.DurableCommit = ReadCommit(directory, generation);
    }

    // File times move in steps of several milliseconds, so two commits written together can share one. The content
    // tells them apart: it has a checksum of each segment's metadata.
    private static DurableCommit ReadCommit(string directory, int generation)
    {
        string path = Path.Combine(directory, $"segments_{generation}");
        try { return new DurableCommit(generation, FileStamp.Of(path), Util.Crc32.Compute(FileOpenRetry.ReadAllBytes(path))); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return new DurableCommit(generation, default, 0); }
    }

    internal static void MarkSynced(DirtyFile file)
    {
        SplitPath(file.Path, out string directory, out string fileName);
        if (!s_directories.TryGetValue(directory, out var state))
            return;

        lock (state.SyncRoot)
        {
            if (state.Files.TryGetValue(fileName, out var current) && current.Version == file.Version)
                state.Files.Remove(fileName);
        }
    }

    private static void ForgetCore(string directory, string fileName)
    {
        if (!s_directories.TryGetValue(directory, out var state))
            return;
        lock (state.SyncRoot)
            state.Files.Remove(fileName);
    }

    private static void SplitPath(string path, out string directory, out string fileName)
    {
        string fullPath = Path.GetFullPath(path);
        directory = CanonicaliseDirectory(Path.GetDirectoryName(fullPath) ?? string.Empty);
        fileName = Path.GetFileName(fullPath);
    }

    private static string CanonicaliseDirectory(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal readonly record struct DirtyFile(string Path, long Version);
    internal readonly record struct DurabilityBaselineResult(bool Required, int FilesExamined, int FilesRegistered);
    private readonly record struct Entry(long Version, FileStamp? Written);
    private readonly record struct DurableCommit(int Generation, FileStamp Stamp, uint Checksum);

    private sealed class DirectoryDirtyState
    {
        internal readonly Lock SyncRoot = new();
        internal readonly Dictionary<string, Entry> Files = new(s_pathComparer);
        internal long NextVersion;
        internal DurableCommit? DurableCommit;
    }
}
