using Rowles.LeanCorpus.Codecs.Vectors;

namespace Rowles.LeanCorpus.Index.Segment;

/// <summary>Checks the required logical members of a segment without decoding codec bodies.</summary>
internal static class SegmentStructureValidator
{
    private static readonly string[] RequiredCodecExtensions = [".dic", ".pos", ".nrm", ".fdt", ".fdx"];

    internal static void ValidateRequiredFiles(SegmentDescriptor info, ISegmentFileSource source)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(source);

        RequireNonEmptyFile(source, info.SegmentId + ".seg");
        if (info.IsCompoundFile)
            RequireNonEmptyFile(source, info.SegmentId + ".cfs");

        foreach (string extension in RequiredCodecExtensions)
            RequireNonEmptyFile(source, info.SegmentId + extension);

        foreach (VectorFieldInfo vector in info.VectorFields)
        {
            string vectorFileName = Path.GetFileName(vector.Quantisation == VectorQuantisation.None
                ? VectorFieldFiles.VectorFile(info.SegmentId, vector)
                : VectorFieldFiles.QuantisedVectorFile(info.SegmentId, vector));
            RequirePresentFile(source, vectorFileName, $"Segment '{info.SegmentId}' is missing vector file '{vectorFileName}'.");

            if (vector.HasHnsw)
            {
                string hnswFileName = Path.GetFileName(VectorFieldFiles.HnswFile(info.SegmentId, vector));
                RequirePresentFile(source, hnswFileName, $"Segment '{info.SegmentId}' is missing HNSW file '{hnswFileName}'.");
            }

            if (vector.HasGraph)
            {
                string graphFileName = Path.GetFileName(VectorFieldFiles.GraphFile(info.SegmentId, vector));
                RequirePresentFile(source, graphFileName, $"Segment '{info.SegmentId}' is missing vector graph file '{graphFileName}'.");
            }
        }

        DeletionStateValidator.RequireFileIfSelected(info, source.EnumerateFiles());
    }

    /// <summary>
    /// Checks by name that every file of a segment is in the directory, without opening any. The container of a
    /// compound segment stands for the files packed into it.
    /// </summary>
    internal static void RequireFiles(SegmentInfo segment, IReadOnlySet<string> fileNames)
    {
        // A newer deletion file can have replaced the recorded one, so only the selected one counts.
        IEnumerable<string> suffixes = segment.IsCompoundFile
            ? [".cfs"]
            : RequiredCodecExtensions.Concat((segment.FormatVersions?.Keys ?? Enumerable.Empty<string>())
                .Where(static suffix => !suffix.EndsWith(".del", StringComparison.Ordinal)));
        foreach (string fileName in suffixes.Append(".seg").Select(suffix => segment.SegmentId + suffix))
        {
            if (!fileNames.Contains(fileName))
                throw new FileNotFoundException($"Segment file is missing: '{fileName}'.", fileName);
        }

        DeletionStateValidator.RequireFileIfSelected(new SegmentDescriptor(segment), fileNames);
    }

    private static void RequireNonEmptyFile(ISegmentFileSource source, string fileName)
    {
        RequirePresentFile(source, fileName, $"Segment file is missing: '{fileName}'.");
        if (source.GetFileLength(fileName) <= 0)
            throw new InvalidDataException($"Required segment file is empty: '{fileName}'.");
    }

    private static void RequirePresentFile(ISegmentFileSource source, string fileName, string message)
    {
        if (!source.FileExists(fileName))
            throw new FileNotFoundException(message, fileName);
    }
}
