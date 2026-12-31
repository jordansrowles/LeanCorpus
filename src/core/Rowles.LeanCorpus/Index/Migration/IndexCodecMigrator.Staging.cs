using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Serialisation;
using Rowles.LeanCorpus.Store;
using System.Text.Json;

namespace Rowles.LeanCorpus.Index.Migration;

public static partial class IndexCodecMigrator
{
    private static bool TryDeleteStagingDirectory(string stagingDirectory, out IndexCheckIssue issue)
    {
        try
        {
            FileOpenRetry.DeleteDirectory(stagingDirectory, recursive: true);
            issue = null!;
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            issue = new IndexCheckIssue
            {
                Severity = IndexCheckSeverity.Warning,
                Code = IndexCheckIssueCodes.MigrationStagingCleanupFailed,
                Message = $"Migrated index was published, but staging directory '{stagingDirectory}' could not be removed: {ex.Message}",
                IsRepairable = true,
                SuggestedActions = IndexRepairRecommendations.ForIssue(IndexCheckIssueCodes.MigrationStagingCleanupFailed)
            };
            return true;
        }
    }

    private static void TryRemoveStaging(IndexMigrationMarker marker)
    {
        try { MigrationStaging.RemoveIfOwned(marker); }
        catch (Exception ex) { Diagnostics.LeanCorpusActivitySource.TraceSwallowed(ex, "migrator directory delete"); }
    }

    private static void TryDeleteFile(string path)
    {
        try { FileOpenRetry.Delete(path); }
        catch (Exception ex) { Diagnostics.LeanCorpusActivitySource.TraceSwallowed(ex, "migrator file delete"); }
    }

    private static string ResolveStagingDirectory(string sourceDirectory, string? requestedStagingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(requestedStagingDirectory))
            return Path.GetFullPath(requestedStagingDirectory);

