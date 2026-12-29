using System.Text.Json.Nodes;

namespace Rowles.LeanCorpus.Tests.Core.Foundation;

/// <summary>Turns an index into one written before commits recorded what its files should contain.</summary>
internal static class OldIndexFormat
{
    /// <summary>
    /// Removes the checksums of segment metadata from every commit, and the format versions of files from every
    /// segment (ADR067). Call this before changing files by hand to look like an older version's: otherwise the
    /// changes are, correctly, reported as damage.
    /// </summary>
    internal static void RemoveFileRecords(string directoryPath)
    {
        RemoveMetadataChecksums(directoryPath);
        foreach (string segmentPath in Directory.GetFiles(directoryPath, "*.seg"))
        {
            var segment = JsonNode.Parse(File.ReadAllText(segmentPath))!.AsObject();
            if (segment.Remove("FormatVersions"))
                File.WriteAllText(segmentPath, segment.ToJsonString());
        }
    }

    /// <summary>Removes only the checksums of segment metadata, so that a test can change what a segment says of itself.</summary>
    internal static void RemoveMetadataChecksums(string directoryPath)
    {
        foreach (var (_, commitPath) in IndexFileInspector.FindCommitFiles(directoryPath))
        {
            var commit = JsonNode.Parse(CommitFileFormat.ReadJson(commitPath))!.AsObject();
            foreach (var state in commit["SegmentStates"]?.AsArray() ?? [])
                state!.AsObject().Remove("MetadataChecksum");
            File.WriteAllText(commitPath, CommitFileFormat.Wrap(commit.ToJsonString()));
        }
    }

    /// <summary>Changes the format version in a codec file's header, which its checksum does not cover.</summary>
    internal static void SetFormatVersion(string filePath, int version)
    {
        byte[] bytes = File.ReadAllBytes(filePath);
        Assert.Equal(CodecFileWriter.Magic, BitConverter.ToUInt32(bytes));
        BitConverter.GetBytes(version).CopyTo(bytes, 6);
        File.WriteAllBytes(filePath, bytes);
    }
}
