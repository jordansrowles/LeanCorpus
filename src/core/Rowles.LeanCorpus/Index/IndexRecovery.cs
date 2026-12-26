using System.Text.Json;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.Bkd;
using Rowles.LeanCorpus.Codecs.Postings;
using Rowles.LeanCorpus.Codecs.StoredFields;
using Rowles.LeanCorpus.Serialisation;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Index.Compatibility;

namespace Rowles.LeanCorpus.Index;

/// <summary>
/// Lightweight crash recovery for LeanCorpus indices.
/// On startup: validates the latest commit, falls back to prior generations on corruption,
/// and cleans up orphaned segment files and temp files.
/// </summary>
public static class IndexRecovery
{
    /// <summary>
    /// Attempts to load the latest valid commit from the index directory.
    /// Tries generations from highest to lowest. Returns null if no valid commit exists.
    /// </summary>
    /// <param name="directoryPath">The index directory.</param>
    /// <param name="cleanupOrphans">
    /// When <c>true</c>, deletes orphan segment files and stale temp files, unless a writer has the index open: its
    /// unpublished files look like orphans. The write lock is held meanwhile, so no writer can open the index.
    /// When <c>false</c> (reader-side polling), only inspects the directory and never mutates it —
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
        RecoveryResult? committed = null;
        List<CommitRejection>? committedRejections = null;
        int committedCommitCount = 0;
        if (cleanupOrphans)
        {
            var existingCommits = FindCommitFiles(directoryPath);
            committedCommitCount = existingCommits.Count;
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
            foreach (string pending in FileOpenRetry.GetFiles(directoryPath, "segments_*.pending"))
            {
                string name = Path.GetFileName(pending);
                if (int.TryParse(name.AsSpan("segments_".Length, name.Length - "segments_".Length - ".pending".Length), out int generation)
                    && !FileOpenRetry.FileExists(Path.Combine(directoryPath, $"segments_{generation}")))
                {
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
        }

        // Clean up any leftover temp files from interrupted commits (writer-side only).
        if (cleanupOrphans)
        {
            CleanupTempFiles(directoryPath, catalog);
            DiscardPendingCommits(directoryPath);

            // Cleanup changes no commit file, so validating the commits again would select the same one.
            if (committed is not null)
            {
                activity?.SetTag("index.recovery.commit_count", committedCommitCount);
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

            return new RecoveryResult
            {
                Generation = generation,
                ContentToken = commitData.ContentToken,
                FieldAnalysisIdentities = commitData.FieldAnalysisIdentities,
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

    private static SegmentRejection? ValidateSegment(
        MMapDirectory directory,
        Segment.DirectoryListing listing,
        Segment.SegmentInfo segInfo,
        CodecCatalog catalog,
        bool structureOnly)
    {
        string currentFile = segInfo.SegmentId + ".seg";
        try
        {
            string segId = segInfo.SegmentId;
            string directoryPath = directory.DirectoryPath;
            var basePath = Path.Combine(directoryPath, segId);

            var deletions = Segment.DeletionStateValidator.Validate(basePath, segInfo);
            if (!deletions.IsValid)
                return new SegmentRejection(
                    deletions.Exception is { } unread ? Classify(unread) : RecoveryRejectionReason.InvalidData,
                    currentFile, "deletion state is invalid", deletions.Exception);

            using Segment.ISegmentFileSource source = segInfo.IsCompoundFile
                ? new Segment.CompoundSegmentFileSource(directory, segId, listing)
                : new Segment.LooseSegmentFileSource(directory, segId, listing);
            Segment.SegmentStructureValidator.ValidateRequiredFiles(
                new Segment.SegmentDescriptor(segInfo), source);

            // Without this, a lost doc values file only shows as wrong results.
            foreach (string suffix in Segment.SegmentFormatVersions.FindMissing(segInfo, source.EnumerateFiles().ToHashSet(StringComparer.Ordinal)))
            {
                string missing = segId + suffix;
                if (!catalog.TryMatchFile(missing, out var lost) || lost is null || !IsRecoverableQueryAccelerator(lost))
                    return new SegmentRejection(RecoveryRejectionReason.MissingFile, missing, "the segment was written with this file", null);
            }

            string? container = segInfo.IsCompoundFile ? segId + ".cfs" : null;
            var containerStamp = container is null ? default : FileStamp.Of(Path.Combine(directoryPath, container));
            bool containerChecked = container is not null;
            foreach (var fileName in source.EnumerateFiles())
            {
                if (!catalog.TryMatchFile(fileName, out var descriptor) ||
                    descriptor?.CurrentFormatVersion is null)
                {
                    continue;
                }

                // Only the deletion generation this commit selects belongs to it. Superseded generations
                // are pruned after each commit, possibly while this validation runs, and are never read.
                if (Segment.SegmentFileSet.IsUnselectedGenerationFile(segId, fileName, segInfo.DelGeneration, catalog))
                    continue;

                // BKD files and vector graphs are query accelerators backed by authoritative data.
                // Their readers validate them and fall back to exact routes when corrupt.
                if (IsRecoverableQueryAccelerator(descriptor))
                {
                    containerChecked = false;
                    continue;
                }

                currentFile = fileName;
                using var input = source.OpenInput(fileName);
                if (Segment.SegmentFormatVersions.FindMismatch(segInfo, fileName, input) is { } mismatch)
                    return new SegmentRejection(RecoveryRejectionReason.InvalidData, fileName, mismatch, null);
                if (directory.FileExists(fileName))
                {
                    var stamp = FileStamp.Of(Path.Combine(directoryPath, fileName));
                    if (ValidateCodecFile(input, descriptor, segInfo.DocCount, structureOnly))
                        directory.CheckedFiles.RecordValid(fileName, stamp);
                }
                else
                {
                    containerChecked &= ValidateCodecFile(
                        input, descriptor, segInfo.DocCount, structureOnly);
                }
            }

            if (containerChecked)
                directory.CheckedFiles.RecordValid(container!, containerStamp);

            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException
            or UnauthorizedAccessException or JsonException)
        {
            return new SegmentRejection(Classify(ex), MappedFileName(ex) ?? currentFile, null, ex);
        }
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

    private static string? MappedFileName(Exception exception)
        => exception is IndexInputMappingException mapping ? Path.GetFileName(mapping.FilePath) : null;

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

    // A Float32 vector graph (ADR052) is rebuildable: a corrupt one falls back to exact search.
    private static bool IsRecoverableQueryAccelerator(CodecFileDescriptor descriptor)
        => descriptor.FormatId is "leancorpus.numeric-structures.bkd"
            or "leancorpus.numeric-structures.int64-bkd"
            or "leancorpus.vectors.graph";

    /// <summary>Checks a file's contents in steps that the pacer controls, and disposes its input.</summary>
    internal static void CheckContents(IndexInput input, CodecFileDescriptor descriptor, int maxDoc, FileReadPacer pacer)
    {
        using var inputLifetime = input;
        if (HasCanonicalFrameMagic(input))
        {
            using var canonical = CodecFileReader.Open(input, descriptor);
            canonical.ValidateChecksum(pacer);
            return;
        }

        // Readers fall back to exact routes when a legacy accelerator does not validate, as recovery does.
        if (!IsRecoverableQueryAccelerator(descriptor))
            ValidateUnframedFile(input, descriptor, maxDoc);
    }

    /// <summary>Validates a file and returns whether its contents were read, rather than its structure only.</summary>
    private static bool ValidateCodecFile(IndexInput input, CodecFileDescriptor descriptor, int maxDoc, bool structureOnly)
    {
        using var inputLifetime = input;
        if (descriptor.FormatId == "leancorpus.field-lengths.data")
        {
            Codecs.DocValues.FieldLengthReader.Validate(input, maxDoc);
            return true;
        }
        if (HasCanonicalFrameMagic(input))
        {
            using var canonical = CodecFileReader.Open(input, descriptor);
            if (structureOnly && input.Length > FullyReadBytes)
                return false;
            canonical.ValidateChecksum();
            return true;
        }

        ValidateUnframedFile(input, descriptor, maxDoc);
        return true;
    }

    private static void ValidateUnframedFile(IndexInput input, CodecFileDescriptor descriptor, int maxDoc)
    {

        if (descriptor.SupportedVersions.Any(static version =>
                version.IsReadable && (version.LegacyFraming & CodecLegacyFraming.Headerless) != 0))
        {
            switch (descriptor.FormatId)
            {
                case "leancorpus.numeric-structures.numeric-index":
                    _ = NumericIndexCodec.ReadDouble(input);
                    return;
                case "leancorpus.numeric-structures.int64-numeric-index":
                    _ = NumericIndexCodec.ReadInt64(input);
                    return;
                case "leancorpus.deletes.live-docs":
                    _ = Segment.LiveDocs.Deserialise(input, maxDoc);
                    return;
                case "leancorpus.deletes.parent-bitset":
                    _ = Segment.ParentBitSet.ReadFrom(input);
                    return;
                default:
                    if (descriptor.ValidationHandler is null)
                    {
                        throw new InvalidDataException(
                            $"Headerless codec format '{descriptor.FormatId}' has no recovery validation handler.");
                    }
                    descriptor.ValidationHandler.Validate(input);
                    return;
            }
        }

        switch (descriptor.FormatId)
        {
            case "leancorpus.postings.data":
                ValidateLegacyVersion(PostingsFileHeader.ReadVersion(input), descriptor);
                return;
            case "leancorpus.stored-fields.data":
                using (var data = StoredFieldsCodecFiles.OpenData(input))
                    ValidateLegacyVersion(data.Version, descriptor);
                return;
            case "leancorpus.stored-fields.index":
                using (var index = StoredFieldsCodecFiles.OpenIndex(input))
                    ValidateLegacyVersion(index.Version, descriptor);
                return;
            default:
                using (var legacy = LegacyCodecFileReader.Open(input, descriptor))
                    ValidateLegacyVersion(legacy.Metadata.FormatVersion, descriptor);
                return;
        }
    }

    private static bool HasCanonicalFrameMagic(IndexInput input)
    {
        if (input.Length - input.Position < sizeof(int))
            return false;

        long start = input.Position;
        uint magic = unchecked((uint)input.ReadInt32());
        input.Seek(start);
        return magic == CodecFileWriter.Magic;
    }

    private static void ValidateLegacyVersion(int version, CodecFileDescriptor descriptor)
    {
        if (!descriptor.SupportedVersions.Any(candidate => candidate.Version == version && candidate.IsReadable))
        {
            throw new InvalidDataException(
                $"Codec format '{descriptor.FormatId}' uses unreadable legacy version {version}.");
        }
    }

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

        /// <summary>Gets immutable segment metadata overlaid with this commit's deletion state.</summary>
        internal List<Segment.SegmentInfo> SegmentInfos { get; init; } = [];

        /// <summary>Gets the file path of the commit file that was successfully loaded.</summary>
        public string CommitFilePath { get; init; } = "";

        /// <summary>Gets a value indicating whether recovery fell back to an older commit generation.</summary>
        public bool WasFallback { get; init; }
    }
}
