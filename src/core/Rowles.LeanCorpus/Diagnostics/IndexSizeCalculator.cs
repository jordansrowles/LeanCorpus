using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Diagnostics;

/// <summary>
/// Calculates and reports the on-disk size of an index and its segments.
/// </summary>
public static class IndexSizeCalculator
{
    /// <summary>
    /// Calculates the total index size and per-segment breakdown.
    /// </summary>
    public static IndexSizeReport Calculate(string directoryPath)
    {
        if (!FileOpenRetry.DirectoryExists(directoryPath))
            throw new DirectoryNotFoundException($"Index directory not found: {directoryPath}");

        var allFiles = FileOpenRetry.GetFiles(directoryPath);
        long totalSize = 0;
        long commitFileSize = 0;
        long statsFileSize = 0;
        var segmentIds = SegmentFileSet.FindSegmentIds(allFiles).ToHashSet(StringComparer.Ordinal);
        var segmentReports = new Dictionary<string, SegmentSizeReport>(StringComparer.Ordinal);

        foreach (var file in allFiles)
        {
            var metadata = FileOpenRetry.GetFileMetadata(file);
            long size = metadata.Length;
            totalSize += size;
            string name = metadata.Name;

            if (name.StartsWith("segments_", StringComparison.Ordinal))
            {
                commitFileSize += size;
                continue;
            }

            if (name.StartsWith("stats_", StringComparison.Ordinal))
            {
                statsFileSize += size;
                continue;
            }

            // Statistics, deletion and vector files carry more than an extension after the segment name.
            string ext = metadata.Extension;
            if (string.IsNullOrEmpty(ext)
                || !SegmentFileSet.TryGetOwnerCandidate(name, out string? segName)
                || !segmentIds.Contains(segName))
                continue;

            if (!segmentReports.TryGetValue(segName, out var segReport))
            {
                segReport = new SegmentSizeReport { SegmentName = segName };
                segmentReports[segName] = segReport;
            }
            segReport.AddFile(ext, size);
        }

        return new IndexSizeReport
        {
            DirectoryPath = directoryPath,
            TotalSizeBytes = totalSize,
            CommitFileSizeBytes = commitFileSize,
            StatsFileSizeBytes = statsFileSize,
            Segments = segmentReports.Values.OrderBy(s => s.SegmentName).ToList()
        };
    }
}
