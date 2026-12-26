using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Codecs.Vectors;
using Rowles.LeanCorpus.Index.Format;
using Rowles.LeanCorpus.Index.Migration;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index;

/// <summary>
/// Validates the structural integrity of a LeanCorpus index stored in a <see cref="MMapDirectory"/>.
/// </summary>
public static partial class IndexValidator
{
    private static readonly string[] RequiredExtensions = [".seg", ".dic", ".pos", ".fdt", ".fdx", ".nrm"];

    /// <summary>
    /// Validates the latest commit in <paramref name="directory"/>.
    /// </summary>
    /// <param name="directory">The directory containing the index.</param>
    /// <returns>The validation result.</returns>
    public static IndexCheckResult Validate(MMapDirectory directory)
        => Check(directory);

    /// <summary>
    /// Checks the latest commit in <paramref name="directory"/>.
    /// </summary>
    /// <param name="directory">The directory containing the index.</param>
    /// <param name="options">Validation options. Defaults to shallow validation.</param>
    /// <returns>The validation result.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="directory"/> is <c>null</c>.</exception>
    public static IndexCheckResult Check(MMapDirectory directory, IndexCheckOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(directory);

        options ??= new IndexCheckOptions();
        var catalog = options.Catalog ?? throw new ArgumentException("The codec catalogue cannot be null.", nameof(options));
        CompressionCodecRegistry.MarkIndexOpened();
        var result = new IndexCheckResult();
        var dirPath = directory.DirectoryPath;
        var formatInventory = IndexFormatInspector.Inspect(directory, new IndexFormatInspectionOptions
        {
            IncludeOptionalSidecars = options.IncludeOptionalSidecars,
            IncludeFileSizes = false,
            IncludeChecksums = options.Deep,
            Catalog = catalog
        });
        AddFrameIssues(formatInventory, result);
        result.FilesChecked = formatInventory.Segments.Sum(static segment => segment.Files.Count);
        CheckMigrationMarker(dirPath, result);
        CheckStaleTemporaryFiles(dirPath, catalog, result);
        var commits = IndexFileInspector.FindCommitFiles(dirPath);
        if (commits.Count == 0)
        {
            result.AddIssue(
                IndexCheckSeverity.Error,
                IndexCheckIssueCodes.NoCommitFile,
                "No commit file (segments_N) found in directory.",
                null,
                null,
                false);
            return result;
        }

        var (generation, commitPath) = commits[0];
        result.CommitGeneration = generation;
        var commitData = IndexFileInspector.TryReadCommit(commitPath, generation, result);
        if (commitData is null)
            return result;

        for (int i = 0; i < commitData.Segments.Count; i++)
            CheckSegment(dirPath, commitData.Segments[i], commitData.GetSegmentState(i), options, result);

        if (options.IncludeOrphans)
            ReportOrphanFiles(formatInventory, commits, result);
        return result;
    }

    // The inventory covers the newest commit only. A deletion policy may keep older commits, and the files of
    // their segments are still in use.
    private static void ReportOrphanFiles(
        IndexFormatInventory inventory, IReadOnlyList<(int Generation, string FilePath)> commits, IndexCheckResult result)
    {
        var keptSegments = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (generation, commitPath) in commits.Skip(1))
        {
            if (IndexFileInspector.TryReadCommit(commitPath, generation, new IndexCheckResult()) is { } older)
                keptSegments.UnionWith(older.Segments);
        }

