using System.Buffers;
using System.Diagnostics;
using System.Text.Json;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Serialisation;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Util;

namespace Rowles.LeanCorpus.Index.Backup;

/// <summary>
/// Creates, validates, and restores LeanCorpus index backups.
/// </summary>
/// <remarks>
/// Participating directories are canonicalised before they are compared. Backup and restore reject
/// directories that are the same as, inside, or contain another participating directory. Reparse-point
/// components are resolved when the platform exposes a safe target; unresolved components are rejected.
/// </remarks>
public static class IndexBackup
{
    /// <summary>Gets the current backup manifest format version.</summary>
    public const string CurrentManifestFormatVersion = "2";

    private const string LegacyManifestFormatVersion = "1";
    private const int MaxCanonicalPathResolutionDepth = 32;

    /// <summary>Gets the manifest file name used in backup directories.</summary>
    public const string ManifestFileName = "leancorpus-backup-manifest.json";

    private static readonly string[] RequiredSegmentExtensions = [".seg", ".dic", ".pos", ".fdt", ".fdx", ".nrm"];

    /// <summary>
    /// Creates a backup manifest for a selected commit without copying files.
    /// </summary>
    /// <param name="indexDirectoryPath">The source index directory path.</param>
    /// <param name="options">Backup options. When <c>null</c>, the latest commit is selected.</param>
    /// <returns>A manifest containing all files required to restore the selected commit.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="indexDirectoryPath"/> is invalid.</exception>
    /// <exception cref="InvalidDataException">Thrown when the selected commit or segment metadata cannot be read.</exception>
    public static IndexBackupManifest CreateManifest(string indexDirectoryPath, IndexBackupOptions? options = null)
    {
        options ??= new IndexBackupOptions();
        var sw = Stopwatch.StartNew();
        using var activity = LeanCorpusActivitySource.Source.StartActivity(LeanCorpusActivitySource.BackupManifest);
        IndexBackupManifest? manifest = null;
        var succeeded = false;
        try
        {
            // Retry on transient file-not-found — a concurrent background merge
            // may delete segment files between commit selection and file enumeration.
            const int maxAttempts = 3;
            int attempt = 1;
            while (true)
            {
                try
                {
                    manifest = CreateManifestCore(indexDirectoryPath, options);
                    break;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    if (attempt >= maxAttempts) throw;
                    using var retry = FileSystemMeasurement.Start(FileSystemMeasurement.Retry);
                    retry?.SetTag(FileSystemMeasurement.RetryDelayTag, 20 * attempt);
                    Thread.Sleep(20 * attempt);
                }
                attempt++;
            }
            succeeded = true;
            return manifest;
        }
        finally
        {
            sw.Stop();
            activity?.SetTag("operation.succeeded", succeeded);
            ApplyManifestActivityTags(activity, manifest);
            activity?.SetTag("index.backup.include_commit_stats", options.IncludeCommitStats);
            LeanCorpusMaintenanceMetrics.RecordBackupManifest(sw.Elapsed, succeeded, options.IncludeCommitStats);
        }
    }

