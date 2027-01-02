using System.Diagnostics;
using System.Text.Json;
using Rowles.LeanCorpus.Codecs.CodecKit;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Serialisation;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Index.Backup;

/// <summary>
/// Creates, validates, and restores LeanCorpus index backups.
/// </summary>
/// <remarks>
/// Participating directories are canonicalised before they are compared. Backup and restore reject
/// directories that are the same as, inside, or contain another participating directory. Reparse-point
/// components are resolved when the platform exposes a safe target; unresolved components are rejected.
/// </remarks>
public static partial class IndexBackup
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
            // Retry if a file disappears. A background merge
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

            AddSegmentFiles(entries, sourceDirectory, segmentInfo, selectedCommit.Generation, cancellationToken);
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

    private static void AddSegmentFiles(
        Dictionary<string, IndexBackupFileEntry> entries,
        string sourceDirectory,
        SegmentInfo segmentInfo,
        int generation,
        CancellationToken cancellationToken)
    {
        string segmentId = segmentInfo.SegmentId;
        var requiredExtensions = segmentInfo.IsCompoundFile
            ? new[] { ".seg", ".cfs" }
            : RequiredSegmentExtensions;
        foreach (var extension in requiredExtensions)
            AddEntry(entries, sourceDirectory, segmentId + extension, segmentId, ClassifySegmentFile(segmentId + extension, generation), isRequired: true, isCommitFile: false);

        if (DeletionStateValidator.RequiresFile(segmentInfo))
        {
            string deletionFileName = DeletionStateValidator.GetFileName(segmentInfo);
            AddEntry(entries, sourceDirectory, deletionFileName, segmentId,
                ClassifySegmentFile(deletionFileName, generation), isRequired: true, isCommitFile: false);
        }

        foreach (var fileName in EnumerateSegmentFileNames(sourceDirectory, segmentId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (entries.ContainsKey(fileName))
                continue;

            AddEntry(entries, sourceDirectory, fileName, segmentId, ClassifySegmentFile(fileName, generation), isRequired: false, isCommitFile: false);
        }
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

                    copiedFiles = WriteBackupFiles(sourceDirectory, writtenDirectory, manifest, cancellationToken);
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

    private static List<string> WriteBackupFiles(
        string sourceDirectory,
        string writtenDirectory,
        IndexBackupManifest manifest,
        CancellationToken cancellationToken)
    {
        var copiedFiles = new List<string>(manifest.Files.Count);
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
        return copiedFiles;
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
}
