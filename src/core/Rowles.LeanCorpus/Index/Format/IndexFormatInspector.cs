using System.Diagnostics;
using System.Text.Json;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Format;

/// <summary>
/// Inspects LeanCorpus index directories and reports the detected on-disk format.
/// </summary>
public static partial class IndexFormatInspector
{
    private static readonly string[] RequiredExtensions = [".seg", ".dic", ".pos", ".fdt", ".fdx", ".nrm"];

    /// <summary>
    /// Inspects the latest readable commit in <paramref name="directory"/>.
    /// </summary>
    /// <param name="directory">The index directory to inspect.</param>
    /// <param name="options">Inspection options.</param>
    /// <returns>The detected index format inventory.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="directory"/> is <c>null</c>.</exception>
    public static IndexFormatInventory Inspect(MMapDirectory directory, IndexFormatInspectionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(directory);

        var sw = Stopwatch.StartNew();
        using var activity = LeanCorpusActivitySource.Source.StartActivity(LeanCorpusActivitySource.FormatInspect);
        IndexFormatInventory? inventory = null;
        var succeeded = false;
        try
        {
            inventory = InspectCore(directory, options);
            succeeded = true;
            return inventory;
        }
        finally
        {
            sw.Stop();
            activity?.SetTag("operation.succeeded", succeeded);
            if (inventory is not null)
            {
                if (inventory.CommitGeneration is int commitGeneration)
                    activity?.SetTag("index.commit_generation", commitGeneration);
                activity?.SetTag("index.segment_count", inventory.Segments.Count);
                activity?.SetTag("index.orphan_file_count", inventory.OrphanFiles.Count);
                activity?.SetTag("index.issue_count", inventory.Issues.Count);
                int legacySegments = inventory.Issues.Count(static issue => issue.Code == IndexCheckIssueCodes.PositionContractNotRecorded);
                activity?.SetTag("index.legacy_segment_count", legacySegments);
                LeanCorpusMaintenanceMetrics.RecordLegacyPositionSegments(legacySegments);
                activity?.SetTag("index.has_unsupported_future_format", inventory.HasUnsupportedFutureFormat);
            }

            LeanCorpusMaintenanceMetrics.RecordFormatInspect(sw.Elapsed, succeeded);
        }
    }

    internal static (IReadOnlyList<CodecFileInventory> Files, IReadOnlyList<IndexCheckIssue> Issues) InspectSegmentFiles(
        MMapDirectory directory,
        string segmentId,
        IndexFormatInspectionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(segmentId);
        options ??= new IndexFormatInspectionOptions();

        var issues = new List<IndexCheckIssue>();
        var files = new List<CodecFileInventory>();
        var compoundFileName = segmentId + ".cfs";
        var isCompound = directory.FileExists(compoundFileName);
        if (isCompound &&
            TryInspectDirectFile(directory, compoundFileName, segmentId, null, options, issues, out var container))
        {
            files.Add(container);
        }

        ISegmentFileSource? source = null;
        try
        {
            source = isCompound
                ? new CompoundSegmentFileSource(directory, segmentId)
                : new LooseSegmentFileSource(directory, segmentId);
            foreach (var fileName in source.EnumerateFiles())
            {
                var isCompoundMember = isCompound && !directory.FileExists(fileName);
                if (TryInspectFile(
                    source,
                    fileName,
                    segmentId,
                    null,
                    options,
                    issues,
                    isCompoundMember ? CodecPhysicalLocationKind.CompoundMember : CodecPhysicalLocationKind.LooseFile,
                    isCompoundMember ? compoundFileName : fileName,
                    isCompoundMember ? compoundFileName : null,
                    out var file))
                {
                    files.Add(file);
                }
            }

            ValidateCodecFamilies(source, files, segmentId, options, issues);
        }
        catch (Exception ex) when (isCompound && ex is IOException or InvalidDataException)
        {
            issues.Add(CreateIssue(
                IndexCheckSeverity.Error,
                IndexCheckIssueCodes.InvalidCodecMagic,
                $"Cannot inspect compound segment '{compoundFileName}': {ex.Message}",
                compoundFileName,
                segmentId,
                false));
        }
        finally
        {
            source?.Dispose();
        }

        return (files, issues);
    }

