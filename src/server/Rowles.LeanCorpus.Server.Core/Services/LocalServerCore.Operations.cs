using System.Text.Json;
using Rowles.LeanCorpus.Index.Backup;
using Rowles.LeanCorpus.Index.Migration;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Search;
using Rowles.LeanCorpus.Server.Abstractions.Ports;
using Rowles.LeanCorpus.Server.Abstractions.Serialisation;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using Rowles.LeanCorpus.Server.Core.Execution;
using Rowles.LeanCorpus.Server.Core.Operations;
using Rowles.LeanCorpus.Server.Core.Runtime;
using Rowles.LeanCorpus.Server.Core.Storage;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Server.Core.Services;

public sealed partial class LocalServerCore
{
    private const string BackupDescriptorFileName = "server-backup.json";
    private const string BackupIndexFolder = "index";
    private const int MaximumBackupChainDepth = 64;
    private const int ReportedReindexFailures = 10;

    #region Starting operations

    /// <inheritdoc />
    public async ValueTask<ServiceResult<OperationStatus>> StartForceMergeAsync(StartForceMergeRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.ManageOperations, request.IndexName, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitManagementAsync(start, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<OperationStatus>(start.Context, refused);
        if (!TryGetEntry(request.IndexName, out _))
            return Failure<OperationStatus>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        if (request.MaxSegments < 1)
            return Failure<OperationStatus>(start.Context, new ApiFailure("invalid_operation", "maxSegments must be at least 1."));
        return await StartOperationAsync(start, OperationType.ForceMerge, request.IndexName, (run, token) => Task.Run(() => RunForceMerge(run, request, token), token)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<OperationStatus>> StartBackupAsync(StartBackupRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.ManageOperations, request.IndexName, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitManagementAsync(start, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<OperationStatus>(start.Context, refused);
        if (!TryGetEntry(request.IndexName, out IndexRuntimeEntry? entry))
            return Failure<OperationStatus>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        if (!IndexName.IsValid(request.BackupName))
            return Failure<OperationStatus>(start.Context, new ApiFailure("invalid_backup_name", "Backup names may contain only ASCII letters, digits, underscores, and hyphens."));
        if (Directory.Exists(BackupPath(request.BackupName)))
            return Failure<OperationStatus>(start.Context, new ApiFailure("backup_exists", "A backup with that name already exists."));
        if (request.ParentBackupName is { } parentName)
        {
            ServerBackupDescriptor? parent = TryReadBackup(parentName);
            if (parent is null)
                return Failure<OperationStatus>(start.Context, new ApiFailure("backup_not_found", $"The parent backup '{parentName}' does not exist."));
            if (parent.Registration.Id != entry!.Registration.Id)
                return Failure<OperationStatus>(start.Context, new ApiFailure("invalid_backup_parent", "An incremental backup's parent must be a backup of the same index."));
        }
        return await StartOperationAsync(start, OperationType.Backup, request.IndexName, (run, token) => Task.Run(() => RunBackup(run, request, token), token)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<OperationStatus>> StartRestoreAsync(StartRestoreRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.ManageOperations, request.IndexName, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitManagementAsync(start, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<OperationStatus>(start.Context, refused);
        if (!IndexName.IsValid(request.IndexName))
            return Failure<OperationStatus>(start.Context, new ApiFailure("invalid_index_name", "Index names may contain only ASCII letters, digits, underscores, and hyphens."));
        if (TryGetEntry(request.IndexName, out _))
            return Failure<OperationStatus>(start.Context, new ApiFailure("index_exists", "An index or alias with that name already exists."));
        if (!IndexName.IsValid(request.BackupName) || TryReadBackup(request.BackupName) is null)
            return Failure<OperationStatus>(start.Context, new ApiFailure("backup_not_found", "The backup does not exist."));
        return await StartOperationAsync(start, OperationType.Restore, request.IndexName, (run, token) => RunRestoreAsync(run, request, token)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<OperationStatus>> StartCodecMigrationAsync(StartCodecMigrationRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.ManageOperations, request.IndexName, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitManagementAsync(start, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<OperationStatus>(start.Context, refused);
        if (!TryGetEntry(request.IndexName, out _))
            return Failure<OperationStatus>(start.Context, new ApiFailure("index_not_found", "The index does not exist."));
        return await StartOperationAsync(start, OperationType.CodecMigration, request.IndexName, (run, token) => RunCodecMigrationAsync(run, request, token)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<OperationStatus>> StartReindexAsync(StartReindexRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        using OperationStart start = await BeginAsync(OperationKind.ManageOperations, request.DestinationIndex, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitManagementAsync(start, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<OperationStatus>(start.Context, refused);
        if (!TryGetEntry(request.SourceIndex, out IndexRuntimeEntry? source) || !TryGetEntry(request.DestinationIndex, out IndexRuntimeEntry? destination))
            return Failure<OperationStatus>(start.Context, new ApiFailure("index_not_found", "The source and destination indexes must both exist."));
        if (ReferenceEquals(source, destination))
            return Failure<OperationStatus>(start.Context, new ApiFailure("invalid_reindex_request", "The source and destination must be different indexes."));
        int maximumBatch = Math.Min(_options.MaximumScanBatchSize, _options.MaximumBulkOperations);
        if (request.BatchSize < 1 || request.BatchSize > maximumBatch)
            return Failure<OperationStatus>(start.Context, new ApiFailure("invalid_reindex_request", $"The batch size must be between 1 and {maximumBatch}."));
        if (_executor is not LocalIndexExecutor)
            return Failure<OperationStatus>(start.Context, new ApiFailure("feature_unavailable", "Reindex needs the built-in local executor."));
        if (request.SwapAlias is { } alias && (!IndexName.IsValid(alias) || (TryGetEntry(alias, out _) && !_registry.IsAlias(alias))))
            return Failure<OperationStatus>(start.Context, new ApiFailure("invalid_alias", $"'{alias}' cannot be used as an alias: it is invalid or names an index."));
        return await StartOperationAsync(start, OperationType.Reindex, request.DestinationIndex, (run, token) => RunReindexAsync(run, request, token)).ConfigureAwait(false);
    }

    private async ValueTask<ApiFailure?> AdmitManagementAsync(OperationStart start, CancellationToken cancellationToken)
    {
        if (start.Failure is { } authenticationFailure)
            return authenticationFailure;
        if (await AuthoriseAsync(start.Context, EndpointAccess.Administrative, cancellationToken).ConfigureAwait(false) is { } failure)
            return failure;
        return await RequireLocalFeatureAsync(start.Context, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<ServiceResult<OperationStatus>> StartOperationAsync(OperationStart start, OperationType type, string target, Func<OperationRun, CancellationToken, Task<JsonElement?>> work)
    {
        OperationStatus status = await _operations.StartAsync(type, target, start.Context, work).ConfigureAwait(false);
        await PublishAuditAsync(start.Context, true, null, CancellationToken.None).ConfigureAwait(false);
        return Success(start.Context, status);
    }

    #endregion

    #region Following operations

    /// <inheritdoc />
    public async ValueTask<ServiceResult<OperationStatus>> GetOperationAsync(string operationId, CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.ReadOperations, null, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitOperationReadAsync(start, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<OperationStatus>(start.Context, refused);
        return _operations.Find(operationId ?? string.Empty) is { } status
            ? Success(start.Context, status)
            : Failure<OperationStatus>(start.Context, OperationNotFound());
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<IReadOnlyList<OperationStatus>>> ListOperationsAsync(CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.ReadOperations, null, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitOperationReadAsync(start, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<IReadOnlyList<OperationStatus>>(start.Context, refused);
        return Success(start.Context, _operations.List());
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<OperationStatus>> CancelOperationAsync(string operationId, CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.ManageOperations, null, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitManagementAsync(start, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<OperationStatus>(start.Context, refused);
        OperationStatus? status = await _operations.CancelAsync(operationId ?? string.Empty).ConfigureAwait(false);
        if (status is null)
            return Failure<OperationStatus>(start.Context, OperationNotFound());
        await PublishAuditAsync(start.Context, true, null, CancellationToken.None).ConfigureAwait(false);
        return Success(start.Context, status);
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<IAsyncEnumerable<OperationStatus>>> WatchOperationAsync(string operationId, CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.ReadOperations, null, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitOperationReadAsync(start, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<IAsyncEnumerable<OperationStatus>>(start.Context, refused);
        return _operations.Watch(operationId ?? string.Empty, cancellationToken) is { } stream
            ? Success(start.Context, stream)
            : Failure<IAsyncEnumerable<OperationStatus>>(start.Context, OperationNotFound());
    }

    /// <inheritdoc />
    public async ValueTask<ServiceResult<IReadOnlyList<BackupSummary>>> ListBackupsAsync(CancellationToken cancellationToken = default)
    {
        using OperationStart start = await BeginAsync(OperationKind.ReadOperations, null, null, null, cancellationToken).ConfigureAwait(false);
        if (await AdmitOperationReadAsync(start, cancellationToken).ConfigureAwait(false) is { } refused)
            return Failure<IReadOnlyList<BackupSummary>>(start.Context, refused);
        string root = BackupRoot;
        BackupSummary[] backups = !Directory.Exists(root)
            ? []
            : Directory.EnumerateDirectories(root)
                .Select(Path.GetFileName)
                .Where(name => name is not null && IndexName.IsValid(name))
                .Select(name => TryReadBackup(name!))
                .OfType<ServerBackupDescriptor>()
                .Select(ToSummary)
                .OrderByDescending(backup => backup.CreatedUtc)
                .ToArray();
        return Success(start.Context, (IReadOnlyList<BackupSummary>)backups);
    }

    private async ValueTask<ApiFailure?> AdmitOperationReadAsync(OperationStart start, CancellationToken cancellationToken)
    {
        if (start.Failure is { } authenticationFailure)
            return authenticationFailure;
        return await AuthoriseAsync(start.Context, EndpointAccess.Administrative, cancellationToken).ConfigureAwait(false);
    }

    private static ApiFailure OperationNotFound() => new("operation_not_found", "The operation does not exist or is no longer retained.");

    #endregion

    #region Operation work

    private JsonElement? RunForceMerge(OperationRun run, StartForceMergeRequest request, CancellationToken cancellationToken)
    {
        IndexRuntimeEntry entry = Entry(request.IndexName);
        int before;
        using (SearcherLease lease = entry.Runtime.Searchers.AcquireLease())
            before = lease.Searcher.GetSegmentReaders().Count;
        run.Report(0, 1, "merging");
        cancellationToken.ThrowIfCancellationRequested();
        System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
        int merged = entry.Runtime.ForceMerge(request.MaxSegments);
        using SearcherLease after = entry.Runtime.Searchers.AcquireLease();
        run.Report(1, 1, "merged");
        IndexMaintenanceResponse response = new(request.IndexName, "forcemerge", after.CommitGeneration, before, after.Searcher.GetSegmentReaders().Count, merged, stopwatch.Elapsed.TotalMilliseconds);
        return JsonSerializer.SerializeToElement(response, ServerJsonSerialiserContext.Default.IndexMaintenanceResponse);
    }

    private JsonElement? RunBackup(OperationRun run, StartBackupRequest request, CancellationToken cancellationToken)
    {
        IndexRuntimeEntry entry = Entry(request.IndexName);
        string final = BackupPath(request.BackupName);
        if (Directory.Exists(final))
            throw new LocalExecutionException(new ApiFailure("backup_exists", "A backup with that name already exists."));
        run.Report(0, 2, "committing");
        if (entry.Handle.Mode == LocalIndexOpenMode.ReadWrite)
            entry.Runtime.CommitOrThrow(refresh: false);
        Directory.CreateDirectory(BackupRoot);
        string staging = Path.Combine(BackupRoot, $".{request.BackupName}.{Guid.NewGuid():N}.staging");
        try
        {
            run.Report(1, 2, "copying");
            IndexBackupOptions options = new()
            {
                PreviousBackupDirectoryPath = request.ParentBackupName is { } parent ? Path.Combine(BackupPath(parent), BackupIndexFolder) : null,
            };
            IndexBackupResult backup = IndexBackup.Backup(entry.Handle.DirectoryPath, Path.Combine(staging, BackupIndexFolder), options, cancellationToken);
            ServerBackupDescriptor descriptor = new(
                ServerBackupDescriptor.CurrentFormatVersion,
                request.BackupName,
                entry.Registration,
                request.ParentBackupName,
                backup.Manifest.CommitGeneration,
                backup.Manifest.CreatedAtUtc,
                backup.Manifest.Files.Count);
            File.WriteAllBytes(Path.Combine(staging, BackupDescriptorFileName), JsonSerializer.SerializeToUtf8Bytes(descriptor, RegistryJsonSerialiserContext.Default.ServerBackupDescriptor));
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                Directory.Move(staging, final);
            }
            catch (IOException) when (Directory.Exists(final))
            {
                throw new LocalExecutionException(new ApiFailure("backup_exists", "A backup with that name already exists."));
            }
            run.Report(2, 2, "published");
            return JsonSerializer.SerializeToElement(new BackupResult(ToSummary(descriptor), backup.CopiedFiles.Count), ServerJsonSerialiserContext.Default.BackupResult);
        }
        finally
        {
            if (Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    private async Task<JsonElement?> RunRestoreAsync(OperationRun run, StartRestoreRequest request, CancellationToken cancellationToken)
    {
        ServerBackupDescriptor backup = TryReadBackup(request.BackupName)
            ?? throw new LocalExecutionException(new ApiFailure("backup_not_found", "The backup does not exist."));
        IReadOnlyList<string> chain = ResolveBackupChain(backup);
        run.Report(0, 2, "creating index");
        IndexRegistration registration = backup.Registration with
        {
            Name = request.IndexName,
            Id = Guid.NewGuid().ToString("N"),
            CreatedUtc = run.Time.GetUtcNow(),
        };
        await _ports.Lifecycle.OnTransitionAsync(new IndexLifecycleEvent(run.Context, request.IndexName, IndexLifecycleStage.Creating), cancellationToken).ConfigureAwait(false);
        IndexRuntimeEntry entry = await _registry.CreateAsync(registration, cancellationToken).ConfigureAwait(false)
            ?? throw new LocalExecutionException(new ApiFailure("index_exists", "An index or alias with that name already exists."));
        IndexRestoreResult restored;
        try
        {
            run.Report(1, 2, "restoring");
            restored = await entry.Handle.RunOfflineAsync(
                (directory, token) => IndexBackup.Restore(chain, directory, new IndexRestoreOptions { OverwriteTargetDirectory = true }, token),
                cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // The new index never served a request; remove it so a retry can reuse the name.
            await _registry.DeleteAsync(request.IndexName, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        await _ports.Lifecycle.OnTransitionAsync(new IndexLifecycleEvent(run.Context, request.IndexName, IndexLifecycleStage.Created), CancellationToken.None).ConfigureAwait(false);
        run.Report(2, 2, "restored");
        return JsonSerializer.SerializeToElement(new RestoreResult(request.IndexName, restored.Manifest.CommitGeneration, restored.RestoredFiles.Count), ServerJsonSerialiserContext.Default.RestoreResult);
    }

    private async Task<JsonElement?> RunCodecMigrationAsync(OperationRun run, StartCodecMigrationRequest request, CancellationToken cancellationToken)
    {
        IndexRuntimeEntry entry = Entry(request.IndexName);
        CodecMigrationResult result;
        if (request.DryRun)
        {
            run.Report(0, 1, "planning");
            // Planning only reads the directory, so the index stays online.
            IndexCodecMigrationPlan plan = await Task.Run(() =>
            {
                using MMapDirectory directory = new(entry.Handle.DirectoryPath);
                return IndexCodecMigrator.Plan(directory);
            }, cancellationToken).ConfigureAwait(false);
            result = new CodecMigrationResult(true, plan.CanExecute,
                plan.Actions.Select(action => action.Description).ToArray(),
                plan.Issues.Select(issue => $"{issue.Code}: {issue.Message}").ToArray());
        }
        else
        {
            run.Report(0, 1, "migrating offline");
            IndexCodecMigrationResult migrated = await entry.Handle.RunOfflineAsync((path, token) =>
            {
                token.ThrowIfCancellationRequested();
                using MMapDirectory directory = new(path);
                return IndexCodecMigrator.Migrate(directory, new IndexCodecMigrationOptions { DryRun = false });
            }, cancellationToken).ConfigureAwait(false);
            if (!migrated.Succeeded)
                throw new LocalExecutionException(new ApiFailure("codec_migration_failed",
                    string.Join(" ", migrated.Issues.Select(issue => $"{issue.Code}: {issue.Message}").DefaultIfEmpty("The codec migration did not complete."))));
            result = new CodecMigrationResult(false, true,
                migrated.ExecutedActions.Select(action => action.Description).ToArray(),
                migrated.Issues.Select(issue => $"{issue.Code}: {issue.Message}").ToArray());
        }
        run.Report(1, 1, "done");
        return JsonSerializer.SerializeToElement(result, ServerJsonSerialiserContext.Default.CodecMigrationResult);
    }

    private async Task<JsonElement?> RunReindexAsync(OperationRun run, StartReindexRequest request, CancellationToken cancellationToken)
    {
        LocalIndexExecutor local = LocalExecutor;
        QueryDefinition query = request.Query ?? new MatchAllQueryDefinition();
        long copied = 0, failed = 0;
        long? total = null;
        List<BulkDocumentResult> failures = [];
        IReadOnlyList<object?>? after = null;
        bool finished = false;
        while (!finished)
        {
            // A scan is bounded by the maximum scan duration; a long copy resumes from its cursor on a fresh snapshot.
            IScanCursor cursor;
            try
            {
                cursor = await local.OpenScanAsync(Entry(request.SourceIndex).Handle, new ScanRequest(query, request.BatchSize, SearchAfter: after), static () => { }, cancellationToken).ConfigureAwait(false);
            }
            catch (Rowles.LeanCorpus.Search.QueryExpansionLimitException exception)
            {
                throw new LocalExecutionException(new ApiFailure("query_too_complex", exception.Message));
            }
            await using (cursor.ConfigureAwait(false))
            {
                total ??= cursor.TotalHits;
                try
                {
                    while (await cursor.ReadNextAsync(cancellationToken).ConfigureAwait(false) is { } batch)
                    {
                        BulkDocumentOperation[] operations = batch.Hits
                            .Where(hit => hit.Document is not null)
                            .Select(hit => new BulkDocumentOperation(DocumentOperationKind.Index, hit.DocumentId, hit.Document))
                            .ToArray();
                        if (operations.Length > 0)
                        {
                            LocalWriteResult written = await _executor.WriteAsync(run.Context, Entry(request.DestinationIndex).Handle,
                                new BulkDocumentsRequest(request.DestinationIndex, operations), cancellationToken).ConfigureAwait(false);
                            foreach (BulkDocumentResult item in written.Items)
                            {
                                if (item.Accepted)
                                {
                                    copied++;
                                    continue;
                                }
                                failed++;
                                if (failures.Count < ReportedReindexFailures)
                                    failures.Add(item);
                            }
                        }
                        after = batch.Cursor;
                        run.Report(copied + failed, total, "copying");
                    }
                    finished = true;
                }
                catch (ScanExpiredException)
                {
                    // Resume from the last cursor.
                }
            }
        }
        run.Report(copied + failed, total, "committing");
        Entry(request.DestinationIndex).Runtime.CommitOrThrow(refresh: true);
        if (request.SwapAlias is { } alias)
        {
            run.Report(copied + failed, total, "swapping alias");
            if (await SwapAliasAsync(alias, Entry(request.DestinationIndex).Registration.Name, CancellationToken.None).ConfigureAwait(false) is { } refused)
                throw new LocalExecutionException(refused);
        }
        return JsonSerializer.SerializeToElement(new ReindexResult(copied, failed, failures, request.SwapAlias), ServerJsonSerialiserContext.Default.ReindexResult);
    }

    #endregion

    #region Backups

    private string BackupRoot => _options.BackupRoot is { Length: > 0 } root
        ? Path.GetFullPath(root)
        : Path.Combine(Path.GetFullPath(_options.DataRoot), "backups");

    private string BackupPath(string name) => Path.Combine(BackupRoot, name);

    private ServerBackupDescriptor? TryReadBackup(string name)
    {
        if (!IndexName.IsValid(name))
            return null;
        string path = Path.Combine(BackupPath(name), BackupDescriptorFileName);
        if (!File.Exists(path))
            return null;
        try
        {
            ServerBackupDescriptor? descriptor = JsonSerializer.Deserialize(File.ReadAllBytes(path), RegistryJsonSerialiserContext.Default.ServerBackupDescriptor);
            return descriptor is { FormatVersion: ServerBackupDescriptor.CurrentFormatVersion } && descriptor.Name == name ? descriptor : null;
        }
        catch (Exception exception) when (exception is JsonException or IOException)
        {
            return null;
        }
    }

    /// <summary>Returns the backup's index folders from the full backup to this one, the order Core restores a chain in.</summary>
    private IReadOnlyList<string> ResolveBackupChain(ServerBackupDescriptor backup)
    {
        List<string> chain = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        for (ServerBackupDescriptor? current = backup; current is not null;)
        {
            if (!seen.Add(current.Name) || chain.Count >= MaximumBackupChainDepth)
                throw new LocalExecutionException(new ApiFailure("invalid_backup_chain", "The backup chain is circular or too deep."));
            chain.Add(Path.Combine(BackupPath(current.Name), BackupIndexFolder));
            if (current.ParentBackupName is not { } parent)
                break;
            current = TryReadBackup(parent)
                ?? throw new LocalExecutionException(new ApiFailure("backup_not_found", $"The parent backup '{parent}' is missing."));
        }
        chain.Reverse();
        return chain;
    }

    private static BackupSummary ToSummary(ServerBackupDescriptor descriptor) =>
        new(descriptor.Name, descriptor.Registration.Name, descriptor.ParentBackupName, descriptor.CommitGeneration, descriptor.CreatedUtc, descriptor.FileCount);

    #endregion
}
