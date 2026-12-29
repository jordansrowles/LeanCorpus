using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Segment;

/// <summary>
/// Records the format version of each file of a segment in its metadata, and compares the files with it.
/// A codec file's checksum does not cover its header, so without this record a damaged version number
/// that names another supported version would go unnoticed (ADR067).
/// </summary>
internal static class SegmentFormatVersions
{
    // Marker, frame version and format identifier length.
    private const int VersionOffset = 6;

    /// <summary>Reads the format version of every framed file of a segment, by file name after the segment ID.</summary>
    internal static Dictionary<string, int> Read(string directoryPath, string segmentId, bool isCompoundFile, CodecCatalog catalog)
    {
        var versions = new Dictionary<string, int>(StringComparer.Ordinal);
        using var directory = new MMapDirectory(directoryPath);
        using ISegmentFileSource files = isCompoundFile
            ? new CompoundSegmentFileSource(directory, segmentId)
            : new LooseSegmentFileSource(directory, segmentId);
        foreach (string fileName in files.EnumerateFiles())
        {
            if (!catalog.TryMatchFile(fileName, out var descriptor) || descriptor?.CurrentFormatVersion is null)
                continue;
            using var input = files.OpenInput(fileName);
            if (TryRead(input, out int version))
                versions[fileName[segmentId.Length..]] = version;
        }

        return versions;
    }

    /// <summary>
    /// Returns the file name suffixes that a segment was written with and no longer has. Older segments have no such
    /// record. Deletion files are left out, because a newer one can have replaced the recorded one.
    /// </summary>
    internal static IEnumerable<string> FindMissing(SegmentInfo segment, IReadOnlySet<string> fileNames)
        => (segment.FormatVersions?.Keys ?? Enumerable.Empty<string>())
            .Where(suffix => !fileNames.Contains(segment.SegmentId + suffix) && !suffix.EndsWith(".del", StringComparison.Ordinal));

    /// <summary>Returns what is wrong with a file's version number, or null when it is as recorded or was not recorded.</summary>
    internal static string? FindMismatch(SegmentInfo segment, string fileName, IndexInput input)
        => FindMismatch(segment.SegmentId, segment.FormatVersions, fileName, input);

    /// <inheritdoc cref="FindMismatch(SegmentInfo, string, IndexInput)"/>
    internal static string? FindMismatch(SegmentDescriptor segment, string fileName, IndexInput input)
        => FindMismatch(segment.SegmentId, segment.FormatVersions, fileName, input);

    private static string? FindMismatch(string segmentId, IReadOnlyDictionary<string, int>? versions, string fileName, IndexInput input)
    {
        if (versions is null || !versions.TryGetValue(fileName[segmentId.Length..], out int expected))
            return null;
        if (!TryRead(input, out int actual))
            return "the file header is damaged";
        return actual == expected ? null : $"the file header has format version {actual}, but the segment was written with version {expected}";
    }

    private static bool TryRead(IndexInput input, out int version)
    {
        version = 0;
        if (input.Length < VersionOffset + sizeof(int))
            return false;
        long start = input.Position;
        try
        {
            input.Seek(0);
            if (unchecked((uint)input.ReadInt32()) != CodecFileWriter.Magic)
                return false;
            input.Seek(VersionOffset);
            version = input.ReadInt32();
            return true;
        }
        finally
        {
            input.Seek(start);
        }
    }
}
