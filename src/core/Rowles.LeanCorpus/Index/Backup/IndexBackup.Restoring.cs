using System.Diagnostics;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Backup;

public static partial class IndexBackup
{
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
        using var writeLock = new RestoreTargetLock();
        string? retired = RetireRestoreTarget(targetDirectory, overwrite, writeLock);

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

    private static string? RetireRestoreTarget(string targetDirectory, bool overwrite, RestoreTargetLock writeLock)
    {
        if (!FileOpenRetry.DirectoryExists(targetDirectory))
            return null;
        if (!FileOpenRetry.EnumerateFileSystemEntries(targetDirectory).Any())
        {
            FileOpenRetry.DeleteDirectory(targetDirectory, recursive: false);
            return null;
        }

        if (!overwrite)
            throw new InvalidOperationException($"Restore target directory '{targetDirectory}' is not empty.");
        writeLock.Acquire(targetDirectory);
        string retired = string.Concat(targetDirectory, ".retired.", Guid.NewGuid().ToString("N"), ".tmp");
        FileOpenRetry.MoveDirectory(targetDirectory, retired);
        writeLock.Moved = true;
        return retired;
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
}