        foreach (var orphan in inventory.OrphanFiles)
        {
            if (keptSegments.Any(segment => SegmentReader.IsSegmentFile(segment, orphan.FileName)))
                continue;
            result.AddIssue(
                IndexCheckSeverity.Info,
                IndexCheckIssueCodes.OrphanFile,
                $"File '{orphan.FileName}' is not used by any readable commit.",
                orphan.FileName,
                orphan.SegmentId,
                true);
        }
    }

    private static void CheckMigrationMarker(string dirPath, IndexCheckResult result)
    {
        var markerPath = Path.Combine(dirPath, IndexMigrationRecovery.MarkerFileName);
        if (!FileOpenRetry.FileExists(markerPath))
            return;

        try
        {
            var marker = IndexMigrationRecovery.GetState(dirPath);
            if (marker.State is not IndexMigrationState.None and not IndexMigrationState.Published)
            {
                result.AddIssue(
                    IndexCheckSeverity.Error,
                    IndexCheckIssueCodes.MigrationInProgress,
                    $"Migration marker is in state {marker.State}. Roll back or abandon migration before opening the index.",
                    IndexMigrationRecovery.MarkerFileName,
                    null,
                    true);
            }
        }
        catch (InvalidDataException ex)
        {
            result.AddIssue(
                IndexCheckSeverity.Error,
                IndexCheckIssueCodes.PartialMigrationMarkerState,
                $"Migration marker cannot be read: {ex.Message}",
                IndexMigrationRecovery.MarkerFileName,
                null,
                true);
        }
    }

    private static void CheckStaleTemporaryFiles(string dirPath, CodecCatalog catalog, IndexCheckResult result)
    {
        if (!FileOpenRetry.DirectoryExists(dirPath))
            return;

        foreach (var path in FileOpenRetry.EnumerateFiles(dirPath, "*"))
        {
            var fileName = Path.GetFileName(path);
            if (!SegmentFileSet.IsRegisteredTemporaryFileName(fileName, catalog))
                continue;

            result.AddIssue(
                IndexCheckSeverity.Warning,
                IndexCheckIssueCodes.StaleTemporaryFile,
                $"Recognised temporary file '{fileName}' was left by an interrupted write.",
                fileName,
                null,
                true);
        }
    }

    private static void CheckSegment(
        string dirPath,
        string segmentId,
        SegmentCommitState? commitState,
        IndexCheckOptions options,
        IndexCheckResult result)
    {
        result.SegmentsChecked++;
        var basePath = Path.Combine(dirPath, segmentId);

        bool hasSegmentMetadata = IndexFileInspector.CheckRequiredFile(basePath + ".seg", segmentId, result);

        var segPath = basePath + ".seg";
        if (!hasSegmentMetadata)
            return;

        SegmentInfo info;
        try
        {
            info = SegmentInfo.ReadFrom(segPath);
            commitState?.ApplyTo(info);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            string issueCode = ex.Data[SegmentInfo.ValidationIssueDataKey] is SegmentInfo.ValidationIssue validationIssue
                ? validationIssue switch
                {
                    SegmentInfo.ValidationIssue.InvalidDocCount => IndexCheckIssueCodes.InvalidDocCount,
                    SegmentInfo.ValidationIssue.InvalidLiveDocCount => IndexCheckIssueCodes.InvalidLiveDocCount,
                    _ => IndexCheckIssueCodes.SegmentMetadataUnreadable
                }
                : IndexCheckIssueCodes.SegmentMetadataUnreadable;
            result.AddIssue(
                IndexCheckSeverity.Error,
                issueCode,
                $"Segment '{segmentId}' cannot read .seg metadata: {ex.Message}",
                Path.GetFileName(segPath),
                segmentId,
                false);
            return;
        }

        if (!info.HasPositionContract)
            result.AddIssue(PositionContractCompatibility.CreateIssue(segmentId));

        if (!string.IsNullOrEmpty(info.SegmentId) && !string.Equals(info.SegmentId, segmentId, StringComparison.Ordinal))
        {
            result.AddIssue(
                IndexCheckSeverity.Error,
                IndexCheckIssueCodes.SegmentIdMismatch,
                $"Segment metadata ID '{info.SegmentId}' does not match referenced segment ID '{segmentId}'.",
                Path.GetFileName(segPath),
                segmentId,
                false);
        }

        CheckFormatVersions(dirPath, info, options.Catalog, result);

        if (info.IsCompoundFile)
        {
            result.DocumentsChecked += Math.Max(info.DocCount, 0);
            ValidateCompoundFile(dirPath, segmentId, result);
            CheckDeletionGeneration(basePath, segmentId, info, result);
            RunCompoundDeepChecks(dirPath, info, options, result);
            return;
        }

        for (int i = 1; i < RequiredExtensions.Length; i++)
            IndexFileInspector.CheckRequiredFile(basePath + RequiredExtensions[i], segmentId, result);

        result.DocumentsChecked += Math.Max(info.DocCount, 0);
        CheckStoredFields(basePath, segmentId, info, options.Catalog, result);
        CheckDeletionGeneration(basePath, segmentId, info, result);
        CheckVectors(basePath, segmentId, info, options, result);
        RunDeepChecks(directoryPath: dirPath, basePath, info, options, result);
    }

    private static void AddFrameIssues(IndexFormatInventory inventory, IndexCheckResult result)
    {
        foreach (var issue in inventory.Issues)
        {
            if (issue.Code is IndexCheckIssueCodes.InvalidCodecMagic or
                IndexCheckIssueCodes.UnsupportedCodecVersion or
                IndexCheckIssueCodes.UnsupportedFutureCodecVersion or
                IndexCheckIssueCodes.UnsupportedCodecFrameVersion or
                IndexCheckIssueCodes.UnknownCodecFormat or
                IndexCheckIssueCodes.CodecChecksumMismatch or
                IndexCheckIssueCodes.CodecFormatMismatch or
                IndexCheckIssueCodes.InvalidCodecFrame or
                IndexCheckIssueCodes.CodecSemanticValidationFailure)
            {
                result.AddIssue(issue);
            }
        }
    }

    private static void CheckFormatVersions(string dirPath, SegmentInfo info, CodecCatalog catalog, IndexCheckResult result)
    {
        if (info.FormatVersions is null)
            return;
        string container = info.SegmentId + ".cfs";
        try
        {
            using var directory = new MMapDirectory(dirPath);
            using ISegmentFileSource files = info.IsCompoundFile
                ? new CompoundSegmentFileSource(directory, info.SegmentId)
                : new LooseSegmentFileSource(directory, info.SegmentId);
            var fileNames = files.EnumerateFiles().ToHashSet(StringComparer.Ordinal);
            // The checks that follow report the files that every segment has.
            foreach (string suffix in SegmentFormatVersions.FindMissing(info, fileNames).Where(suffix => !RequiredExtensions.Contains(suffix)))
            {
                result.AddIssue(IndexCheckSeverity.Error, IndexCheckIssueCodes.RequiredFileMissing,
                    $"Segment '{info.SegmentId}' is missing file '{info.SegmentId + suffix}', which it was written with.",
                    info.IsCompoundFile ? container : info.SegmentId + suffix, info.SegmentId, false);
            }

            foreach (string fileName in fileNames.Where(name => info.FormatVersions.ContainsKey(name[info.SegmentId.Length..])))
            {
                using var input = files.OpenInput(fileName);
                if (SegmentFormatVersions.FindMismatch(info, fileName, input) is { } mismatch)
                    result.AddIssue(IndexCheckSeverity.Error, IndexCheckIssueCodes.CodecSemanticValidationFailure,
                        $"Index file '{fileName}' is damaged: {mismatch}.", info.IsCompoundFile ? container : fileName, info.SegmentId, false);
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            // The checks that follow report files that are missing, empty or unreadable.
            Diagnostics.LeanCorpusActivitySource.TraceSwallowed(exception, "format version check");
        }
    }

    private static void ValidateCompoundFile(string directoryPath, string segmentId, IndexCheckResult result)
    {
        string compoundPath = Path.Combine(directoryPath, segmentId + ".cfs");
        if (!IndexFileInspector.CheckRequiredFile(compoundPath, segmentId, result))
            return;

        try
        {
            using var compoundDirectory = new MMapDirectory(directoryPath);
            using var compound = CompoundFileReader.Open(compoundDirectory, segmentId + ".cfs");
            foreach (var extension in new[] { ".dic", ".pos", ".fdt", ".fdx", ".nrm" })
            {
                if (!compound.HasFile(segmentId + extension))
                {
                    result.AddIssue(
                        IndexCheckSeverity.Error,
                        IndexCheckIssueCodes.RequiredFileMissing,
                        $"Compound segment '{segmentId}' is missing member '{segmentId + extension}'.",
                        segmentId + ".cfs",
                        segmentId,
                        false);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            result.AddIssue(
                IndexCheckSeverity.Error,
                IndexCheckIssueCodes.InvalidCodecMagic,
                $"Compound segment '{segmentId}' is unreadable: {ex.Message}",
                segmentId + ".cfs",
                segmentId,
                false);
        }
    }

    private static void CheckStoredFields(
        string basePath,
        string segmentId,
        SegmentInfo info,
        CodecCatalog catalog,
        IndexCheckResult result)
    {
        CheckStoredFieldsCompression(basePath + ".fdt", segmentId, catalog, result);
        CheckStoredFieldsIndex(basePath + ".fdx", segmentId, info, result);
        CheckStoredFieldsBlockMapping(basePath, segmentId, catalog, result);
    }

    private static void CheckStoredFieldsBlockMapping(
        string basePath,
        string segmentId,
        CodecCatalog catalog,
        IndexCheckResult result)
    {
        string fdtPath = basePath + ".fdt";
        string fdxPath = basePath + ".fdx";
        if (!FileOpenRetry.FileExists(fdtPath) || !FileOpenRetry.FileExists(fdxPath))
            return;

        string fileName = Path.GetFileName(fdtPath);
        try
        {
            // Opening the reader validates the cross-file block layout, including
            // variable document counts in v4, without decompressing block payloads.
            using var reader = StoredFieldsReader.Open(fdtPath, fdxPath, catalog);
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or InvalidDataException)
        {
            result.AddIssue(
                IndexCheckSeverity.Error,
                IndexCheckIssueCodes.StoredFieldsReadFailure,
                $"Cannot validate stored fields block mapping for segment '{segmentId}': {ex.Message}",
                fileName,
                segmentId,
                false);
        }
    }

    private static void CheckStoredFieldsCompression(
        string fdtPath,
        string segmentId,
        CodecCatalog catalog,
        IndexCheckResult result)
    {
        if (!FileOpenRetry.FileExists(fdtPath))
            return;

        result.FilesChecked++;
        var fileName = Path.GetFileName(fdtPath);
        try
        {
            using var input = new IndexInput(fdtPath);
            using var frame = StoredFieldsCodecFiles.OpenData(input);
            input.ReadInt32();
            byte policyByte = input.ReadByte();
            if (!catalog.TryGetCompressionCodec(policyByte, out _))
            {
                result.AddIssue(
                    IndexCheckSeverity.Error,
                    IndexCheckIssueCodes.UnregisteredCompressionPolicy,
                    $"Stored fields use unregistered compression policy byte {policyByte}.",
                    fileName,
                    segmentId,
                    false);
            }
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or InvalidDataException)
        {
            result.AddIssue(
                IndexCheckSeverity.Error,
                IndexCheckIssueCodes.InvalidStoredFieldHeader,
                $"Cannot read stored fields data header from '{fileName}': {ex.Message}",
                fileName,
                segmentId,
                false);
        }
    }

    private static void CheckStoredFieldsIndex(string fdxPath, string segmentId, SegmentInfo info, IndexCheckResult result)
    {
        if (!FileOpenRetry.FileExists(fdxPath))
            return;

        result.FilesChecked++;
        var fileName = Path.GetFileName(fdxPath);
        try
        {
            using var input = new IndexInput(fdxPath);
            using var frame = StoredFieldsCodecFiles.OpenIndex(input);
            int blockSize = input.ReadInt32();
            int docCount = input.ReadInt32();
            if (frame.Version >= 5)
                _ = StoredFieldsBlockEncoder.ReadFieldNameTable(input, frame.BodyEnd);
            int blockCount = input.ReadInt32();
            if (!StoredFieldsBlockPolicy.IsValidMaximumDocumentCount(blockSize) ||
                blockCount < 0 || docCount < 0 || docCount != info.DocCount)
            {
                result.AddIssue(
                    IndexCheckSeverity.Error,
                    IndexCheckIssueCodes.StoredFieldDocCountMismatch,
                    $"Stored fields index doc count {docCount} does not match segment DocCount {info.DocCount}.",
                    fileName,
                    segmentId,
                    false);
            }

            long previous = -1;
            for (int i = 0; i < blockCount; i++)
            {
                long current = input.ReadInt64();
                if (current < previous || current < 0)
                {
                    result.AddIssue(
                        IndexCheckSeverity.Error,
                        IndexCheckIssueCodes.InvalidStoredFieldOffsets,
                        $"Stored fields index contains invalid block offset {current} at block {i}.",
                        fileName,
                        segmentId,
                        false);
                    return;
                }

                previous = current;
            }
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or InvalidDataException)
        {
            result.AddIssue(
                IndexCheckSeverity.Error,
                IndexCheckIssueCodes.InvalidStoredFieldHeader,
                $"Cannot read stored fields index header from '{fileName}': {ex.Message}",
                fileName,
                segmentId,
                false);
        }
    }

    private static void CheckDeletionGeneration(
        string basePath,
        string segmentId,
        SegmentInfo info,
        IndexCheckResult result)
    {
        var validation = DeletionStateValidator.Validate(basePath, info);
        if (validation.FileExists)
            result.FilesChecked++;
        if (validation.IsValid)
            return;

        string fileName = Path.GetFileName(validation.FilePath);
        string issueCode = validation.Error switch
        {
            DeletionStateValidationError.MissingFile => IndexCheckIssueCodes.DeletionFileMissing,
            DeletionStateValidationError.LiveCountMismatch => IndexCheckIssueCodes.DeletionLiveCountMismatch,
            _ => IndexCheckIssueCodes.DeletionFileUnreadable
        };
        bool repairable = validation.Error == DeletionStateValidationError.MissingFile;
        result.AddIssue(
            IndexCheckSeverity.Error,
            issueCode,
            validation.Message ?? $"Deletion state for segment '{segmentId}' is invalid.",
            fileName,
            segmentId,
            repairable);
    }

    private static void CheckVectors(string basePath, string segmentId, SegmentInfo info, IndexCheckOptions options, IndexCheckResult result)
    {
        foreach (var vectorField in info.VectorFields)
        {
            var vectorPath = vectorField.Quantisation == VectorQuantisation.None
                ? VectorFieldFiles.VectorFile(basePath, vectorField)
                : VectorFieldFiles.QuantisedVectorFile(basePath, vectorField);
            if (!FileOpenRetry.FileExists(vectorPath))
            {
                result.AddIssue(
                    IndexCheckSeverity.Error,
                    IndexCheckIssueCodes.VectorFileMissing,
                    $"Vector field '{vectorField.FieldName}' declares missing file '{Path.GetFileName(vectorPath)}'.",
                    Path.GetFileName(vectorPath),
                    segmentId,
                    true);
                continue;
            }

            CheckVectorHeader(vectorPath, segmentId, info, vectorField, result);

            if (vectorField.HasHnsw)
            {
                var hnswPath = VectorFieldFiles.HnswFile(basePath, vectorField);
                if (!FileOpenRetry.FileExists(hnswPath))
                {
                    result.AddIssue(
                        IndexCheckSeverity.Error,
                        IndexCheckIssueCodes.HnswFileMissing,
                        $"Vector field '{vectorField.FieldName}' declares missing HNSW file '{Path.GetFileName(hnswPath)}'.",
                        Path.GetFileName(hnswPath),
                        segmentId,
                        true);
                    continue;
                }

                CheckHnswHeader(hnswPath, segmentId, vectorField, result);
            }

            if (vectorField.HasGraph)
            {
                var graphPath = VectorFieldFiles.GraphFile(basePath, vectorField);
                if (!FileOpenRetry.FileExists(graphPath))
                {
                    result.AddIssue(
                        IndexCheckSeverity.Error,
                        IndexCheckIssueCodes.VectorGraphFileMissing,
                        $"Vector field '{vectorField.FieldName}' declares missing vector graph file '{Path.GetFileName(graphPath)}'.",
                        Path.GetFileName(graphPath),
                        segmentId,
                        true);
                }
            }
        }
    }

    private static void CheckVectorHeader(
        string vectorPath,
        string segmentId,
        SegmentInfo info,
        VectorFieldInfo vectorField,
        IndexCheckResult result)
    {
        result.FilesChecked++;
        var fileName = Path.GetFileName(vectorPath);
        try
        {
            using var input = new IndexInput(vectorPath);
            using var frame = CodecFileReader.OpenSupported(input, vectorField.Quantisation == VectorQuantisation.None
                ? VectorCodecFiles.Float32 : VectorCodecFiles.Quantised);
            int vectorCount = input.ReadInt32();
            int dimension = input.ReadInt32();
            if (vectorCount != info.DocCount)
            {
                result.AddIssue(
                    IndexCheckSeverity.Error,
                    IndexCheckIssueCodes.VectorCountMismatch,
                    $"Vector file has {vectorCount} rows but segment DocCount is {info.DocCount}.",
                    fileName,
                    segmentId,
                    false);
            }

            if (dimension != vectorField.Dimension)
            {
                result.AddIssue(
                    IndexCheckSeverity.Error,
                    IndexCheckIssueCodes.VectorDimensionMismatch,
                    $"Vector file dimension {dimension} does not match declared dimension {vectorField.Dimension}.",
                    fileName,
                    segmentId,
                    false);
            }
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException)
        {
            result.AddIssue(
                IndexCheckSeverity.Error,
                IndexCheckIssueCodes.InvalidVectorHeader,
                $"Cannot read vector header from '{fileName}': {ex.Message}",
                fileName,
                segmentId,
                false);
        }
    }

    private static void CheckHnswHeader(string hnswPath, string segmentId, VectorFieldInfo vectorField, IndexCheckResult result)
    {
        result.FilesChecked++;
        var fileName = Path.GetFileName(hnswPath);
        try
        {
            using var input = new IndexInput(hnswPath);
            using var frame = CodecFileReader.OpenSupported(input, VectorCodecFiles.Hnsw);
            int dimension = input.ReadInt32();
            bool normalised = input.ReadByte() != 0;
            if (dimension != vectorField.Dimension)
            {
                result.AddIssue(
                    IndexCheckSeverity.Error,
                    IndexCheckIssueCodes.HnswDimensionMismatch,
                    $"HNSW file dimension {dimension} does not match declared dimension {vectorField.Dimension}.",
                    fileName,
                    segmentId,
                    false);
            }

            if (normalised != vectorField.Normalised)
            {
                result.AddIssue(
                    IndexCheckSeverity.Error,
                    IndexCheckIssueCodes.HnswNormalisationMismatch,
                    $"HNSW normalisation flag {normalised} does not match declared value {vectorField.Normalised}.",
                    fileName,
                    segmentId,
                    false);
            }
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException)
        {
            result.AddIssue(
                IndexCheckSeverity.Error,
                IndexCheckIssueCodes.InvalidHnswHeader,
                $"Cannot read HNSW header from '{fileName}': {ex.Message}",
                fileName,
                segmentId,
                false);
        }
    }

    /// <summary>
    /// Returns whether a deep check should report an exception as damage. Contents that make no sense can fail in many
    /// ways, and one unreadable file should not stop the check of the others.
    /// </summary>
    private static bool IsReadFailure(Exception exception) => exception is not OutOfMemoryException;
}
