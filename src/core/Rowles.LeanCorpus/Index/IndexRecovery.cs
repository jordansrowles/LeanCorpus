using System.Text.Json;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Serialisation;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Index.Compatibility;

namespace Rowles.LeanCorpus.Index;

/// <summary>
/// Lightweight crash recovery for LeanCorpus indices.
/// On startup: validates the latest commit, falls back to prior generations on corruption,
/// and cleans up orphaned segment files and temp files.
/// </summary>
public static partial class IndexRecovery
{
    /// <summary>
    /// Attempts to load the latest valid commit from the index directory.
    /// Tries generations from highest to lowest. Returns null if no valid commit exists.
    /// </summary>
    /// <param name="directoryPath">The index directory.</param>
    /// <param name="cleanupOrphans">
    /// When <c>true</c>, deletes orphan segment files and stale temp files, unless a writer has the index open: its
    /// unpublished files look like orphans. The write lock is held meanwhile, so no writer can open the index.
    /// When <c>false</c> (reader-side polling), only inspects the directory and never mutates it because
    /// reader threads must not race the writer by deleting in-flight segment files.
    /// </param>
    /// <param name="catalog">The immutable codec catalogue used for file validation and temporary-file recognition.</param>
    public static RecoveryResult? RecoverLatestCommit(
        string directoryPath,
        bool cleanupOrphans = true,
        CodecCatalog? catalog = null)
    {
        if (!cleanupOrphans || !FileOpenRetry.DirectoryExists(directoryPath))
            return RecoverLatestCommit(directoryPath, cleanupOrphans: false, catalog, beforeMutation: null);

        string lockPath = Path.Combine(directoryPath, "write.lock");
        Stream writeLock;
        try
        {
            writeLock = FileOpenRetry.OpenWriteLock(lockPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return RecoverLatestCommit(directoryPath, cleanupOrphans: false, catalog, beforeMutation: null);
        }

        try
        {
            return RecoverLatestCommit(directoryPath, cleanupOrphans: true, catalog, beforeMutation: null);
        }
        finally
        {
            FileOpenRetry.ReleaseWriteLock(writeLock, lockPath);
        }
    }

    /// <summary>
    /// Selects the latest commit for a searcher. Unless the mode is <see cref="FileCheckMode.OnOpen"/>, only the
    /// structure of files over <see cref="FullyReadBytes"/> is validated (ADR066).
    /// </summary>
    internal static RecoveryResult? RecoverForSearch(string directoryPath, CodecCatalog catalog, FileCheckMode mode)
        => RecoverLatestCommit(directoryPath, cleanupOrphans: false, catalog, beforeMutation: null,
            structureOnly: mode != FileCheckMode.OnOpen);

    private const string PreparedSuffix = ".pending";

    /// <summary>Files up to this size are always read in full.</summary>
    internal const int FullyReadBytes = 64 * 1024;

    internal static RecoveryResult? RecoverLatestCommit(
        string directoryPath,
        bool cleanupOrphans,
        CodecCatalog? catalog,
        Action<RecoveryResult>? beforeMutation,
        bool structureOnly = false)
    {
        catalog ??= CodecCatalog.Default;
        using var activity = Diagnostics.LeanCorpusActivitySource.Source.StartActivity(
            Diagnostics.LeanCorpusActivitySource.Recovery);
        activity?.SetTag("index.recovery.cleanup_orphans", cleanupOrphans);
        var trace = new RecoveryTrace(activity);
        try
        {
            var result = RecoverLatestCommitCore(directoryPath, cleanupOrphans, catalog, beforeMutation, trace, structureOnly);
            activity?.SetTag("index.recovery.outcome", result is null ? "empty" : "selected");
            return result;
        }
        catch (Exception) when (trace.RefusalOutcome is not null)
        {
            activity?.SetTag("index.recovery.outcome", trace.RefusalOutcome);
            Diagnostics.LeanCorpusMaintenanceMetrics.RecordRecoveryRefusal(trace.RefusalOutcome);
            throw;
        }
    }

    private static RecoveryResult? RecoverLatestCommitCore(
        string directoryPath,
        bool cleanupOrphans,
        CodecCatalog catalog,
        Action<RecoveryResult>? beforeMutation,
        RecoveryTrace trace,
        bool structureOnly)
    {
        var activity = trace.Activity;
        if (cleanupOrphans)
        {
            RecoveryResult? committed = null;
            List<CommitRejection>? committedRejections = null;
            var existingCommits = FindCommitFiles(directoryPath);
            for (int index = 0; index < existingCommits.Count; index++)
            {
                var (generation, file) = existingCommits[index];
                committed = TryLoadCommit(directoryPath, file, generation, catalog, wasFallback: index > 0, out var rejection);
                if (rejection is not null)
                    (committedRejections ??= []).Add(rejection);
                StopIfUndecidable(directoryPath, rejection, trace, forWriting: true, committedRejections);
                if (committed is not null)
                    break;
            }
            if (committed is not null)
                beforeMutation?.Invoke(committed);

            CheckPendingCommits(directoryPath, catalog, committed, beforeMutation, trace);

            CleanupTempFiles(directoryPath, catalog);
            DiscardPendingCommits(directoryPath);

            // Cleanup changes no commit file, so validating the commits again would select the same one.
            if (committed is not null)
            {
                activity?.SetTag("index.recovery.commit_count", existingCommits.Count);
                foreach (CommitRejection rejection in committedRejections ?? [])
                    RecordRejection(activity, rejection);
                return Select(committed, committedRejections, directoryPath, cleanupOrphans: true, catalog, activity);
            }
        }

        var commitFiles = FindCommitFiles(directoryPath);
        // Without the write lock, a writer can replace the newest commit while the folder is listed. The list can then hold
        // neither, and only an older commit that the writer keeps. A second list shows the new one.
        if (!cleanupOrphans && commitFiles.Count > 0 && FindCommitFiles(directoryPath) is { Count: > 0 } relisted
            && relisted[0].Generation > commitFiles[0].Generation)
            commitFiles = relisted;
        List<CommitRejection>? rejections = null;
        // Try each commit from newest to oldest
        for (int commitIndex = 0; commitIndex < commitFiles.Count; commitIndex++)
        {
            var (generation, filePath) = commitFiles[commitIndex];
            var result = TryLoadCommit(directoryPath, filePath, generation, catalog, wasFallback: commitIndex > 0, out var rejection, structureOnly);
            if (rejection is not null)
            {
                // Without the write lock, a writer may have published a newer commit since the files were listed and
                // deleted what this one needs. That is no damage, and an older commit must not be chosen instead.
                if (!cleanupOrphans && FindCommitFiles(directoryPath) is { Count: > 0 } latest && latest[0].Generation > commitFiles[0].Generation)
                {
                    commitFiles = latest;
                    rejections = null;
                    commitIndex = -1;
                    continue;
                }

                RecordRejection(activity, rejection);
                StopIfUndecidable(directoryPath, rejection, trace, forWriting: cleanupOrphans);
                (rejections ??= []).Add(rejection);
            }
            if (result is not null)
            {
                activity?.SetTag("index.recovery.commit_count", commitFiles.Count);
                return Select(result, rejections, directoryPath, cleanupOrphans, catalog, activity);
            }
        }

        activity?.SetTag("index.recovery.commit_count", commitFiles.Count);
        if (commitFiles.Count == 0)
            return null;

        // Commit files exist but none validated. The index is corrupt: refuse to open
        // silently as an empty index, which would mask data loss.
        activity?.SetTag("index.recovery.rejected_commits", rejections?.Count ?? 0);
        trace.RefusalOutcome = "corrupt";
        throw new InvalidDataException(
            $"Index at '{directoryPath}' is corrupt: {commitFiles.Count} commit file(s) found but none reference a valid set of segment files. "
            + "Rejected: " + string.Join("; ", rejections?.Select(static rejection => rejection.Describe()) ?? []) + ".");
    }

    private static void CheckPendingCommits(
        string directoryPath,
        CodecCatalog catalog,
        RecoveryResult? committed,
        Action<RecoveryResult>? beforeMutation,
        RecoveryTrace trace)
    {
        foreach (string pending in FileOpenRetry.GetFiles(directoryPath, "segments_*.pending"))
        {
            string name = Path.GetFileName(pending);
            if (!int.TryParse(name.AsSpan("segments_".Length, name.Length - "segments_".Length - ".pending".Length), out int generation)
                || FileOpenRetry.FileExists(Path.Combine(directoryPath, $"segments_{generation}")))
                continue;

            var candidate = TryLoadCommit(directoryPath, pending, generation, catalog, wasFallback: false, out var pendingRejection);
            StopIfUndecidable(directoryPath, pendingRejection, trace, forWriting: false, pendingRejection is null ? null : [pendingRejection]);
            if (candidate is null)
                continue;
            using var directory = new MMapDirectory(directoryPath);
            if (committed is not null)
                VectorMutationGuard.EnsureCanRewrite(directory, committed.SegmentInfos);
            VectorMutationGuard.EnsureCanRewrite(directory, candidate.SegmentInfos);
            beforeMutation?.Invoke(candidate);
        }
    }

    private static RecoveryResult Select(
        RecoveryResult result,
        List<CommitRejection>? rejections,
        string directoryPath,
        bool cleanupOrphans,
        CodecCatalog catalog,
        System.Diagnostics.Activity? activity)
    {
        activity?.SetTag("index.commit_generation", result.Generation);
        activity?.SetTag("index.recovery.fallback", result.WasFallback);
        activity?.SetTag("index.recovery.rejected_commits", rejections?.Count ?? 0);
        if (result.WasFallback)
            Diagnostics.LeanCorpusMaintenanceMetrics.RecordRecoveryFallback();
        if (cleanupOrphans)
            CleanupOrphanedSegments(directoryPath, result.SegmentInfos, catalog);
        return result;
    }

    // A mapping failure means the file was never examined. Falling back would select an older commit
    // on a resource limit and, on the writer side, delete the newer commit's segments as orphans.
    // A writer also stops when a file could not be read. It would publish its next commit over the
    // newer one, which may be readable again by then.
    private static void StopIfUndecidable(string directoryPath, CommitRejection? rejection, RecoveryTrace trace, bool forWriting,
        List<CommitRejection>? unrecorded = null)
    {
        if (rejection is null || (rejection.Reason is not RecoveryRejectionReason.MappingFailed
                && !(forWriting && rejection.Reason is RecoveryRejectionReason.AccessDenied or RecoveryRejectionReason.IoError)))
            return;

        trace.RefusalOutcome = rejection.ReasonTag;
        foreach (CommitRejection rejected in unrecorded ?? [])
            RecordRejection(trace.Activity, rejected);
        throw new IOException(
            $"Index at '{directoryPath}' could not be validated: {rejection.Describe()}. No commit was selected and no "
            + "files were changed. "
            + (rejection.Reason is RecoveryRejectionReason.MappingFailed
                ? "Release other searchers or free memory and retry."
                : "Check that the file can be read and retry."),
            rejection.Exception);
    }

    private static void RecordRejection(System.Diagnostics.Activity? activity, CommitRejection rejection)
    {
        Diagnostics.LeanCorpusMaintenanceMetrics.RecordRecoveryRejection(rejection.ReasonTag);
        System.Diagnostics.Debug.WriteLine($"LeanCorpus recovery rejected {rejection.Describe()}");
        activity?.AddEvent(new System.Diagnostics.ActivityEvent(
            "index.recovery.commit_rejected",
            tags: new System.Diagnostics.ActivityTagsCollection
            {
                { "index.commit_generation", rejection.Generation },
                { "index.recovery.reason", rejection.ReasonTag },
                { "index.file_name", rejection.FileName },
                { "exception.type", rejection.Exception?.GetType().Name },
                { "exception.message", rejection.Exception?.Message }
            }));
    }

    /// <summary>
    /// Returns the highest commit generation named by a <c>segments_N</c> file, or 0 when there is none.
    /// Reads only the directory listing: the commit itself may still be invalid.
    /// </summary>
    internal static int NewestCommitGenerationOnDisk(string directoryPath)
    {
        int newest = 0;
        foreach (var (generation, _) in FindCommitFiles(directoryPath))
            newest = Math.Max(newest, generation);
        return newest;
    }

    /// <summary>
    /// Lists the commit files, newest first. A folder is not listed at a single moment: when a writer publishes a commit
    /// and deletes the one before it in the meantime, the list can miss both. So that an index in use never looks empty,
    /// a list without any commit is made again.
    /// </summary>
    internal static List<(int Generation, string FilePath)> FindCommitFiles(string directoryPath, bool includePrepared = false)
    {
        const int maxAttempts = 5;
        var result = new List<(int Generation, string FilePath)>();
        for (int attempt = 0; attempt < maxAttempts && result.Count == 0 && FileOpenRetry.DirectoryExists(directoryPath); attempt++)
        {
            foreach (var file in FileOpenRetry.GetFiles(directoryPath, "segments_*"))
            {
                var fileName = Path.GetFileName(file);
                if (includePrepared && fileName.EndsWith(PreparedSuffix, StringComparison.Ordinal))
                    fileName = fileName[..^PreparedSuffix.Length];
                // The names of temporary and prepared files do not end in a number.
                if (int.TryParse(fileName.AsSpan("segments_".Length), out int generation))
                    result.Add((generation, file));
            }
        }

        // Sort descending by generation (newest first)
        result.Sort(static (left, right) => right.Generation.CompareTo(left.Generation));
        return result;
    }

    /// <summary>
    /// Tries to load and validate a specific commit file.
    /// Returns null if the file is corrupt or references missing or unreadable segments, with the
    /// first reason in <paramref name="rejection"/>.
    /// Validates required logical structure and codec bodies for every referenced segment.
    /// </summary>
    private static RecoveryResult? TryLoadCommit(
        string directoryPath,
        string commitFilePath,
        int generation,
        CodecCatalog catalog,
        bool wasFallback,
        out CommitRejection? rejection,
        bool structureOnly = false)
    {
        string commitFileName = Path.GetFileName(commitFilePath);
        string currentFile = commitFileName;
        rejection = null;
        try
        {
            var json = CommitFileFormat.TryReadJson(commitFilePath);
            if (json is null)
                return Reject(out rejection, generation, RecoveryRejectionReason.InvalidData, commitFileName, "unreadable commit frame");
            var commitData = JsonSerializer.Deserialize(json, LeanCorpusJsonContext.Default.CommitData);
            if (commitData is null || commitData.Segments is null)
                return Reject(out rejection, generation, RecoveryRejectionReason.InvalidData, commitFileName, "commit has no segment list");

            try { commitData.Validate(); }
            catch (InvalidDataException exception)
            {
                return Reject(out rejection, generation, RecoveryRejectionReason.InvalidData, commitFileName, exception: exception);
            }

            if (commitData.Generation != generation)
                return Reject(out rejection, generation, RecoveryRejectionReason.InvalidData, commitFileName,
                    $"commit records generation {commitData.Generation}");

            using var directory = new MMapDirectory(directoryPath);
            var listing = new Segment.DirectoryListing(directory);
            var validSegments = new List<string>(commitData.Segments.Count);
            var resolvedSegments = new List<Segment.SegmentInfo>(commitData.Segments.Count);
            for (int i = 0; i < commitData.Segments.Count; i++)
            {
                string segId = commitData.Segments[i];
                currentFile = segId + ".seg";
                var segmentInfo = Segment.SegmentInfo.ReadFrom(Path.Combine(directoryPath, currentFile));
                if (!string.Equals(segmentInfo.SegmentId, segId, StringComparison.Ordinal))
                    return Reject(out rejection, generation, RecoveryRejectionReason.InvalidData, currentFile,
                        $"segment metadata names '{segmentInfo.SegmentId}'");
                commitData.GetSegmentState(i)?.ApplyTo(segmentInfo);

                var segmentRejection = ValidateSegment(directory, listing, segmentInfo, catalog, structureOnly);
                if (segmentRejection is { } failed)
                    return Reject(out rejection, generation, failed.Reason, failed.FileName, failed.Detail, failed.Exception);
                validSegments.Add(segId);
                resolvedSegments.Add(segmentInfo);
            }
            // Merged segments that another process deleted would otherwise be remembered for good.
            if (structureOnly && directory.CheckedFiles.SegmentCount > 2 * validSegments.Count)
                directory.CheckedFiles.PruneSegments(directory.ListAll().ToHashSet(StringComparer.Ordinal));

            return new RecoveryResult
            {
                Generation = generation,
                ContentToken = commitData.ContentToken,
                FieldAnalysisIdentities = commitData.FieldAnalysisIdentities,
                FieldUsages = commitData.FieldUsages,
                SegmentIds = validSegments,
                SegmentInfos = resolvedSegments,
                CommitFilePath = commitFilePath,
                WasFallback = wasFallback
            };
        }
        catch (Exception exception) when (exception is JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return Reject(out rejection, generation, Classify(exception), MappedFileName(exception) ?? currentFile, exception: exception);
        }
    }

    private static RecoveryResult? Reject(
        out CommitRejection? rejection,
        int generation,
        RecoveryRejectionReason reason,
        string? fileName,
        string? detail = null,
        Exception? exception = null)
    {
        rejection = new CommitRejection(generation, reason, fileName, detail, exception);
        return null;
    }

    private static RecoveryRejectionReason Classify(Exception exception) => exception switch
    {
        IndexInputMappingException => RecoveryRejectionReason.MappingFailed,
        FileNotFoundException or DirectoryNotFoundException => RecoveryRejectionReason.MissingFile,
        // Every codec frame error code describes the file's contents (magic, lengths, checksum, version).
        CodecFileException or EndOfStreamException or InvalidDataException or JsonException => RecoveryRejectionReason.InvalidData,
        UnauthorizedAccessException => RecoveryRejectionReason.AccessDenied,
        IOException { InnerException: UnauthorizedAccessException } => RecoveryRejectionReason.AccessDenied,
        _ => RecoveryRejectionReason.IoError
    };

    /// <summary>Why recovery did not select a commit. Values are a bounded telemetry vocabulary.</summary>
    internal enum RecoveryRejectionReason
    {
        /// <summary>A referenced file or directory does not exist.</summary>
        MissingFile,
        /// <summary>A file was read and its contents are invalid, truncated or unsupported.</summary>
        InvalidData,
        /// <summary>A file opened but could not be memory-mapped; its contents were never examined.</summary>
        MappingFailed,
        /// <summary>The process was denied access to a file.</summary>
        AccessDenied,
        /// <summary>Any other input or output failure.</summary>
        IoError
    }

    private sealed record SegmentRejection(RecoveryRejectionReason Reason, string? FileName, string? Detail, Exception? Exception);

    internal sealed record CommitRejection(
        int Generation,
        RecoveryRejectionReason Reason,
        string? FileName,
        string? Detail,
        Exception? Exception)
    {
        internal string ReasonTag => Reason switch
        {
            RecoveryRejectionReason.MissingFile => "missing_file",
            RecoveryRejectionReason.InvalidData => "invalid_data",
            RecoveryRejectionReason.MappingFailed => "mapping_failed",
            RecoveryRejectionReason.AccessDenied => "access_denied",
            _ => "io_error"
        };

        internal string Describe()
        {
            string? detail = Detail ?? Exception?.Message;
            string file = FileName is null ? "" : $", {FileName}";
            return detail is null
                ? $"segments_{Generation} ({ReasonTag}{file})"
                : $"segments_{Generation} ({ReasonTag}{file}: {detail})";
        }
    }

    // Carries the recovery activity and, when recovery refuses the index, the bounded refusal outcome.
    private sealed class RecoveryTrace(System.Diagnostics.Activity? activity)
    {
        internal System.Diagnostics.Activity? Activity { get; } = activity;
        internal string? RefusalOutcome { get; set; }
    }

    /// <summary>Result of crash recovery.</summary>
    public sealed class RecoveryResult
    {
        /// <summary>Gets the generation number of the recovered commit.</summary>
        public int Generation { get; init; }

        /// <summary>Gets the logical content token stored in the recovered commit.</summary>
        public long ContentToken { get; init; }

        /// <summary>Gets the segment IDs referenced by the recovered commit.</summary>
        public List<string> SegmentIds { get; init; } = [];

        /// <summary>
        /// Gets the analysis identity of every analysed field, or <see langword="null"/> when the commit
        /// predates recorded identities (ADR051).
        /// </summary>
        internal IReadOnlyDictionary<string, string>? FieldAnalysisIdentities { get; init; }
        internal IReadOnlyDictionary<string, Indexer.FieldUsage>? FieldUsages { get; init; }

        /// <summary>Gets immutable segment metadata overlaid with this commit's deletion state.</summary>
        internal List<Segment.SegmentInfo> SegmentInfos { get; init; } = [];

        /// <summary>Gets the file path of the commit file that was successfully loaded.</summary>
        public string CommitFilePath { get; init; } = "";

        /// <summary>Gets a value indicating whether recovery fell back to an older commit generation.</summary>
        public bool WasFallback { get; init; }
    }
}
