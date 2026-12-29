using System.IO;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Segment;

/// <summary>
/// Tells whether two readers read the same segment files. A segment's name is not enough: an index that was deleted and
/// written again in the same folder uses the same names.
/// </summary>
internal sealed record SegmentFileIdentity(uint MetadataChecksum, FileStamp Metadata, FileStamp Data)
{
    /// <summary>Returns the identity of a segment's files, or null when it cannot be told.</summary>
    internal static SegmentFileIdentity? Of(MMapDirectory directory, SegmentInfo info)
    {
        if (info.MetadataChecksum is not { } checksum)
            return null;

        string basePath = Path.Combine(directory.DirectoryPath, info.SegmentId);
        try
        {
            return new SegmentFileIdentity(checksum, FileStamp.Of(basePath + ".seg"), FileStamp.Of(basePath + (info.IsCompoundFile ? ".cfs" : ".dic")));
        }
        catch (IOException)
        {
            // Opening the reader reports a file that is missing.
            return null;
        }
    }
}
