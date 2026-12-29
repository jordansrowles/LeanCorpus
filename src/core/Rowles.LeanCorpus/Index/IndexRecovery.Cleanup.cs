using System.Text.Json;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Serialisation;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index;

public static partial class IndexRecovery
{
    /// <summary>
    /// Deletes every <c>segments_N.pending</c> marker. A marker left at open belongs to a commit that
    /// was prepared but never committed: the writer closed, crashed or failed to roll it back. Such a
    /// commit is abandoned, so it is never published; the orphaned segment cleanup that follows
    /// removes its files.
    /// </summary>
    private static void DiscardPendingCommits(string directoryPath)
    {
        foreach (var pendingFile in FileOpenRetry.GetFiles(directoryPath, "segments_*.pending"))
        {
            try { FileOpenRetry.Delete(pendingFile); }
            catch (Exception ex) { Diagnostics.LeanCorpusActivitySource.TraceSwallowed(ex, "abandoned pending commit delete"); }
        }
    }

    /// <summary>
    /// Removes temp files left by interrupted write-then-rename commits.
    /// </summary>
    private static void CleanupTempFiles(string directoryPath, CodecCatalog catalog)
    {
        if (!FileOpenRetry.DirectoryExists(directoryPath))
            return;

        foreach (var tmpFile in FileOpenRetry.EnumerateFiles(directoryPath, "*"))
        {
            if (!SegmentFileSet.IsRegisteredTemporaryFileName(Path.GetFileName(tmpFile), catalog))
                continue;

            try { FileOpenRetry.Delete(tmpFile); } catch (Exception ex) { Diagnostics.LeanCorpusActivitySource.TraceSwallowed(ex, "temp file cleanup"); }
        }
    }

    /// <summary>
    /// Removes unreferenced segment files and prunes obsolete deletion generations for
    /// active segments. SegmentFileSet is the physical file ownership authority.
    /// </summary>
    private static void CleanupOrphanedSegments(
        string directoryPath,
        List<Segment.SegmentInfo> activeSegments,
        CodecCatalog catalog)
    {
        var activeSegmentIds = activeSegments.Select(static segment => segment.SegmentId).ToList();
        var retainedSegmentIds = GetRetainedSegmentIds(directoryPath);
        retainedSegmentIds.UnionWith(activeSegmentIds);
        string[] fileNames = FileOpenRetry.EnumerateFiles(directoryPath, "*")
            .Select(Path.GetFileName)
            .Where(static fileName => fileName is not null)
            .Select(static fileName => fileName!)
            .ToArray();
        using var directory = new MMapDirectory(directoryPath);

        foreach (string segmentId in SegmentFileSet.FindSegmentIds(fileNames, catalog))
        {
            if (retainedSegmentIds.Contains(segmentId))
                continue;

            SegmentFileSet.FromFileNames(segmentId, fileNames, catalog)
                .DeleteAllOwnedFiles(directory, "orphan cleanup");
        }

        List<CommitData> commits = ReadRetainedCommits(directoryPath, includePrepared: true);
        var segmentInfosById = activeSegments.ToDictionary(static segment => segment.SegmentId, StringComparer.Ordinal);
        foreach (string segmentId in retainedSegmentIds)
        {
            if (!segmentInfosById.TryGetValue(segmentId, out var segmentInfo))
            {
                string segmentPath = Path.Combine(directoryPath, segmentId + ".seg");
                if (!FileOpenRetry.FileExists(segmentPath))
                    continue;
                try
                {
                    segmentInfo = Segment.SegmentInfo.ReadFrom(segmentPath);
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
                {
                    // Its commit was just rejected, or is an older one. All its files stay.
                    Diagnostics.LeanCorpusActivitySource.TraceSwallowed(exception, "obsolete deletion generation cleanup");
                    continue;
                }
            }

            var protectedGenerations = new HashSet<int?> { segmentInfo.DelGeneration };
            protectedGenerations.UnionWith(GetRetainedDeletionGenerations(commits, segmentInfo));
            SegmentFileSet.FromFileNames(segmentId, fileNames, catalog)
                .PruneDeletionFiles(directory, protectedGenerations, "obsolete deletion generation cleanup");
        }
    }

    internal static HashSet<string> GetRetainedSegmentIds(string directoryPath)
    {
        var segmentIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (CommitData commit in ReadRetainedCommits(directoryPath, includePrepared: false))
            segmentIds.UnionWith(commit.Segments);
        return segmentIds;
    }

    /// <summary>Reads every commit in the directory that recovery could select.</summary>
    internal static List<CommitData> ReadRetainedCommits(string directoryPath, bool includePrepared)
    {
        var commits = new List<CommitData>();
        foreach (var (generation, commitPath) in FindCommitFiles(directoryPath, includePrepared))
        {
            try
            {
                string? json = CommitFileFormat.TryReadJson(commitPath);
                if (json is null)
                    continue;
                var commitData = JsonSerializer.Deserialize(json, LeanCorpusJsonContext.Default.CommitData);
                if (commitData is null || commitData.Generation != generation)
                    continue;
                commitData.Validate();
                commits.Add(commitData);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException)
            {
                // A malformed historical commit cannot be selected by recovery.
            }
        }

        return commits;
    }

    /// <summary>Returns the deletion generations of a segment that the given commits need a file for.</summary>
    internal static HashSet<int?> GetRetainedDeletionGenerations(
        List<CommitData> commits,
        Segment.SegmentInfo segmentInfo)
    {
        var generations = new HashSet<int?>();
        foreach (CommitData commitData in commits)
        {
            try
            {
                for (int i = 0; i < commitData.Segments.Count; i++)
                {
                    if (!string.Equals(commitData.Segments[i], segmentInfo.SegmentId, StringComparison.Ordinal))
                        continue;

                    SegmentCommitState state = commitData.GetSegmentState(i)
                        ?? SegmentCommitState.FromSegmentInfo(segmentInfo);
                    var resolved = segmentInfo.DeepCopy();
                    state.ApplyTo(resolved);
                    if (Segment.DeletionStateValidator.RequiresFile(resolved))
                        generations.Add(resolved.DelGeneration);
                }
            }
            catch (InvalidDataException)
            {
                // A malformed historical commit cannot be selected by recovery.
            }
        }

        return generations;
    }
}
