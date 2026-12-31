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

    // The files whose structure passed the check of a searcher that opened the index, and which of them make up a segment.
    private readonly ConcurrentDictionary<string, FileStamp> _structures = new(comparer);

    // Systems round the time of a write, Windows to 16 milliseconds. A file that was written just before its check could
    // change again after it and keep the same time, so it is not remembered until a later check finds it older than this.
    private static readonly TimeSpan SettlingTime = TimeSpan.FromMilliseconds(100);
    private readonly ConcurrentDictionary<string, (uint MetadataChecksum, string[] FileNames)> _segments = new(StringComparer.Ordinal);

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

    /// <summary>
    /// Remembers that a segment passed the check at opening, so that a refresh does not open its files again. Deletions
    /// are left out, because they change without the segment.
    /// </summary>
    /// <param name="segmentId">The segment.</param>
    /// <param name="metadataChecksum">The checksum of its metadata, which the files were compared with.</param>
    /// <param name="files">Its files, with the stamps they had before they were checked.</param>
    /// <param name="startedUtc">When the check started.</param>
    internal void RecordSegment(string segmentId, uint metadataChecksum, List<(string FileName, FileStamp Stamp)> files, DateTime startedUtc)
    {
        foreach (var (fileName, stamp) in files)
        {
            if (startedUtc - stamp.LastWriteTimeUtc >= SettlingTime)
                _structures[fileName] = stamp;
            else
                _structures.TryRemove(fileName, out _);
        }
        _segments[segmentId] = (metadataChecksum, files.ConvertAll(static file => file.FileName).ToArray());
    }

    /// <summary>Returns whether a segment passed the check at opening before, and still has the same files.</summary>
    internal bool IsSegmentUnchanged(string directoryPath, string segmentId, uint metadataChecksum)
    {
        if (!_segments.TryGetValue(segmentId, out var segment) || segment.MetadataChecksum != metadataChecksum)
            return false;

        try
        {
            foreach (string fileName in segment.FileNames)
            {
                if (!IsFileUnchanged(directoryPath, fileName))
                    return false;
            }
        }
        catch (IOException)
        {
            // The full check says which file is missing or cannot be read.
            return false;
        }
        return true;
    }

    /// <summary>Returns whether a file passed the check at opening before, and still has the same size and time.</summary>
    internal bool IsFileUnchanged(string directoryPath, string fileName)
        => _structures.TryGetValue(fileName, out var stamp) && stamp == FileStamp.Of(Path.Combine(directoryPath, fileName));

    internal void Forget(string fileName)
    {
        _files.TryRemove(fileName, out _);
        _structures.TryRemove(fileName, out _);
    }

    /// <summary>Drops entries for files that no longer exist.</summary>
    internal void Prune(IEnumerable<string> existingFiles)
    {
        var existing = new HashSet<string>(existingFiles, comparer);
        foreach (string fileName in _files.Keys)
        {
            if (!existing.Contains(fileName))
                _files.TryRemove(fileName, out _);
        }
        PruneSegments(existing);
    }

    /// <summary>How many segments are remembered.</summary>
    internal int SegmentCount => _segments.Count;

    /// <summary>Drops what is remembered about segments that no longer exist.</summary>
    internal void PruneSegments(IReadOnlySet<string> existing)
    {
        foreach (string fileName in _structures.Keys)
        {
            if (!existing.Contains(fileName))
                _structures.TryRemove(fileName, out _);
        }
        foreach (string segmentId in _segments.Keys)
        {
            if (!existing.Contains(segmentId + ".seg"))
                _segments.TryRemove(segmentId, out _);
        }
    }
}
