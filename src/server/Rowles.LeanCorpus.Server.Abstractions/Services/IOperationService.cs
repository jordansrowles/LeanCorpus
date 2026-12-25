using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;

namespace Rowles.LeanCorpus.Server.Abstractions.Services;

/// <summary>
/// Starts and follows long-running operations. Every start call returns as soon as the operation is accepted; follow it
/// with <see cref="GetOperationAsync"/> or <see cref="WatchOperationAsync"/>.
/// </summary>
public interface IOperationService
{
    /// <summary>Starts a force merge.</summary>
    ValueTask<ServiceResult<OperationStatus>> StartForceMergeAsync(StartForceMergeRequest request, CancellationToken cancellationToken = default);

    /// <summary>Starts a backup.</summary>
    ValueTask<ServiceResult<OperationStatus>> StartBackupAsync(StartBackupRequest request, CancellationToken cancellationToken = default);

    /// <summary>Starts a restore into a new index.</summary>
    ValueTask<ServiceResult<OperationStatus>> StartRestoreAsync(StartRestoreRequest request, CancellationToken cancellationToken = default);

    /// <summary>Starts a codec migration or its dry run.</summary>
    ValueTask<ServiceResult<OperationStatus>> StartCodecMigrationAsync(StartCodecMigrationRequest request, CancellationToken cancellationToken = default);

    /// <summary>Starts a reindex.</summary>
    ValueTask<ServiceResult<OperationStatus>> StartReindexAsync(StartReindexRequest request, CancellationToken cancellationToken = default);

    /// <summary>Gets one operation.</summary>
    ValueTask<ServiceResult<OperationStatus>> GetOperationAsync(string operationId, CancellationToken cancellationToken = default);

    /// <summary>Lists retained operations, newest first.</summary>
    ValueTask<ServiceResult<IReadOnlyList<OperationStatus>>> ListOperationsAsync(CancellationToken cancellationToken = default);

    /// <summary>Requests cancellation; the operation stops at its next safe point.</summary>
    ValueTask<ServiceResult<OperationStatus>> CancelOperationAsync(string operationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams an operation's state: the current state first, then every change, ending after the terminal state.
    /// Progress reports may be coalesced for a slow reader; state changes are not.
    /// </summary>
    ValueTask<ServiceResult<IAsyncEnumerable<OperationStatus>>> WatchOperationAsync(string operationId, CancellationToken cancellationToken = default);

    /// <summary>Lists the backups in the server's backup root, newest first.</summary>
    ValueTask<ServiceResult<IReadOnlyList<BackupSummary>>> ListBackupsAsync(CancellationToken cancellationToken = default);
}