        return MigrationStaging.NewPath(sourceDirectory);
    }

    private static void PrepareStagingDirectory(string sourceDirectory, string stagingDirectory, string owner)
    {
        if (FileOpenRetry.DirectoryExists(stagingDirectory))
            throw new IOException($"Staging directory '{stagingDirectory}' already exists.");

        FileOpenRetry.CreateDirectory(stagingDirectory);
        MigrationStaging.Claim(stagingDirectory, owner);
        foreach (var file in FileOpenRetry.EnumerateFiles(sourceDirectory, "*"))
        {
            var name = Path.GetFileName(file);
            if (string.Equals(name, "write.lock", StringComparison.Ordinal) ||
                string.Equals(name, IndexMigrationRecovery.MarkerFileName, StringComparison.Ordinal))
            {
                continue;
            }

            FileOpenRetry.Copy(file, Path.Combine(stagingDirectory, name), overwrite: false);
        }
    }

    private static Dictionary<string, string> BuildSegmentIdMap(IReadOnlyList<IndexCodecMigrationAction> actions, int sourceCommitGeneration)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var action in actions)
        {
            if (action.SegmentId is null || map.ContainsKey(action.SegmentId))
                continue;

            map[action.SegmentId] = $"{action.SegmentId}_migrated_{sourceCommitGeneration}";
        }

        return map;
    }

    private static string GetTargetFileName(string sourceFileName, string? segmentId, IReadOnlyDictionary<string, string> segmentIdMap)
    {
        if (segmentId is null || !segmentIdMap.TryGetValue(segmentId, out var newSegmentId))
            return sourceFileName;

        if (!SegmentFileSet.IsOwnedFileName(segmentId, sourceFileName))
            return sourceFileName;

        return newSegmentId + sourceFileName.Substring(segmentId.Length);
    }

    private static void CleanupTemporaryFiles(string directoryPath, CodecCatalog catalog)
    {
        foreach (var tmpFile in FileOpenRetry.EnumerateFiles(directoryPath, "*"))
        {
            if (SegmentFileSet.IsTemporaryFileName(Path.GetFileName(tmpFile), catalog))
                TryDeleteFile(tmpFile);
        }
    }

    /// <summary>Returns the new names of the segments that were written before 4.3, which recorded no format versions.</summary>
    private static HashSet<string> FindSegmentsWithoutVersions(string targetDirectory, IReadOnlyDictionary<string, string> segmentIdMap)
    {
        var segments = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (oldSegmentId, newSegmentId) in segmentIdMap)
        {
            var path = Path.Combine(targetDirectory, oldSegmentId + ".seg");
            if (FileOpenRetry.FileExists(path) && SegmentInfo.ReadFrom(path).FormatVersions is null)
                segments.Add(newSegmentId);
        }

        return segments;
    }

    /// <summary>
    /// Whether a segment's index sort is the order in which searches sort. Migration records format versions, and with
    /// those a search trusts the order and stops early, so an older order that differs must not be kept (ADR067).
    /// </summary>
    private static bool IsOrderedAsSearched(string targetDirectory, SegmentInfo segment, CodecCatalog catalog)
    {
        if (segment.IndexSortFields is not { Count: 1 } fields
            || !IndexSort.TryParseSerialisedField(fields[0], out var sort)
            || sort.Type == Search.Scoring.SortFieldType.DocId)
            return true;

        using var directory = new MMapDirectory(targetDirectory);
        using var reader = new SegmentReader(directory, segment, catalog);
        return reader.IsOrderedAsSearched(sort);
    }

    /// <summary>
    /// The usages each migrated segment can serve when its metadata predates usage records, read from
    /// the doc values in the source segment (ADR060).
    /// </summary>
    private static Dictionary<string, Dictionary<string, FieldUsage>> InferSegmentFieldUsages(
        MMapDirectory source,
        IEnumerable<string> segmentIds,
        CodecCatalog catalog)
    {
        var inferred = new Dictionary<string, Dictionary<string, FieldUsage>>(StringComparer.Ordinal);
        foreach (string segmentId in segmentIds)
        {
            string segmentPath = Path.Combine(source.DirectoryPath, segmentId + ".seg");
            if (!FileOpenRetry.FileExists(segmentPath))
                continue;
            var info = SegmentInfo.ReadFrom(segmentPath);
            if (info.FieldUsages is not null)
                continue;
            using var reader = new SegmentReader(source, info, catalog);
            inferred[segmentId] = FieldUsages.Infer(reader, info.FieldNames);
        }

        return inferred;
    }

    private static void MigrateSegmentSidecars(
        string targetDirectory,
        IReadOnlyDictionary<string, string> segmentIdMap,
        HashSet<string> rewrittenTargetPaths,
        CodecCatalog catalog,
        IReadOnlyDictionary<string, Dictionary<string, FieldUsage>> inferredUsages)
    {
        foreach (var (oldSegmentId, newSegmentId) in segmentIdMap)
        {
            var oldSegPath = Path.Combine(targetDirectory, oldSegmentId + ".seg");
            if (FileOpenRetry.FileExists(oldSegPath))
            {
                var info = SegmentInfo.ReadFrom(oldSegPath);
                var newInfo = new SegmentInfo
                {
                    SegmentId = newSegmentId,
                    DocCount = info.DocCount,
                    LiveDocCount = info.LiveDocCount,
                    TotalBytes = info.TotalBytes,
                    CodecBytes = new Dictionary<string, long>(info.CodecBytes, StringComparer.Ordinal),
                    CommitGeneration = info.CommitGeneration,
                    IsCompoundFile = info.IsCompoundFile,
                    PositionContract = info.PositionContract,
                    MarksEveryBlock = info.MarksEveryBlock,
                    FieldNames = info.FieldNames,
                    FieldUsages = info.FieldUsages ?? inferredUsages.GetValueOrDefault(oldSegmentId),
                    IndexSortFields = info.IndexSortFields,
                    VectorFields = info.VectorFields,
                    SpatialFields = info.SpatialFields,
                    DelGeneration = info.DelGeneration,
                    EarliestSoftDeleteTimestamp = info.EarliestSoftDeleteTimestamp
                };
                newInfo.WriteTo(Path.Combine(targetDirectory, newSegmentId + ".seg"));
            }

            foreach (var oldFile in FindSegmentFiles(targetDirectory, oldSegmentId, catalog))
            {
                var fileName = Path.GetFileName(oldFile);
                var newFileName = newSegmentId + fileName.Substring(oldSegmentId.Length);
                var newPath = Path.Combine(targetDirectory, newFileName);

                if (FileOpenRetry.FileExists(newPath) ||
                    rewrittenTargetPaths.Contains(newPath) ||
                    fileName.EndsWith(".seg", StringComparison.Ordinal))
                {
                    TryDeleteFile(oldFile);
                }
                else
                {
                    FileOpenRetry.Move(oldFile, newPath, overwrite: false);
                }
            }
        }
    }

    private static void MaterialiseCompoundMembers(string targetDirectory, IReadOnlyList<IndexCodecMigrationAction> actions)
    {
        var compoundFiles = actions
            .Where(static action => !string.IsNullOrEmpty(action.CompoundFileName))
            .Select(static action => action.CompoundFileName!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (compoundFiles.Length == 0)
            return;

        using var directory = new MMapDirectory(targetDirectory);
        foreach (var compoundFileName in compoundFiles)
        {
            using var compound = CompoundFileReader.Open(directory, compoundFileName);
            foreach (var memberName in compound.FileNames)
            {
                var destination = Path.Combine(targetDirectory, memberName);
                if (FileOpenRetry.FileExists(destination))
                    continue;

                var temporary = destination + ".tmp";
                try
                {
                    using var input = compound.OpenInput(directory, memberName);
                    using (var output = new IndexOutput(temporary, durable: true))
                    {
                        long remaining = input.Length;
                        while (remaining > 0)
                        {
                            int count = (int)Math.Min(64 * 1024, remaining);
                            output.WriteBytes(input.BorrowSpan(count));
                            remaining -= count;
                        }
                    }
                    FileOpenRetry.Move(temporary, destination, overwrite: false);
                }
                catch
                {
                    TryDeleteTemporaryFile(temporary);
                    throw;
                }
            }
        }
    }

    private static void RepackMigratedCompoundSegments(
        string targetDirectory,
        IReadOnlyList<IndexCodecMigrationAction> actions,
        IReadOnlyDictionary<string, string> segmentIdMap,
        CodecCatalog catalog)
    {
        foreach (var sourceSegmentId in actions
                     .Where(static action => !string.IsNullOrEmpty(action.CompoundFileName) && action.SegmentId is not null)
                     .Select(static action => action.SegmentId!)
                     .Distinct(StringComparer.Ordinal))
        {
            var targetSegmentId = segmentIdMap.TryGetValue(sourceSegmentId, out var mapped) ? mapped : sourceSegmentId;
            _ = SegmentFileSet.Pack(targetDirectory, targetSegmentId, catalog, Diagnostics.CompoundPackOrigin.Migration);
        }
    }

    private static IEnumerable<string> FindSegmentFiles(
        string directoryPath,
        string segmentId,
        CodecCatalog catalog)
        => SegmentFileSet.Enumerate(directoryPath, segmentId, catalog)
            .FileNames
            .Select(fileName => Path.Combine(directoryPath, fileName));

    private static void WriteMigratedCommit(
        string targetDirectory,
        IndexCodecMigrationPlan plan,
        IReadOnlyDictionary<string, string> segmentIdMap,
        int newGeneration,
        IReadOnlyDictionary<string, Dictionary<string, FieldUsage>> inferredUsages)
    {
        if (plan.Inventory.SegmentStates.Count != plan.Inventory.SegmentIds.Count)
            throw new InvalidDataException("The selected commit's segment state could not be fully resolved for migration.");

        var segmentIds = new List<string>(plan.Inventory.SegmentIds.Count);
        var segmentStates = new List<SegmentCommitState>(plan.Inventory.SegmentIds.Count);
        for (int i = 0; i < plan.Inventory.SegmentIds.Count; i++)
        {
            string segId = plan.Inventory.SegmentIds[i];
            segmentIds.Add(segmentIdMap.TryGetValue(segId, out var newId) ? newId : segId);
            var sourceState = plan.Inventory.SegmentStates[i];
            segmentStates.Add(new SegmentCommitState
            {
                SegmentId = segmentIds[^1],
                DelGeneration = sourceState.DelGeneration,
                LiveDocCount = sourceState.LiveDocCount,
                EarliestSoftDeleteTimestamp = sourceState.EarliestSoftDeleteTimestamp,
                MetadataChecksum = SegmentInfo.ReadFrom(Path.Combine(targetDirectory, segmentIds[^1] + ".seg")).MetadataChecksum
            });
        }

        var commitData = new CommitData
        {
            Segments = segmentIds,
            SegmentStates = segmentStates,
            Generation = newGeneration,
            ContentToken = plan.Inventory.ContentToken ?? 0,
            // Migration rewrites codecs, not terms, so the analysis identities carry over unchanged.
            FieldAnalysisIdentities = plan.Inventory.FieldAnalysisIdentities is null
                ? null
                : new Dictionary<string, string>(plan.Inventory.FieldAnalysisIdentities, StringComparer.Ordinal),
            // Usages carry over; an index that predates them declares what its segments serve (ADR060).
            FieldUsages = plan.Inventory.FieldUsages is not null
                ? new Dictionary<string, FieldUsage>(plan.Inventory.FieldUsages, StringComparer.Ordinal)
                : inferredUsages.Count > 0 ? FieldUsages.Union(inferredUsages.Values) : null
        };
        var json = JsonSerializer.Serialize(commitData, LeanCorpusJsonContext.Default.CommitData);
        var content = CommitFileFormat.Wrap(json);
        var commitPath = Path.Combine(targetDirectory, $"segments_{newGeneration}");
        IndexAtomicFileWriter.WriteText(commitPath, content, durable: true);
    }

    private static void CopyMigratedStats(string sourceDirectory, string targetDirectory, int sourceGeneration, int newGeneration)
    {
        var sourceStats = Path.Combine(sourceDirectory, $"stats_{sourceGeneration}.json");
        if (!FileOpenRetry.FileExists(sourceStats))
            return;

        var targetStats = Path.Combine(targetDirectory, $"stats_{newGeneration}.json");
        IndexAtomicFileWriter.Write(targetStats, durable: true, stream =>
        {
            using var source = FileOpenRetry.OpenReadDelete(sourceStats);
            source.CopyTo(stream);
        });
    }

    private static void PublishStagingFiles(
        string sourceDirectory,
        string stagingDirectory,
        int newCommitGeneration)
    {
        // Publish data files and sidecars first. The new commit is the only
        // visibility boundary, so it must be durably renamed after every file it
        // references. Source files absent from staging remain intact until then.
        var stagingFiles = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in FileOpenRetry.EnumerateFiles(stagingDirectory, "*"))
        {
            var name = Path.GetFileName(file);
            if (string.Equals(name, IndexMigrationRecovery.MarkerFileName, StringComparison.Ordinal) || MigrationStaging.IsOwnerFile(name))
                continue;
            stagingFiles.Add(name);
        }

        var newCommitName = $"segments_{newCommitGeneration}";
        if (!stagingFiles.Contains(newCommitName))
            throw new InvalidDataException($"Staging directory '{stagingDirectory}' has no migrated commit '{newCommitName}'.");

        foreach (var name in stagingFiles)
        {
            if (string.Equals(name, newCommitName, StringComparison.OrdinalIgnoreCase))
                continue;

            PublishFileAtomically(
                Path.Combine(stagingDirectory, name),
                Path.Combine(sourceDirectory, name),
                syncDirectory: false);
        }

        DirectoryFsync.Sync(sourceDirectory, strict: true);

        PublishFileAtomically(
            Path.Combine(stagingDirectory, newCommitName),
            Path.Combine(sourceDirectory, newCommitName),
            syncDirectory: true);
    }

    private static void PublishFileAtomically(string sourcePath, string targetPath, bool syncDirectory)
    {
        if (FileOpenRetry.FileExists(targetPath))
        {
            if (!FilesEqual(sourcePath, targetPath))
            {
                throw new IOException(
                    $"Migration cannot replace existing immutable file '{targetPath}' with different staged bytes.");
            }

            DirectoryFsync.SyncFile(targetPath, strict: true);
            if (syncDirectory)
                DirectoryFsync.Sync(Path.GetDirectoryName(targetPath) ?? string.Empty, strict: true);

            return;
        }

        if (FileOpenRetry.DirectoryExists(targetPath))
            throw new IOException($"Migration cannot publish file '{targetPath}' because a directory already exists at that path.");

        IndexAtomicFileWriter.Write(targetPath, durable: true, syncDirectory: syncDirectory, write: stream =>
        {
            using var source = FileOpenRetry.OpenReadDelete(sourcePath);
            source.CopyTo(stream);
        });
    }

    private static bool FilesEqual(string firstPath, string secondPath)
    {
        using var first = FileOpenRetry.OpenReadDelete(firstPath);
        using var second = FileOpenRetry.OpenReadDelete(secondPath);
        if (first.Length != second.Length)
            return false;

        Span<byte> firstBuffer = stackalloc byte[16 * 1024];
        Span<byte> secondBuffer = stackalloc byte[16 * 1024];
        while (true)
        {
            var firstRead = ReadChunk(first, firstBuffer);
            var secondRead = ReadChunk(second, secondBuffer);
            if (firstRead != secondRead)
                return false;
            if (firstRead == 0)
                return true;
            if (!firstBuffer[..firstRead].SequenceEqual(secondBuffer[..secondRead]))
                return false;
        }
    }

    private static int ReadChunk(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer[total..]);
            if (read == 0)
                break;
            total += read;
        }
        return total;
    }

    private static void CleanupMigratedSourceFiles(string sourceDirectory, CodecCatalog catalog)
    {
        // Recovery owns orphan cleanup and routes deletion through MMapDirectory,
        // which honours active file leases and retains files referenced by any
        // retained commit. Migration has no authority to prune older commits.
        _ = IndexRecovery.RecoverLatestCommit(sourceDirectory, cleanupOrphans: true, catalog, beforeMutation: null)
            ?? throw new InvalidDataException($"Published migration at '{sourceDirectory}' has no readable commit.");

        using var directory = new MMapDirectory(sourceDirectory);
        foreach (var filePath in FileOpenRetry.EnumerateFiles(sourceDirectory, "*"))
        {
            var fileName = Path.GetFileName(filePath);
            if (SegmentFileSet.IsTemporaryFileName(fileName, catalog))
                directory.DeleteFile(fileName);
        }
    }
}