    private static IndexBackupManifest CreateManifestCore(
        string indexDirectoryPath,
        IndexBackupOptions options,
        bool checkContents = false,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(indexDirectoryPath);
        var sourceDirectory = CanonicaliseDirectoryPath(indexDirectoryPath, nameof(indexDirectoryPath));
        if (!FileOpenRetry.DirectoryExists(sourceDirectory))
            throw new ArgumentException($"Index directory '{sourceDirectory}' does not exist.", nameof(indexDirectoryPath));

        var selectedCommit = SelectCommit(sourceDirectory, options.CommitGeneration);
        var commitData = ReadCommitData(selectedCommit.FilePath);

        if (commitData.Generation != selectedCommit.Generation)
            throw new InvalidDataException($"Commit file '{Path.GetFileName(selectedCommit.FilePath)}' records generation {commitData.Generation}, expected {selectedCommit.Generation}.");

        var entries = new Dictionary<string, IndexBackupFileEntry>(StringComparer.Ordinal);
        AddEntry(entries, sourceDirectory, Path.GetFileName(selectedCommit.FilePath), null, "commit", isRequired: true, isCommitFile: true);

        using var checkedDirectory = checkContents ? new MMapDirectory(sourceDirectory) : null;
        var sourceFiles = FileOpenRetry.EnumerateFiles(sourceDirectory).Select(static path => Path.GetFileName(path)).ToHashSet(StringComparer.Ordinal);
        for (int i = 0; i < commitData.Segments.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var segmentId = commitData.Segments[i];
            var segmentFileName = segmentId + ".seg";
            var segmentInfo = SegmentInfo.ReadFrom(Path.Combine(sourceDirectory, segmentFileName));
            if (!string.Equals(segmentInfo.SegmentId, segmentId, StringComparison.Ordinal))
                throw new InvalidDataException($"Segment metadata '{segmentFileName}' records segment ID '{segmentInfo.SegmentId}', expected '{segmentId}'.");
            commitData.GetSegmentState(i)?.ApplyTo(segmentInfo);

            var deletionState = DeletionStateValidator.Validate(Path.Combine(sourceDirectory, segmentId), segmentInfo);
            if (!deletionState.IsValid)
                throw new InvalidDataException(deletionState.Message ?? $"Deletion state for segment '{segmentId}' is invalid.", deletionState.Exception);

            // Checked by name, as a file that has gone would otherwise be left out of the manifest without a word.
            SegmentStructureValidator.RequireFiles(segmentInfo, sourceFiles);

            // The manifest's own checksums describe the files as they are, so they would vouch for a damaged one.
            if (checkedDirectory is not null)
                FileContentChecker.EnsureUndamaged(checkedDirectory, new SegmentDescriptor(segmentInfo), CodecCatalog.Default, cancellationToken);

            var requiredExtensions = segmentInfo.IsCompoundFile
                ? new[] { ".seg", ".cfs" }
                : RequiredSegmentExtensions;
            foreach (var extension in requiredExtensions)
                AddEntry(entries, sourceDirectory, segmentId + extension, segmentId, ClassifySegmentFile(segmentId + extension, selectedCommit.Generation), isRequired: true, isCommitFile: false);

            if (DeletionStateValidator.RequiresFile(segmentInfo))
            {
                string deletionFileName = DeletionStateValidator.GetFileName(segmentInfo);
                AddEntry(entries, sourceDirectory, deletionFileName, segmentId,
                    ClassifySegmentFile(deletionFileName, selectedCommit.Generation), isRequired: true, isCommitFile: false);
            }

            foreach (var fileName in EnumerateSegmentFileNames(sourceDirectory, segmentId))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entries.ContainsKey(fileName))
                    continue;

                AddEntry(entries, sourceDirectory, fileName, segmentId, ClassifySegmentFile(fileName, selectedCommit.Generation), isRequired: false, isCommitFile: false);
            }
        }

        if (options.IncludeCommitStats)
        {
            var statsFileName = $"stats_{selectedCommit.Generation}.json";
            if (FileOpenRetry.FileExists(Path.Combine(sourceDirectory, statsFileName)))
                AddEntry(entries, sourceDirectory, statsFileName, null, "commit-stats", isRequired: false, isCommitFile: false);
        }

        var files = entries.Values.OrderBy(static entry => entry.FileName, StringComparer.Ordinal).ToList();
        IndexBackupManifest? parent = null;
        string? parentFingerprint = null;
        var kind = IndexBackupKind.Full;
        int chainDepth = 1;
        if (!string.IsNullOrWhiteSpace(options.PreviousBackupDirectoryPath))
        {
            var previousDirectory = CanonicaliseDirectoryPath(options.PreviousBackupDirectoryPath, nameof(options));
            EnsureDirectoriesDoNotOverlap(
                sourceDirectory,
                previousDirectory,
                "The previous backup directory must not be the same as, inside, or contain the source index directory.",
                nameof(options));

            (parent, parentFingerprint) = ReadManifestWithSha256(previousDirectory);
            EnsureListsCommitOnce(parent);
            kind = IndexBackupKind.Incremental;
            chainDepth = checked(parent.ChainDepth + 1);
            var previousByName = parent.Files.ToDictionary(static entry => entry.FileName, StringComparer.Ordinal);
            files = files.Select(entry =>
            {
                bool unchanged = previousByName.TryGetValue(entry.FileName, out var previous)
                    && previous.Length == entry.Length
                    && previous.Crc32 == entry.Crc32;
                if (!unchanged)
                    return entry;

                return new IndexBackupFileEntry
                {
                    FileName = entry.FileName,
                    Length = entry.Length,
                    Crc32 = entry.Crc32,
                    SegmentId = entry.SegmentId,
                    Role = entry.Role,
                    IsRequired = entry.IsRequired,
                    IsCommitFile = entry.IsCommitFile,
                    PresentInBackup = false
                };
            }).ToList();
        }

        return new IndexBackupManifest
        {
            FormatVersion = CurrentManifestFormatVersion,
            Kind = kind,
            ParentManifestSha256 = parentFingerprint,
            ChainDepth = chainDepth,
            CommitGeneration = selectedCommit.Generation,
            ContentToken = commitData.ContentToken,
            CreatedAtUtc = DateTimeOffset.UtcNow,
            CommitFileName = Path.GetFileName(selectedCommit.FilePath),
            Files = files
        };
    }

    /// <summary>
    /// Creates a backup by copying all manifest files into a backup directory.
    /// </summary>
    /// <param name="indexDirectoryPath">The source index directory path.</param>
    /// <param name="backupDirectoryPath">The target backup directory path.</param>
    /// <param name="options">Backup options. When <c>null</c>, the latest commit is selected.</param>
    /// <returns>The backup result.</returns>
    /// <exception cref="ArgumentException">Thrown when a directory path is invalid.</exception>
    /// <exception cref="InvalidDataException">Thrown when the selected commit or segment metadata cannot be read.</exception>
    public static IndexBackupResult Backup(string indexDirectoryPath, string backupDirectoryPath, IndexBackupOptions? options = null)
        => Backup(indexDirectoryPath, backupDirectoryPath, options, CancellationToken.None);

    /// <summary>Creates a validated backup and observes cancellation before publication.</summary>
    public static IndexBackupResult Backup(
        string indexDirectoryPath,
        string backupDirectoryPath,
        CancellationToken cancellationToken)
        => Backup(indexDirectoryPath, backupDirectoryPath, null, cancellationToken);

    /// <summary>Creates a validated backup and observes cancellation before publication.</summary>
    /// <param name="indexDirectoryPath">The source index directory path.</param>
    /// <param name="backupDirectoryPath">The target backup directory path.</param>
    /// <param name="options">Backup options. When <c>null</c>, the latest commit is selected.</param>
    /// <param name="cancellationToken">Cancels copying before publication.</param>
    /// <returns>The backup result.</returns>
    public static IndexBackupResult Backup(
        string indexDirectoryPath,
        string backupDirectoryPath,
        IndexBackupOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDirectoryPath);
        PlatformFileSystem.ThrowIfBrowser("Index backup");
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new IndexBackupOptions();
        var sw = Stopwatch.StartNew();
        using var activity = LeanCorpusActivitySource.Source.StartActivity(LeanCorpusActivitySource.BackupCopy);
        IndexBackupManifest? manifest = null;
        string? stagingDirectory = null;
        var succeeded = false;
        try
        {
            var sourceDirectory = CanonicaliseDirectoryPath(indexDirectoryPath, nameof(indexDirectoryPath));
            var backupDirectory = CanonicaliseDirectoryPath(backupDirectoryPath, nameof(backupDirectoryPath));
            EnsureDirectoriesDoNotOverlap(
                sourceDirectory,
                backupDirectory,
                "Backup directory must not be the same as, inside, or contain the source index directory.",
                nameof(backupDirectoryPath));

            if (!string.IsNullOrWhiteSpace(options.PreviousBackupDirectoryPath))
            {
                var previousDirectory = CanonicaliseDirectoryPath(options.PreviousBackupDirectoryPath, nameof(options));
                EnsureDirectoriesDoNotOverlap(
                    sourceDirectory,
                    previousDirectory,
                    "The previous backup directory must not be the same as, inside, or contain the source index directory.",
                    nameof(options));
                EnsureDirectoriesDoNotOverlap(
                    backupDirectory,
                    previousDirectory,
                    "Backup directory must not be the same as, inside, or contain the previous backup directory.",
                    nameof(backupDirectoryPath));
                if (options.OverwriteBackupDirectory)
                    EnsureNoEarlierLinkInside(backupDirectory, previousDirectory);
            }

            // Retry when a concurrent background merge deletes or changes a
            // segment file between manifest creation and file copy.
            const int maxAttempts = 3;
            int attempt = 1;
            string? writtenDirectory = null;
            List<string> copiedFiles;
            while (true)
            {
                try
                {
                    manifest = CreateManifestCore(sourceDirectory, options, checkContents: true, cancellationToken);
                    if (writtenDirectory is null)
                    {
                        stagingDirectory = PrepareBackupDirectory(backupDirectory, options.OverwriteBackupDirectory);
                        writtenDirectory = stagingDirectory ?? backupDirectory;
                    }

                    copiedFiles = new List<string>(manifest.Files.Count);
                    foreach (var entry in OrderForPublication(manifest.Files.Where(static entry => entry.PresentInBackup)))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ValidateManifestFileName(entry.FileName);
                        var sourcePath = Path.Combine(sourceDirectory, entry.FileName);
                        var targetPath = Path.Combine(writtenDirectory, entry.FileName);
                        CopyFileAtomically(
                            sourcePath, targetPath, entry.Length, entry.Crc32,
                            $"Source file '{entry.FileName}' changed while the backup was being copied.",
                            syncDirectory: false,
                            cancellationToken);
                        copiedFiles.Add(entry.FileName);
                    }

                    var manifestJson = JsonSerializer.Serialize(manifest, LeanCorpusJsonContext.Default.IndexBackupManifest);
                    IndexAtomicFileWriter.WriteText(
                        Path.Combine(writtenDirectory, ManifestFileName),
                        manifestJson,
                        durable: true,
                        syncDirectory: false);
                    DirectoryFsync.Sync(writtenDirectory, strict: true);
                    break;
                }
                catch (Exception ex) when (ex is FileNotFoundException
                    or DirectoryNotFoundException
                    or InvalidDataException)
                {
                    if (attempt >= maxAttempts) throw;
                    if (writtenDirectory is not null)
                        ClearDirectory(writtenDirectory);
                    WaitForRetry(cancellationToken, 20 * attempt);
                }
                attempt++;
            }

            if (stagingDirectory is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // From here the staged files are either in place, or named by the exception if they could not be put back.
                string finished = stagingDirectory;
                stagingDirectory = null;
                ReplaceBackup(backupDirectory, finished);
            }

            succeeded = true;
            return new IndexBackupResult
            {
                Manifest = manifest,
                BackupDirectoryPath = backupDirectory,
                CopiedFiles = copiedFiles
            };
        }
        finally
        {
            DeleteLeftoverDirectory(stagingDirectory, "backup staging directory cleanup");
            sw.Stop();
            activity?.SetTag("operation.succeeded", succeeded);
            ApplyManifestActivityTags(activity, manifest);
            activity?.SetTag("index.backup.overwrite", options.OverwriteBackupDirectory);
            LeanCorpusMaintenanceMetrics.RecordBackupCopy(sw.Elapsed, succeeded, options.OverwriteBackupDirectory);
        }
    }

    /// <summary>
    /// Reads a backup manifest from a backup directory.
    /// </summary>
    /// <param name="backupDirectoryPath">The backup directory path.</param>
    /// <returns>The deserialised backup manifest.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="backupDirectoryPath"/> is invalid.</exception>
    /// <exception cref="InvalidDataException">Thrown when the manifest is missing or invalid.</exception>
    public static IndexBackupManifest ReadManifest(string backupDirectoryPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupDirectoryPath);
        return ReadManifestWithSha256(CanonicaliseDirectoryPath(backupDirectoryPath, nameof(backupDirectoryPath))).Manifest;
    }

    /// <summary>Reads a manifest and the checksum of the same bytes, so the two cannot describe different versions of the file.</summary>
    private static (IndexBackupManifest Manifest, string Sha256) ReadManifestWithSha256(string backupDirectory)
    {
        var manifestPath = Path.Combine(backupDirectory, ManifestFileName);
        if (!FileOpenRetry.FileExists(manifestPath))
            throw new InvalidDataException($"Backup manifest '{ManifestFileName}' was not found.");

        byte[] content = FileOpenRetry.ReadAllBytes(manifestPath);
        string sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)).ToLowerInvariant();
        ReadOnlySpan<byte> json = content;
        if (json.StartsWith(System.Text.Encoding.UTF8.Preamble))
            json = json[System.Text.Encoding.UTF8.Preamble.Length..];
        var manifest = JsonSerializer.Deserialize(json, LeanCorpusJsonContext.Default.IndexBackupManifest)
            ?? throw new InvalidDataException($"Backup manifest '{ManifestFileName}' cannot be deserialised.");

        if (!string.Equals(manifest.FormatVersion, CurrentManifestFormatVersion, StringComparison.Ordinal)
            && !string.Equals(manifest.FormatVersion, LegacyManifestFormatVersion, StringComparison.Ordinal))
            throw new InvalidDataException($"Backup manifest format '{manifest.FormatVersion}' is not supported.");

        if (manifest.FormatVersion == LegacyManifestFormatVersion)
            return (new IndexBackupManifest
            {
                FormatVersion = manifest.FormatVersion,
                Kind = IndexBackupKind.Full,
                ChainDepth = 1,
                CommitGeneration = manifest.CommitGeneration,
                ContentToken = manifest.ContentToken,
                CreatedAtUtc = manifest.CreatedAtUtc,
                CommitFileName = manifest.CommitFileName,
                Files = manifest.Files
            }, sha256);

        return (manifest, sha256);
    }

    /// <summary>
    /// Validates that every file listed in a backup manifest is present and has the recorded length and checksum.
    /// </summary>
    /// <param name="backupDirectoryPath">The backup directory path.</param>
    /// <returns>The validated backup manifest.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="backupDirectoryPath"/> is invalid.</exception>
    /// <exception cref="InvalidDataException">Thrown when any manifest entry is unsafe, missing, or corrupt.</exception>
    public static IndexBackupManifest ValidateBackup(string backupDirectoryPath)
    {
        var sw = Stopwatch.StartNew();
        using var activity = LeanCorpusActivitySource.Source.StartActivity(LeanCorpusActivitySource.BackupValidate);
        IndexBackupManifest? manifest = null;
        var succeeded = false;
        try
        {
            manifest = ValidateBackupCore(backupDirectoryPath, validateChecksums: true);
            succeeded = true;
            return manifest;
        }
        finally
        {
            sw.Stop();
            activity?.SetTag("operation.succeeded", succeeded);
            ApplyManifestActivityTags(activity, manifest);
            LeanCorpusMaintenanceMetrics.RecordBackupValidate(sw.Elapsed, succeeded);
        }
    }

    private static IndexBackupManifest ValidateBackupCore(
        string backupDirectoryPath,
        bool validateChecksums,
        CancellationToken cancellationToken = default)
    {
        var backupDirectory = CanonicaliseDirectoryPath(backupDirectoryPath, nameof(backupDirectoryPath));
        var manifest = ReadManifest(backupDirectory);
        EnsureListsCommitOnce(manifest);
        foreach (var entry in manifest.Files.Where(static entry => entry.PresentInBackup))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateManifestFileName(entry.FileName);
            var path = Path.Combine(backupDirectory, entry.FileName);
            if (!FileOpenRetry.FileExists(path))
                throw new InvalidDataException($"Backup file '{entry.FileName}' is missing.");

            long length = FileOpenRetry.GetFileLength(path);
            if (length != entry.Length)
                throw new InvalidDataException($"Backup file '{entry.FileName}' has length {length}, expected {entry.Length}.");

            if (validateChecksums)
            {
                var checksum = ComputeFileCrc32(path);
                if (checksum != entry.Crc32)
                    throw new InvalidDataException($"Backup file '{entry.FileName}' has CRC-32 {checksum:x8}, expected {entry.Crc32:x8}.");
            }
        }

        if (manifest.Files.Any(static entry => !entry.PresentInBackup))
        {
            throw new InvalidDataException(manifest.Kind == IndexBackupKind.Incremental
                ? "This incremental backup is not self-contained; validate it with its full parent chain."
                : "This full backup lists files that it does not contain.");
        }

        return manifest;
    }

    /// <summary>
    /// Validates an ordered backup chain from oldest to newest.
    /// </summary>
    /// <param name="backupDirectoryPaths">The full, then incremental, backup directories in restore order.</param>
    /// <returns>The newest manifest in the validated chain.</returns>
    public static IndexBackupManifest ValidateBackup(IReadOnlyList<string> backupDirectoryPaths)
    {
        var chain = ReadBackupChain(backupDirectoryPaths);
        foreach (var (directory, manifest) in chain)
            ValidateManifestFiles(directory, manifest, validateChecksums: true);
        LocateFiles(chain);
        return chain[^1].Manifest;
    }

    /// <summary>
    /// Restores a validated backup into a target index directory.
    /// </summary>
    /// <param name="backupDirectoryPath">The source backup directory path.</param>
    /// <param name="targetIndexDirectoryPath">The target index directory path.</param>
    /// <param name="options">Restore options. When <c>null</c>, validation is run and non-empty targets are rejected.</param>
    /// <returns>The restore result.</returns>
    /// <exception cref="ArgumentException">Thrown when a directory path is invalid.</exception>
    /// <exception cref="InvalidDataException">Thrown when the backup is invalid or unsafe.</exception>
    public static IndexRestoreResult Restore(string backupDirectoryPath, string targetIndexDirectoryPath, IndexRestoreOptions? options = null)
        => Restore(backupDirectoryPath, targetIndexDirectoryPath, options, CancellationToken.None);

    /// <summary>Restores a validated backup and observes cancellation before publication.</summary>
    public static IndexRestoreResult Restore(
        string backupDirectoryPath,
        string targetIndexDirectoryPath,
        CancellationToken cancellationToken)
        => Restore(backupDirectoryPath, targetIndexDirectoryPath, null, cancellationToken);

    /// <summary>Restores a validated backup and observes cancellation before publication.</summary>
    /// <param name="backupDirectoryPath">The source backup directory path.</param>
    /// <param name="targetIndexDirectoryPath">The target index directory path.</param>
    /// <param name="options">Restore options. When <c>null</c>, validation is run and non-empty targets are rejected.</param>
    /// <param name="cancellationToken">Cancels restore before publication.</param>
    /// <returns>The restore result.</returns>
    public static IndexRestoreResult Restore(
        string backupDirectoryPath,
        string targetIndexDirectoryPath,
        IndexRestoreOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetIndexDirectoryPath);
        PlatformFileSystem.ThrowIfBrowser("Index restore");
        cancellationToken.ThrowIfCancellationRequested();
        options ??= new IndexRestoreOptions();
        var sw = Stopwatch.StartNew();
        using var activity = LeanCorpusActivitySource.Source.StartActivity(LeanCorpusActivitySource.BackupRestore);
        IndexBackupManifest? manifest = null;
        IndexRestoreResult? result = null;
        var succeeded = false;
        string? stagingDirectory = null;
        try
        {
            var backupDirectory = CanonicaliseDirectoryPath(backupDirectoryPath, nameof(backupDirectoryPath));
            var targetDirectory = CanonicaliseDirectoryPath(targetIndexDirectoryPath, nameof(targetIndexDirectoryPath));
            EnsureDirectoriesDoNotOverlap(
                backupDirectory,
                targetDirectory,
                "Restore target directory must not be the same as, inside, or contain the backup directory.",
                nameof(targetIndexDirectoryPath));

            // Validate structure and lengths before mutating the target. Checksums
            // are verified while streaming each file, before its atomic publication.
            manifest = ValidateBackupCore(backupDirectory, validateChecksums: false, cancellationToken);
            ValidateDirectoryForRestore(targetDirectory, options.OverwriteTargetDirectory);
            stagingDirectory = CreateRestoreStagingDirectory(targetDirectory);

            var restoredFiles = new List<string>(manifest.Files.Count);
            foreach (var entry in OrderForPublication(manifest.Files))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!entry.PresentInBackup)
                    throw new InvalidDataException($"Incremental backup '{backupDirectory}' requires its parent chain for restore.");
                ValidateManifestFileName(entry.FileName);
                if (!options.RestoreCommitStats && string.Equals(entry.Role, "commit-stats", StringComparison.Ordinal))
                    continue;

                var sourcePath = Path.Combine(backupDirectory, entry.FileName);
                var targetPath = Path.Combine(stagingDirectory, entry.FileName);
                CopyFileAtomically(
                    sourcePath, targetPath, entry.Length, entry.Crc32,
                    $"Backup file '{entry.FileName}' is corrupt and was not published to the restore target.",
                    syncDirectory: false,
                    cancellationToken);

                restoredFiles.Add(entry.FileName);
            }

            DirectoryFsync.Sync(stagingDirectory, strict: true);
            cancellationToken.ThrowIfCancellationRequested();

            IndexCheckResult? validation = options.ValidateAfterRestore ? CheckRestoredIndex(stagingDirectory, manifest, cancellationToken) : null;
            cancellationToken.ThrowIfCancellationRequested();

            // Publication is the final cancellation boundary. Once the target
            // swap begins, cancellation cannot leave a half-published root.
            PublishRestoreDirectory(
                stagingDirectory, targetDirectory, options.OverwriteTargetDirectory);
            stagingDirectory = null;

            result = new IndexRestoreResult
            {
                Manifest = manifest,
                TargetDirectoryPath = targetDirectory,
                RestoredFiles = restoredFiles,
                ValidationResult = validation
            };
            succeeded = true;
            return result;
        }
        catch
        {
            DeleteLeftoverDirectory(stagingDirectory, "restore staging directory cleanup");
            throw;
        }
        finally
        {
            sw.Stop();
            activity?.SetTag("operation.succeeded", succeeded);
            ApplyManifestActivityTags(activity, manifest);
            activity?.SetTag("index.restore.file_count", result?.RestoredFiles.Count ?? 0);
            activity?.SetTag("index.restore.validate_after_restore", options.ValidateAfterRestore);
            activity?.SetTag("index.restore.restore_commit_stats", options.RestoreCommitStats);
            activity?.SetTag("index.restore.overwrite", options.OverwriteTargetDirectory);
            LeanCorpusMaintenanceMetrics.RecordBackupRestore(
                sw.Elapsed,
                succeeded,
                options.ValidateAfterRestore,
                options.RestoreCommitStats,
                options.OverwriteTargetDirectory);
        }
    }

    /// <summary>
    /// Restores an ordered backup chain into a target index directory.
    /// </summary>
    /// <param name="backupDirectoryPaths">The full, then incremental, backup directories in restore order.</param>
    /// <param name="targetIndexDirectoryPath">The target index directory path.</param>
    /// <param name="options">Restore options.</param>
    /// <returns>The result of restoring the newest manifest.</returns>
    public static IndexRestoreResult Restore(
        IReadOnlyList<string> backupDirectoryPaths,
        string targetIndexDirectoryPath,
        IndexRestoreOptions? options = null)
        => Restore(backupDirectoryPaths, targetIndexDirectoryPath, options, CancellationToken.None);

    /// <summary>Restores a full incremental chain and observes cancellation before publication.</summary>
    public static IndexRestoreResult Restore(
        IReadOnlyList<string> backupDirectoryPaths,
        string targetIndexDirectoryPath,
        CancellationToken cancellationToken)
        => Restore(backupDirectoryPaths, targetIndexDirectoryPath, null, cancellationToken);

    /// <summary>Restores a full incremental chain and observes cancellation before publication.</summary>
    /// <param name="backupDirectoryPaths">The full, then incremental, backup directories in restore order.</param>
    /// <param name="targetIndexDirectoryPath">The target index directory path.</param>
    /// <param name="options">Restore options.</param>
    /// <param name="cancellationToken">Cancels restore before publication.</param>
    /// <returns>The result of restoring the newest manifest.</returns>
    public static IndexRestoreResult Restore(
        IReadOnlyList<string> backupDirectoryPaths,
        string targetIndexDirectoryPath,
        IndexRestoreOptions? options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(backupDirectoryPaths);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetIndexDirectoryPath);
        if (backupDirectoryPaths.Count == 0)
            throw new ArgumentException("At least one backup directory is required.", nameof(backupDirectoryPaths));
        PlatformFileSystem.ThrowIfBrowser("Index restore");
        cancellationToken.ThrowIfCancellationRequested();

        options ??= new IndexRestoreOptions();
        var targetDirectory = CanonicaliseDirectoryPath(targetIndexDirectoryPath, nameof(targetIndexDirectoryPath));
        var canonicalBackupDirectories = CanonicaliseDirectoryPaths(backupDirectoryPaths, nameof(backupDirectoryPaths));
        EnsureDirectoriesDoNotOverlap(
            targetDirectory,
            canonicalBackupDirectories,
            "Restore target directory must not be the same as, inside, or contain a backup directory.",
            nameof(targetIndexDirectoryPath));

        var chain = ReadBackupChain(canonicalBackupDirectories);
        var newest = chain[^1].Manifest;
        var sw = Stopwatch.StartNew();
        using var activity = LeanCorpusActivitySource.Source.StartActivity(LeanCorpusActivitySource.BackupRestore);
        var restoredFiles = new List<string>(newest.Files.Count);
        var succeeded = false;
        string? stagingDirectory = null;
        try
        {
            for (int i = 0; i < chain.Count; i++)
                ValidateManifestFiles(
                    chain[i].Directory, chain[i].Manifest,
                    validateChecksums: false,
                    cancellationToken);
            var locations = LocateFiles(chain);

            ValidateDirectoryForRestore(targetDirectory, options.OverwriteTargetDirectory);
            stagingDirectory = CreateRestoreStagingDirectory(targetDirectory);
            foreach (var entry in OrderForPublication(newest.Files))
            {
                cancellationToken.ThrowIfCancellationRequested();
                ValidateManifestFileName(entry.FileName);
                if (!options.RestoreCommitStats && string.Equals(entry.Role, "commit-stats", StringComparison.Ordinal))
                    continue;

                var sourcePath = Path.Combine(locations[entry.FileName], entry.FileName);
                var targetPath = Path.Combine(stagingDirectory, entry.FileName);
                CopyFileAtomically(
                    sourcePath, targetPath, entry.Length, entry.Crc32,
                    $"Backup file '{entry.FileName}' is corrupt and was not published to the restore target.",
                    syncDirectory: false,
                    cancellationToken);
                restoredFiles.Add(entry.FileName);
            }

            DirectoryFsync.Sync(stagingDirectory, strict: true);
            cancellationToken.ThrowIfCancellationRequested();

            IndexCheckResult? validation = options.ValidateAfterRestore ? CheckRestoredIndex(stagingDirectory, newest, cancellationToken) : null;
            cancellationToken.ThrowIfCancellationRequested();

            // Cancellation ends before the irreversible publication sequence.
            PublishRestoreDirectory(
                stagingDirectory, targetDirectory, options.OverwriteTargetDirectory);
            stagingDirectory = null;

            succeeded = true;
            return new IndexRestoreResult
            {
                Manifest = newest,
                TargetDirectoryPath = targetDirectory,
                RestoredFiles = restoredFiles,
                ValidationResult = validation
            };
        }
        catch
        {
            DeleteLeftoverDirectory(stagingDirectory, "restore staging directory cleanup");
            throw;
        }
        finally
        {
            sw.Stop();
            activity?.SetTag("operation.succeeded", succeeded);
            ApplyManifestActivityTags(activity, newest);
            activity?.SetTag("index.restore.file_count", restoredFiles.Count);
            activity?.SetTag("index.restore.chain_depth", chain.Count);
            activity?.SetTag("index.restore.validate_after_restore", options.ValidateAfterRestore);
            activity?.SetTag("index.restore.restore_commit_stats", options.RestoreCommitStats);
            activity?.SetTag("index.restore.overwrite", options.OverwriteTargetDirectory);
            LeanCorpusMaintenanceMetrics.RecordBackupRestore(sw.Elapsed, succeeded, options.ValidateAfterRestore, options.RestoreCommitStats, options.OverwriteTargetDirectory);
        }
    }

    /// <summary>Refuses a restored copy that fails its check, before it can replace the target.</summary>
    private static IndexCheckResult CheckRestoredIndex(string stagingDirectory, IndexBackupManifest manifest, CancellationToken cancellationToken)
    {
        using var directory = new MMapDirectory(stagingDirectory);
        var result = IndexValidator.Check(directory);
        if (result.IsHealthy)
            CheckRestoredContents(directory, manifest, result, cancellationToken);
        if (result.IsHealthy)
            return result;

        var errors = result.DetailedIssues.Where(static issue => issue.Severity == IndexCheckSeverity.Error).ToList();
        string more = errors.Count > 3 ? $" and {errors.Count - 3} more" : string.Empty;
        throw new InvalidDataException(
            $"The backup holds a damaged or incomplete index, so it was not restored and the target was not changed. " +
            $"{string.Join(" ", errors.Take(3).Select(static issue => $"{issue.Code}: {issue.Message}"))}{more}")
        {
            Data = { [nameof(IndexCheckResult)] = result },
        };
    }

    /// <summary>
    /// Checks each file against its own checksum. The manifest's checksums describe the files as they were copied,
    /// and versions before 4.3 could copy a file that was damaged already.
    /// </summary>
    private static void CheckRestoredContents(
        MMapDirectory directory,
        IndexBackupManifest manifest,
        IndexCheckResult result,
        CancellationToken cancellationToken)
    {
        var commit = ReadCommitData(Path.Combine(directory.DirectoryPath, manifest.CommitFileName));
        for (int i = 0; i < commit.Segments.Count; i++)
        {
            string segmentId = commit.Segments[i];
            var segment = SegmentInfo.ReadFrom(Path.Combine(directory.DirectoryPath, segmentId + ".seg"));
            commit.GetSegmentState(i)?.ApplyTo(segment);
            try
            {
                FileContentChecker.EnsureUndamaged(directory, new SegmentDescriptor(segment), CodecCatalog.Default, cancellationToken);
            }
            catch (InvalidDataException damage)
            {
                result.AddIssue(IndexCheckSeverity.Error, IndexCheckIssueCodes.CodecChecksumMismatch, damage.Message, null, segmentId, false);
            }
        }
    }

    private static List<(string Directory, IndexBackupManifest Manifest)> ReadBackupChain(IReadOnlyList<string> backupDirectoryPaths)
    {
        if (backupDirectoryPaths.Count == 0)
            throw new ArgumentException("At least one backup directory is required.", nameof(backupDirectoryPaths));

        var canonicalDirectories = CanonicaliseDirectoryPaths(backupDirectoryPaths, nameof(backupDirectoryPaths));
        EnsureDirectoriesDoNotOverlap(canonicalDirectories, nameof(backupDirectoryPaths));

        var chain = new List<(string Directory, IndexBackupManifest Manifest)>(canonicalDirectories.Length);
        string? previousFingerprint = null;
        for (int i = 0; i < canonicalDirectories.Length; i++)
        {
            var directory = canonicalDirectories[i];
            var (manifest, fingerprint) = ReadManifestWithSha256(directory);
            EnsureListsCommitOnce(manifest);
            if (i == 0)
            {
                if (manifest.Kind != IndexBackupKind.Full || manifest.ParentManifestSha256 is not null || manifest.ChainDepth != 1)
                    throw new InvalidDataException("The first backup in a chain must be a self-contained full backup.");
            }
            else
            {
                if (manifest.Kind != IndexBackupKind.Incremental
                    || !string.Equals(manifest.ParentManifestSha256, previousFingerprint, StringComparison.OrdinalIgnoreCase)
                    || manifest.ChainDepth != chain[^1].Manifest.ChainDepth + 1)
                    throw new InvalidDataException($"Backup chain link at '{directory}' does not match its immediate parent.");
            }

            chain.Add((directory, manifest));
            previousFingerprint = fingerprint;
        }

        return chain;
    }

    /// <summary>Refuses a manifest without its commit file, as that can never be opened as an index, or with a file listed twice.</summary>
    private static void EnsureListsCommitOnce(IndexBackupManifest manifest)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in manifest.Files ?? [])
        {
            if (!names.Add(entry.FileName))
                throw new InvalidDataException($"Backup manifest '{ManifestFileName}' lists '{entry.FileName}' more than once.");
        }

        if (!names.Contains(manifest.CommitFileName))
            throw new InvalidDataException($"Backup manifest '{ManifestFileName}' does not list its commit file '{manifest.CommitFileName}'.");
    }

    private static void ValidateManifestFiles(
        string directory,
        IndexBackupManifest manifest,
        bool validateChecksums,
        CancellationToken cancellationToken = default)
    {
        foreach (var entry in manifest.Files.Where(static entry => entry.PresentInBackup))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateManifestFileName(entry.FileName);
            var path = Path.Combine(directory, entry.FileName);
            if (!FileOpenRetry.FileExists(path))
                throw new InvalidDataException($"Backup file '{entry.FileName}' is missing from '{directory}'.");

            long length = FileOpenRetry.GetFileLength(path);
            if (length != entry.Length)
                throw new InvalidDataException($"Backup file '{entry.FileName}' has length {length}, expected {entry.Length}.");

            if (validateChecksums)
            {
                var checksum = ComputeFileCrc32(path);
                if (checksum != entry.Crc32)
                    throw new InvalidDataException($"Backup file '{entry.FileName}' has CRC-32 {checksum:x8}, expected {entry.Crc32:x8}.");
            }
        }
    }

    /// <summary>Finds the backup that holds the newest copy of each file the last backup lists.</summary>
    private static Dictionary<string, string> LocateFiles(List<(string Directory, IndexBackupManifest Manifest)> chain)
    {
        var copies = new Dictionary<(string Name, long Length, uint Crc32), string>();
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            foreach (var entry in chain[i].Manifest.Files.Where(static entry => entry.PresentInBackup))
                copies.TryAdd((entry.FileName, entry.Length, entry.Crc32), chain[i].Directory);
        }

        var located = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in chain[^1].Manifest.Files)
        {
            located[entry.FileName] = copies.TryGetValue((entry.FileName, entry.Length, entry.Crc32), out string? directory)
                ? directory
                : throw new InvalidDataException($"Backup chain does not contain file '{entry.FileName}'.");
        }

        return located;
    }

    private static CommitData ReadCommitData(string path)
    {
        var commitData = JsonSerializer.Deserialize(CommitFileFormat.ReadJson(path), LeanCorpusJsonContext.Default.CommitData)
            ?? throw new InvalidDataException($"Commit file '{Path.GetFileName(path)}' cannot be deserialised.");
        commitData.Validate();
        return commitData;
    }

    private static (int Generation, string FilePath) SelectCommit(string directoryPath, int? generation)
    {
        var commits = IndexFileInspector.FindCommitFiles(directoryPath);
        if (generation is null)
        {
            if (commits.Count == 0)
                throw new InvalidDataException("No commit file (segments_N) was found in the source index directory.");

            return commits[0];
        }

        foreach (var commit in commits)
        {
            if (commit.Generation == generation.Value)
                return commit;
        }

        throw new InvalidDataException($"Commit generation {generation.Value} was not found in the source index directory.");
    }

    private static IEnumerable<string> EnumerateSegmentFileNames(string directoryPath, string segmentId)
        => SegmentFileSet.Enumerate(directoryPath, segmentId, CodecCatalog.Default, includeTemporary: false)
            .FileNames;

    private static void AddEntry(
        Dictionary<string, IndexBackupFileEntry> entries,
        string directoryPath,
        string fileName,
        string? segmentId,
        string role,
        bool isRequired,
        bool isCommitFile)
    {
        ValidateManifestFileName(fileName);
        var path = Path.Combine(directoryPath, fileName);
        if (!FileOpenRetry.FileExists(path))
            throw new FileNotFoundException($"Required backup file '{fileName}' was not found.", path);

        entries[fileName] = new IndexBackupFileEntry
        {
            FileName = fileName,
            Length = FileOpenRetry.GetFileLength(path),
            Crc32 = ComputeFileCrc32(path),
            SegmentId = segmentId,
            Role = role,
            IsRequired = isRequired,
            IsCommitFile = isCommitFile
        };
    }

    private static string ClassifySegmentFile(string fileName, int commitGeneration)
    {
        if (string.Equals(fileName, $"stats_{commitGeneration}.json", StringComparison.Ordinal))
            return "commit-stats";
        return SegmentFileSet.GetBackupRole(fileName, CodecCatalog.Default);
    }

    private static void ApplyManifestActivityTags(Activity? activity, IndexBackupManifest? manifest)
    {
        if (manifest is null)
            return;

        activity?.SetTag("index.commit_generation", manifest.CommitGeneration);
        activity?.SetTag("index.backup.file_count", manifest.Files.Count);
        activity?.SetTag("index.backup.byte_count", GetManifestByteCount(manifest));
    }

    private static long GetManifestByteCount(IndexBackupManifest manifest)
    {
        long total = 0;
        foreach (var file in manifest.Files)
            total += file.Length;

        return total;
    }

    private static uint ComputeFileCrc32(string path)
    {
        using var stream = FileOpenRetry.OpenReadDelete(path);
        return Crc32.Compute(stream);
    }

    /// <summary>
    /// Makes a backup directory ready to write to. An existing backup stays as it is until the new one is complete,
    /// so for that the result is a new directory inside it to write to instead.
    /// </summary>
    private static string? PrepareBackupDirectory(string directoryPath, bool overwrite)
    {
        FileOpenRetry.CreateDirectory(directoryPath);
        if (!FileOpenRetry.EnumerateFileSystemEntries(directoryPath).Any())
            return null;
        if (!overwrite)
            throw new InvalidOperationException($"Backup directory '{directoryPath}' is not empty.");

        string staging = Path.Combine(directoryPath, $".new.{Guid.NewGuid():N}.tmp");
        FileOpenRetry.CreateDirectory(staging);
        return staging;
    }

    /// <summary>
    /// Swaps a finished backup, held in a directory inside the old one, for the old one. The files are moved one by one,
    /// as the directory itself may be a mounted volume that cannot be renamed. The old manifest leaves first and the new one
    /// arrives last, so a directory left part way through is never read as a backup.
    /// </summary>
    private static void ReplaceBackup(string backupDirectory, string finished)
    {
        string retired = Path.Combine(backupDirectory, $".retired.{Guid.NewGuid():N}.tmp");
        var moved = new Stack<(string From, string To)>();
        try
        {
            var previous = FileOpenRetry.EnumerateFileSystemEntries(backupDirectory).Where(path => path != finished).ToList();
            FileOpenRetry.CreateDirectory(retired);
            foreach (string path in previous.OrderBy(static path => Path.GetFileName(path) == ManifestFileName ? 0 : 1))
                MoveEntry(path, retired, moved);
            foreach (string path in FileOpenRetry.EnumerateFiles(finished).ToList().OrderBy(static path => Path.GetFileName(path) == ManifestFileName ? 1 : 0))
                MoveEntry(path, backupDirectory, moved);
            DirectoryFsync.Sync(backupDirectory, strict: true);
        }
        catch (Exception failure)
        {
            try
            {
                while (moved.TryPeek(out var move))
                {
                    MoveEntry(move.To, move.From);
                    moved.Pop();
                }
                DirectoryFsync.Sync(backupDirectory, strict: true);
            }
            catch (Exception rollbackFailure)
            {
                throw new IOException(
                    $"The new backup could not be moved into '{backupDirectory}', and the previous one could not be put back. " +
                    $"The previous files are in '{retired}' and the new ones in '{finished}'.",
                    new AggregateException(failure, rollbackFailure));
            }

            DeleteLeftoverDirectory(finished, "unpublished backup cleanup");
            DeleteLeftoverDirectory(retired, "retired backup cleanup");
            throw;
        }

        DeleteLeftoverDirectory(finished, "backup staging directory cleanup");
        DeleteLeftoverDirectory(retired, "retired backup cleanup");
    }

    private static void MoveEntry(string path, string directory, Stack<(string From, string To)> moved)
    {
        string target = Path.Combine(directory, Path.GetFileName(path));
        MoveEntry(path, target);
        moved.Push((path, target));
    }

    private static void MoveEntry(string source, string target)
    {
        if (FileOpenRetry.DirectoryExists(source))
            FileOpenRetry.MoveDirectory(source, target);
        else
            FileOpenRetry.Move(source, target);
    }

    /// <summary>
    /// Refuses to overwrite a backup that the new incremental one needs. Only the parent's own parent is known by checksum,
    /// so any other backup that is early enough in a chain to be one of its ancestors is refused as well. Overwriting
    /// removes everything in the directory, so this includes backups in the directories inside it.
    /// </summary>
    private static void EnsureNoEarlierLinkInside(string backupDirectory, string previousDirectory)
    {
        IndexBackupManifest? parent = null;
        var remaining = new Stack<string>([backupDirectory]);
        while (remaining.TryPop(out string? directory))
        {
            if (!FileOpenRetry.DirectoryExists(directory))
                continue;
            if (FileOpenRetry.FileExists(Path.Combine(directory, ManifestFileName)))
                EnsureNotAnEarlierLink(directory, parent ??= ReadManifestWithSha256(previousDirectory).Manifest);
            foreach (string inner in FileOpenRetry.EnumerateDirectories(directory))
            {
                // Removing a link to a directory leaves the directory alone.
                if (!FileOpenRetry.GetFileAttributes(inner).HasFlag(FileAttributes.ReparsePoint))
                    remaining.Push(inner);
            }
        }
    }

    private static void EnsureNotAnEarlierLink(string backupDirectory, IndexBackupManifest parent)
    {
        IndexBackupManifest existing;
        string fingerprint;
        try
        {
            (existing, fingerprint) = ReadManifestWithSha256(backupDirectory);
        }
        catch (Exception unreadable) when (unreadable is InvalidDataException or JsonException)
        {
            LeanCorpusActivitySource.TraceSwallowed(unreadable, "existing backup manifest read");
            return;
        }

        if (existing.ChainDepth >= parent.ChainDepth
            || existing.ChainDepth == parent.ChainDepth - 1 && !string.Equals(fingerprint, parent.ParentManifestSha256, StringComparison.OrdinalIgnoreCase))
            return;
        throw new InvalidOperationException(
            $"Backup directory '{backupDirectory}' holds a backup that the new incremental backup may depend on. Use another directory, or delete that backup first if it is not needed.");
    }

    private static void ClearDirectory(string directoryPath)
    {
        foreach (var file in FileOpenRetry.EnumerateFiles(directoryPath))
            FileOpenRetry.Delete(file);
        foreach (var directory in FileOpenRetry.EnumerateDirectories(directoryPath))
            FileOpenRetry.DeleteDirectory(directory, recursive: true);
    }

    private static void CopyFileAtomically(
        string sourcePath,
        string targetPath,
        long expectedLength,
        uint expectedCrc32,
        string validationError,
        bool syncDirectory,
        CancellationToken cancellationToken = default)
    {
        using var measurement = Diagnostics.FileSystemMeasurement.Start(Diagnostics.FileSystemMeasurement.BackupFileCopy);
        cancellationToken.ThrowIfCancellationRequested();
        FileOpenRetry.CreateDirectory(Path.GetDirectoryName(targetPath) ?? string.Empty);
        long length = 0;
        uint crc = Crc32.Begin();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            IndexAtomicFileWriter.Write(targetPath, durable: true, syncDirectory: syncDirectory, write: stream =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var source = FileOpenRetry.OpenReadDelete(sourcePath);
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    stream.Write(buffer, 0, read);
                    length += read;
                    crc = Crc32.Update(crc, buffer.AsSpan(0, read));
                }

                cancellationToken.ThrowIfCancellationRequested();
                uint actualCrc32 = Crc32.Finish(crc);
                if (length != expectedLength || actualCrc32 != expectedCrc32)
                {
                    throw new InvalidDataException(
                        $"{validationError} Length {length}, expected {expectedLength}; " +
                        $"CRC-32 {actualCrc32:x8}, expected {expectedCrc32:x8}.");
                }
            });
        }
        finally
        {
            measurement?.SetTag(Diagnostics.FileSystemMeasurement.BytesTag, length);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void WaitForRetry(CancellationToken cancellationToken, int milliseconds)
    {
        using var retry = FileSystemMeasurement.Start(FileSystemMeasurement.Retry);
        retry?.SetTag(FileSystemMeasurement.RetryDelayTag, milliseconds);
        cancellationToken.ThrowIfCancellationRequested();
        if (cancellationToken.WaitHandle.WaitOne(milliseconds))
            throw new OperationCanceledException(cancellationToken);
    }

    private static IEnumerable<IndexBackupFileEntry> OrderForPublication(IEnumerable<IndexBackupFileEntry> entries)
        => entries
            .OrderBy(static entry => entry.IsCommitFile ? 1 : 0)
            .ThenBy(static entry => entry.FileName, StringComparer.Ordinal);

    private static void ValidateDirectoryForRestore(string targetDirectory, bool overwrite)
    {
        if (FileOpenRetry.DirectoryExists(targetDirectory)
            && FileOpenRetry.EnumerateFileSystemEntries(targetDirectory).Any()
            && !overwrite)
        {
            throw new InvalidOperationException(
                $"Restore target directory '{targetDirectory}' is not empty.");
        }
    }

    private static string CreateRestoreStagingDirectory(string targetDirectory)
    {
        var parent = Path.GetDirectoryName(targetDirectory)
            ?? throw new InvalidOperationException("Restore target must have a parent directory.");
        FileOpenRetry.CreateDirectory(parent);
        var stagingDirectory = string.Concat(
            targetDirectory, ".restore.", Guid.NewGuid().ToString("N"), ".tmp");
        FileOpenRetry.CreateDirectory(stagingDirectory);
        return stagingDirectory;
    }

    /// <summary>
    /// Swaps the staged restore into place. A previous target is moved aside rather than cleared,
    /// so rollback can restore it after a failed move or directory barrier and leave the
    /// staging directory for the caller to discard. The retired copy is deleted only after the
    /// barrier succeeds.
    /// </summary>
    private static void PublishRestoreDirectory(
        string stagingDirectory,
        string targetDirectory,
        bool overwrite)
    {
        string parent = Path.GetDirectoryName(targetDirectory) ?? string.Empty;
        string? retired = null;
        using var writeLock = new RestoreTargetLock();
        if (FileOpenRetry.DirectoryExists(targetDirectory))
        {
            if (FileOpenRetry.EnumerateFileSystemEntries(targetDirectory).Any())
            {
                if (!overwrite)
                    throw new InvalidOperationException($"Restore target directory '{targetDirectory}' is not empty.");
                writeLock.Acquire(targetDirectory);
                retired = string.Concat(targetDirectory, ".retired.", Guid.NewGuid().ToString("N"), ".tmp");
                FileOpenRetry.MoveDirectory(targetDirectory, retired);
                writeLock.Moved = true;
            }
            else
            {
                FileOpenRetry.DeleteDirectory(targetDirectory, recursive: false);
            }
        }

        bool published = false;
        try
        {
            FileOpenRetry.MoveDirectory(stagingDirectory, targetDirectory);
            published = true;
            DirectoryFsync.Sync(parent, strict: true);
        }
        catch (Exception publicationFailure)
        {
            try
            {
                if (published)
                    FileOpenRetry.MoveDirectory(targetDirectory, stagingDirectory);
                if (retired is not null)
                {
                    FileOpenRetry.MoveDirectory(retired, targetDirectory);
                    writeLock.Moved = false;
                }
                if (published || retired is not null)
                    DirectoryFsync.Sync(parent, strict: true);
            }
            catch (Exception rollbackFailure)
            {
                string recovery = retired is null ? string.Empty : $" Check the previous index at '{retired}' before retrying.";
                throw new IOException($"Restore publication and rollback failed for '{targetDirectory}'.{recovery}",
                    new AggregateException(publicationFailure, rollbackFailure));
            }
            throw;
        }

        DeleteLeftoverDirectory(retired, "retired restore target cleanup");
    }

    /// <summary>
    /// Holds the writer's lock of the index that a restore replaces, so the index is not moved away from under an open
    /// writer and no writer opens it in the meantime.
    /// </summary>
    private sealed class RestoreTargetLock : IDisposable
    {
        private Stream? _lock;
        private string _path = string.Empty;

        /// <summary>Whether the locked index was moved away, and its lock file with it.</summary>
        internal bool Moved { get; set; }

        internal void Acquire(string targetDirectory)
        {
            _path = Path.Combine(targetDirectory, "write.lock");
            try
            {
                _lock = FileOpenRetry.OpenWriteLock(_path);
            }
            catch (IOException exception)
            {
                throw new IOException($"Restore target directory '{targetDirectory}' is open for writing. Close its writer first.", exception);
            }

            // Windows does not move a directory while a file in it is open. There, a writer's own open lock also stops
            // the move, so knowing that no writer had it is enough.
            if (OperatingSystem.IsWindows())
            {
                FileOpenRetry.ReleaseWriteLock(_lock, _path);
                _lock = null;
            }
        }

        public void Dispose()
        {
            if (_lock is null)
                return;
            // A moved lock file is deleted with the old index. The one at its path now would be another writer's.
            if (Moved)
                _lock.Dispose();
            else
                FileOpenRetry.ReleaseWriteLock(_lock, _path);
        }
    }

    private static void DeleteLeftoverDirectory(string? directory, string purpose)
    {
        if (directory is null || !FileOpenRetry.DirectoryExists(directory))
            return;

        try
        {
            FileOpenRetry.DeleteDirectory(directory, recursive: true);
        }
        catch (Exception ex)
        {
            LeanCorpusActivitySource.TraceSwallowed(ex, purpose);
        }
    }

    private static void ValidateManifestFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            throw new InvalidDataException("Backup manifest contains an empty file name.");
        if (Path.IsPathRooted(fileName))
            throw new InvalidDataException($"Backup manifest file name '{fileName}' is rooted.");
        if (!string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
            throw new InvalidDataException($"Backup manifest file name '{fileName}' is not a simple file name.");
        if (fileName.Contains("..", StringComparison.Ordinal) ||
            fileName.Contains(Path.DirectorySeparatorChar) ||
            fileName.Contains(Path.AltDirectorySeparatorChar))
            throw new InvalidDataException($"Backup manifest file name '{fileName}' is unsafe.");
    }

    private static string[] CanonicaliseDirectoryPaths(
        IReadOnlyList<string> paths,
        string parameterName)
    {
        var canonicalPaths = new string[paths.Count];
        for (int i = 0; i < paths.Count; i++)
            canonicalPaths[i] = CanonicaliseDirectoryPath(paths[i], parameterName);

        return canonicalPaths;
    }

    private static string CanonicaliseDirectoryPath(string path, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var canonicalPath = NormaliseDirectory(path);
        for (int attempt = 0; attempt < MaxCanonicalPathResolutionDepth; attempt++)
        {
            var reparsePointPath = FindReparsePoint(canonicalPath);
            if (reparsePointPath is null)
                return canonicalPath;

            string? targetPath;
            try
            {
                targetPath = FileOpenRetry.ResolveDirectoryLinkTarget(reparsePointPath);
            }
            catch (Exception ex) when (ex is ArgumentException
                or IOException
                or UnauthorizedAccessException
                or NotSupportedException)
            {
                throw new ArgumentException(
                    $"Directory path '{path}' contains a reparse point that cannot be resolved safely.",
                    parameterName,
                    ex);
            }

            if (targetPath is null)
            {
                throw new ArgumentException(
                    $"Directory path '{path}' contains a reparse point that does not resolve to a directory.",
                    parameterName);
            }

            var resolvedTargetPath = NormaliseDirectory(targetPath);
            var remainingPath = Path.GetRelativePath(reparsePointPath, canonicalPath);
            var nextPath = remainingPath == "."
                ? resolvedTargetPath
                : NormaliseDirectory(Path.Combine(resolvedTargetPath, remainingPath));
            if (SameDirectory(nextPath, canonicalPath))
            {
                throw new ArgumentException(
                    $"Directory path '{path}' contains a reparse point that cannot be resolved safely.",
                    parameterName);
            }

            canonicalPath = nextPath;
        }

        throw new ArgumentException(
            $"Directory path '{path}' contains too many nested reparse points to resolve safely.",
            parameterName);
    }

    private static string? FindReparsePoint(string path)
    {
        var current = path;
        while (true)
        {
            try
            {
                if ((FileOpenRetry.GetFileAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    return current;
            }
            catch (FileNotFoundException)
            {
            }
            catch (DirectoryNotFoundException)
            {
            }

            var parent = Path.GetDirectoryName(current);
            if (parent is null)
                return null;

            parent = NormaliseDirectory(parent);
            if (SameDirectory(parent, current))
                return null;

            current = parent;
        }
    }

    private static void EnsureDirectoriesDoNotOverlap(
        string left,
        string right,
        string message,
        string parameterName)
    {
        if (DirectoriesOverlap(left, right))
            throw new ArgumentException(message, parameterName);
    }

    private static void EnsureDirectoriesDoNotOverlap(
        string directory,
        IReadOnlyList<string> otherDirectories,
        string message,
        string parameterName)
    {
        for (int i = 0; i < otherDirectories.Count; i++)
            EnsureDirectoriesDoNotOverlap(directory, otherDirectories[i], message, parameterName);
    }

    private static void EnsureDirectoriesDoNotOverlap(
        IReadOnlyList<string> directories,
        string parameterName)
    {
        for (int i = 0; i < directories.Count; i++)
        {
            for (int j = i + 1; j < directories.Count; j++)
            {
                if (DirectoriesOverlap(directories[i], directories[j]))
                {
                    throw new ArgumentException(
                        "Backup chain directories must not be the same as, inside, or contain one another.",
                        parameterName);
                }
            }
        }
    }

    private static bool DirectoriesOverlap(string left, string right)
        => IsSameOrDescendant(left, right) || IsSameOrDescendant(right, left);

    private static bool IsSameOrDescendant(string candidate, string ancestor)
    {
        if (SameDirectory(candidate, ancestor))
            return true;

        if (!candidate.StartsWith(ancestor, StringComparison.OrdinalIgnoreCase))
            return false;

        return ancestor.Length > 0
            && (IsDirectorySeparator(ancestor[^1])
                || (candidate.Length > ancestor.Length && IsDirectorySeparator(candidate[ancestor.Length])));
    }

    private static bool IsDirectorySeparator(char value)
        => value == Path.DirectorySeparatorChar || value == Path.AltDirectorySeparatorChar;

    private static bool SameDirectory(string left, string right)
        => string.Equals(NormaliseDirectory(left), NormaliseDirectory(right), StringComparison.OrdinalIgnoreCase);

    private static string NormaliseDirectory(string path)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
}
