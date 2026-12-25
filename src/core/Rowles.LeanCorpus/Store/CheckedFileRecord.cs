using System.Collections.Concurrent;

namespace Rowles.LeanCorpus.Store;

/// <summary>The size and last write time that identify one version of a file.</summary>
internal readonly record struct FileStamp(long Length, DateTime LastWriteTimeUtc)
{
    internal static FileStamp Of(string path)
    {
        var file = FileOpenRetry.GetFileMetadata(path);
        return new FileStamp(file.Length, file.LastWriteTimeUtc);
    }
}

/// <summary>
/// Remembers which index files have had their contents checked, so each is read once however many
/// searchers open it (ADR066). Shared by every directory instance over the same path. An entry applies
/// only while the file keeps its size and last write time.
/// </summary>
internal sealed class CheckedFileRecord(StringComparer comparer)
{
    private readonly ConcurrentDictionary<string, (FileStamp Stamp, string? Damage)> _files = new(comparer);

    /// <summary>Held while files are read, so only one background check reads a directory at a time.</summary>
    internal SemaphoreSlim ReadGate { get; } = new(1, 1);

    /// <summary>Returns whether this version of the file has been checked, and what was wrong with it, if anything.</summary>
    internal bool TryGet(string fileName, FileStamp stamp, out string? damage)
    {
        bool found = _files.TryGetValue(fileName, out var entry) && entry.Stamp == stamp;
        damage = found ? entry.Damage : null;
        return found;
    }

    internal void RecordValid(string fileName, FileStamp stamp) => _files[fileName] = (stamp, null);

    internal void RecordDamaged(string fileName, FileStamp stamp, string damage) => _files[fileName] = (stamp, damage);

    internal void Forget(string fileName) => _files.TryRemove(fileName, out _);

    /// <summary>Drops entries for files that no longer exist.</summary>
    internal void Prune(IEnumerable<string> existingFiles)
    {
        var existing = new HashSet<string>(existingFiles, comparer);
        foreach (string fileName in _files.Keys)
        {
            if (!existing.Contains(fileName))
                _files.TryRemove(fileName, out _);
        }
    }
}