    private static IndexFormatInventory InspectCore(MMapDirectory directory, IndexFormatInspectionOptions? options)
    {
        options ??= new IndexFormatInspectionOptions();

        var directoryPath = directory.DirectoryPath;
        var issues = new List<IndexCheckIssue>();
        var commitData = TryFindLatestReadableCommit(directoryPath, issues, out int? commitGeneration);
        if (commitData is null)
        {
            return new IndexFormatInventory
            {
                DirectoryPath = directoryPath,
                CommitGeneration = commitGeneration,
                ContentToken = null,
                SegmentIds = [],
                Segments = [],
                OrphanFiles = InspectOrphanFiles(directory, [], options, issues),
                Issues = issues,
                HasUnsupportedFutureFormat = issues.Any(static issue => issue.Code is IndexCheckIssueCodes.UnsupportedFutureCodecVersion or IndexCheckIssueCodes.UnsupportedCodecFrameVersion),
                HasUnknownFormat = issues.Any(static issue => issue.Code == IndexCheckIssueCodes.UnknownCodecFormat)
            };
        }

        var segmentIds = commitData.Segments;
        var segmentStates = new List<SegmentCommitState>(segmentIds.Count);
        var referencedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var segments = new List<SegmentFormatInventory>(segmentIds.Count);
        for (int i = 0; i < segmentIds.Count; i++)
        {
            segments.Add(InspectSegment(directory, segmentIds[i], commitData.GetSegmentState(i), options, issues, referencedFiles));
            if (commitData.GetSegmentState(i) is { } state)
            {
                segmentStates.Add(state);
            }
            else
            {
                try
                {
                    segmentStates.Add(SegmentCommitState.FromSegmentInfo(
                        SegmentInfo.ReadFrom(Path.Combine(directoryPath, segmentIds[i] + ".seg"))));
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
                {
                    issues.Add(CreateIssue(
                        IndexCheckSeverity.Error,
                        IndexCheckIssueCodes.SegmentMetadataUnreadable,
                        $"Segment '{segmentIds[i]}' cannot be read while resolving commit state: {ex.Message}",
                        segmentIds[i] + ".seg",
                        segmentIds[i],
                        false));
                }
            }
        }

        var orphanIssues = new List<IndexCheckIssue>();
        var orphanFiles = InspectOrphanFiles(directory, referencedFiles, options, orphanIssues);
        issues.AddRange(WithoutErrorsOfUnusedSegments(orphanIssues, directoryPath, options.Catalog));
        return new IndexFormatInventory
        {
            DirectoryPath = directoryPath,
            CommitGeneration = commitGeneration,
            ContentToken = commitData.ContentToken,
            FieldAnalysisIdentities = commitData.FieldAnalysisIdentities,
            FieldUsages = commitData.FieldUsages,
            SegmentIds = segmentIds,
            SegmentStates = segmentStates,
            Segments = segments,
            OrphanFiles = orphanFiles,
            Issues = issues,
            HasUnsupportedFutureFormat = HasUnsupportedFutureFormat(segments, orphanFiles),
            HasUnknownFormat = HasUnknownFormat(segments, orphanFiles)
        };
    }

    private static CommitData? TryFindLatestReadableCommit(
        string directoryPath,
        List<IndexCheckIssue> issues,
        out int? commitGeneration)
    {
        commitGeneration = null;
        var commitFiles = IndexFileInspector.FindCommitFiles(directoryPath);
        if (commitFiles.Count == 0)
        {
            issues.Add(CreateIssue(
                IndexCheckSeverity.Error,
                IndexCheckIssueCodes.NoCommitFile,
                "No commit file (segments_N) found in directory.",
                null,
                null,
                false));
            return null;
        }

        foreach (var (generation, filePath) in commitFiles)
        {
            var commitIssues = new IndexCheckResult();
            var commitData = IndexFileInspector.TryReadCommit(filePath, generation, commitIssues);
            foreach (var issue in commitIssues.DetailedIssues)
                issues.Add(issue);

            if (commitData is null)
                continue;

            commitGeneration = generation;
            return commitData;
        }

        commitGeneration = commitFiles[0].Generation;
        return null;
    }

    private static SegmentFormatInventory InspectSegment(
        MMapDirectory directory,
        string segmentId,
        SegmentCommitState? commitState,
        IndexFormatInspectionOptions options,
        List<IndexCheckIssue> issues,
        HashSet<string> referencedFiles)
    {
        var directoryPath = directory.DirectoryPath;
        var basePath = Path.Combine(directoryPath, segmentId);
        var missingFiles = new List<string>();

        SegmentInfo? segmentInfo = null;
        var warnings = new List<string>();
        var segPath = basePath + ".seg";
        if (FileOpenRetry.FileExists(segPath))
        {
            try
            {
                segmentInfo = SegmentInfo.ReadFrom(segPath);
                commitState?.ApplyTo(segmentInfo);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
            {
                issues.Add(CreateIssue(
                    IndexCheckSeverity.Error,
                    IndexCheckIssueCodes.SegmentMetadataUnreadable,
                    $"Segment '{segmentId}' cannot read .seg metadata: {ex.Message}",
                    Path.GetFileName(segPath),
                    segmentId,
                    false));
            }
        }

        if (segmentInfo is { HasPositionContract: false })
        {
            var issue = PositionContractCompatibility.CreateIssue(segmentId);
            issues.Add(issue);
            warnings.Add(issue.Message);
        }

        var requiredExtensions = segmentInfo?.IsCompoundFile == true
            ? new[] { ".seg", ".cfs" }
            : RequiredExtensions;
        foreach (var extension in requiredExtensions)
        {
            var path = basePath + extension;
            referencedFiles.Add(path);
            if (!FileOpenRetry.FileExists(path))
                missingFiles.Add(Path.GetFileName(path));
        }

        var physicalSegmentFiles = FindSegmentFiles(directoryPath, segmentId, options.Catalog);
        foreach (var filePath in physicalSegmentFiles)
            referencedFiles.Add(filePath);

        var files = new List<CodecFileInventory>(physicalSegmentFiles.Count);
        var isCompound = segmentInfo?.IsCompoundFile == true;
        var compoundFileName = segmentId + ".cfs";
        if (isCompound && directory.FileExists(compoundFileName) &&
            TryInspectDirectFile(directory, compoundFileName, segmentId, null, options, issues, out var compoundInventory))
        {
            files.Add(compoundInventory);
        }

        ISegmentFileSource? fileSource = null;
        try
        {
            fileSource = isCompound && directory.FileExists(compoundFileName)
                ? new CompoundSegmentFileSource(directory, segmentId)
                : new LooseSegmentFileSource(directory, segmentId);

            foreach (var fileName in fileSource.EnumerateFiles())
            {
                if (!options.IncludeOptionalSidecars && !IsRequiredFile(fileName, segmentId, isCompound))
                    continue;

                var filePath = Path.Combine(directoryPath, fileName);
                var fieldName = TryGetVectorFieldName(basePath, filePath, segmentInfo);
                var isCompoundMember = isCompound && !directory.FileExists(fileName);
                if (TryInspectFile(
                    fileSource,
                    fileName,
                    segmentId,
                    fieldName,
                    options,
                    issues,
                    isCompoundMember ? CodecPhysicalLocationKind.CompoundMember : CodecPhysicalLocationKind.LooseFile,
                    isCompoundMember ? compoundFileName : fileName,
                    isCompoundMember ? compoundFileName : null,
                    out var inventory))
                    files.Add(inventory);
            }

            ValidateCodecFamilies(fileSource, files, segmentId, options, issues);
        }
        catch (Exception ex) when (isCompound && ex is IOException or InvalidDataException)
        {
            issues.Add(CreateIssue(
                IndexCheckSeverity.Error,
                IndexCheckIssueCodes.InvalidCodecMagic,
                $"Cannot inspect compound segment '{compoundFileName}': {ex.Message}",
                compoundFileName,
                segmentId,
                false));
        }
        finally
        {
            fileSource?.Dispose();
        }

        return new SegmentFormatInventory
        {
            SegmentId = segmentId,
            DocCount = segmentInfo?.DocCount,
            LiveDocCount = segmentInfo?.LiveDocCount,
            CommitGeneration = segmentInfo?.CommitGeneration,
            DelGeneration = segmentInfo?.DelGeneration,
            Files = files,
            MissingFiles = missingFiles,
            Warnings = warnings
        };
    }

    private static List<string> FindSegmentFiles(
        string directoryPath,
        string segmentId,
        CodecCatalog catalog)
    {
        var result = SegmentFileSet.Enumerate(directoryPath, segmentId, catalog)
            .FileNames
            .Select(fileName => Path.Combine(directoryPath, fileName))
            .ToList();
        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    // An interrupted flush or merge leaves files that no commit names. They may be incomplete, and the index is sound without them.
    private static IEnumerable<IndexCheckIssue> WithoutErrorsOfUnusedSegments(
        List<IndexCheckIssue> issues, string directoryPath, CodecCatalog catalog)
    {
        if (issues.Count == 0)
            return issues;
        var usedSegmentIds = IndexRecovery.GetRetainedSegmentIds(directoryPath);
        return issues.Select(issue => issue.Severity == IndexCheckSeverity.Error && issue.FileName is { } fileName &&
            Segment.SegmentFileSet.TryGetSegmentId(fileName, catalog, out _) &&
            !Segment.SegmentFileSet.IsOwnedByAnySegment(fileName, usedSegmentIds)
                ? issue with
                {
                    Severity = IndexCheckSeverity.Warning,
                    Message = issue.Message + " No readable commit uses this file.",
                    IsRepairable = true
                }
                : issue);
    }

    private static IReadOnlyList<CodecFileInventory> InspectOrphanFiles(
        MMapDirectory directory,
        HashSet<string> referencedFiles,
        IndexFormatInspectionOptions options,
        List<IndexCheckIssue> issues)
    {
        var directoryPath = directory.DirectoryPath;
        if (!FileOpenRetry.DirectoryExists(directoryPath))
            return [];

        var orphans = new List<CodecFileInventory>();
        foreach (var filePath in FileOpenRetry.GetFiles(directoryPath))
        {
            if (referencedFiles.Contains(filePath))
                continue;

            var fileName = Path.GetFileName(filePath);
            if (fileName.StartsWith("segments_", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("stats_", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fileName, "write.lock", StringComparison.OrdinalIgnoreCase) ||
                // A complete file that an interrupted write never renamed is left over, not in an unknown format.
                Segment.SegmentFileSet.IsRegisteredTemporaryFileName(fileName, options.Catalog))
            {
                continue;
            }

            if (TryInspectDirectFile(directory, fileName, null, null, options, issues, out var inventory))
                orphans.Add(inventory);
        }

        return orphans;
    }

    private static bool IsRequiredFile(string fileName, string segmentId, bool isCompoundFile)
    {
        foreach (var extension in RequiredExtensions)
        {
            if (string.Equals(fileName, segmentId + extension, StringComparison.Ordinal))
                return true;
        }

        if (isCompoundFile && string.Equals(fileName, segmentId + ".cfs", StringComparison.Ordinal))
            return true;

        return false;
    }

    private static string GetCodecExtension(string filePath)
    {
        var fileName = Path.GetFileName(filePath);
        if (fileName.EndsWith(".stats.json", StringComparison.OrdinalIgnoreCase))
            return ".stats";

        return Path.GetExtension(filePath);
    }

    private static string? TryGetVectorFieldName(string basePath, string filePath, SegmentInfo? segmentInfo)
    {
        if (segmentInfo is null)
            return null;

        foreach (var vectorField in segmentInfo.VectorFields)
        {
            if (string.Equals(filePath, VectorFieldFiles.VectorFile(basePath, vectorField), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(filePath, VectorFieldFiles.QuantisedVectorFile(basePath, vectorField), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(filePath, VectorFieldFiles.HnswFile(basePath, vectorField), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(filePath, VectorFieldFiles.GraphFile(basePath, vectorField), StringComparison.OrdinalIgnoreCase))
            {
                return vectorField.FieldName;
            }
        }

        return null;
    }

    private static bool HasUnsupportedFutureFormat(
        IReadOnlyList<SegmentFormatInventory> segments,
        IReadOnlyList<CodecFileInventory> orphanFiles)
    {
        foreach (var segment in segments)
        {
            foreach (var file in segment.Files)
            {
                if (IsUnsupportedFuture(file))
                    return true;
            }
        }

        foreach (var file in orphanFiles)
        {
            if (IsUnsupportedFuture(file))
                return true;
        }

        return false;
    }

    private static bool IsUnsupportedFuture(CodecFileInventory file)
        => file.ErrorCode == CodecFileErrorCode.UnsupportedFrameVersion ||
           file.ErrorCode == CodecFileErrorCode.UnsupportedFormatVersion &&
           file.FormatVersion > file.CurrentFormatVersion;

    private static bool HasUnknownFormat(
        IReadOnlyList<SegmentFormatInventory> segments,
        IReadOnlyList<CodecFileInventory> orphanFiles)
        => segments.SelectMany(static segment => segment.Files)
               .Concat(orphanFiles)
               .Any(static file => !file.IsKnownFormat || file.ErrorCode == CodecFileErrorCode.UnknownFormat);

    private static void AddCodecIssue(
        List<IndexCheckIssue> issues,
        CodecFileException exception,
        string fileName,
        string? segmentId,
        string displayName,
        CodecCatalog catalog)
    {
        var code = exception.ErrorCode switch
        {
            CodecFileErrorCode.InvalidMagic => IndexCheckIssueCodes.InvalidCodecMagic,
            CodecFileErrorCode.UnsupportedFrameVersion => IndexCheckIssueCodes.UnsupportedCodecFrameVersion,
            CodecFileErrorCode.UnknownFormat => IndexCheckIssueCodes.UnknownCodecFormat,
            CodecFileErrorCode.UnsupportedFormatVersion when exception.FormatVersion.HasValue => IndexCheckIssueCodes.UnsupportedCodecVersion,
            CodecFileErrorCode.ChecksumMismatch => IndexCheckIssueCodes.CodecChecksumMismatch,
            CodecFileErrorCode.FormatMismatch => IndexCheckIssueCodes.CodecFormatMismatch,
            CodecFileErrorCode.SemanticValidationFailure => IndexCheckIssueCodes.CodecSemanticValidationFailure,
            _ => IndexCheckIssueCodes.InvalidCodecFrame
        };
        if (exception.ErrorCode == CodecFileErrorCode.UnsupportedFormatVersion &&
            catalog.TryGetFile(exception.FormatId ?? string.Empty, out var descriptor) &&
            descriptor?.CurrentFormatVersion is int currentVersion &&
            exception.FormatVersion > currentVersion)
        {
            code = IndexCheckIssueCodes.UnsupportedFutureCodecVersion;
        }

        issues.Add(CreateIssue(
            IndexCheckSeverity.Error,
            code,
            $"Cannot inspect {displayName} '{fileName}': {exception.Message}",
            fileName,
            segmentId,
            false));
    }

    private static IndexCheckIssue CreateIssue(
        IndexCheckSeverity severity,
        string code,
        string message,
        string? fileName,
        string? segmentId,
        bool isRepairable)
        => new()
        {
            Severity = severity,
            Code = code,
            Message = message,
            FileName = fileName,
            SegmentId = segmentId,
            IsRepairable = isRepairable,
            SuggestedActions = IndexRepairRecommendations.ForIssue(code)
        };
}
