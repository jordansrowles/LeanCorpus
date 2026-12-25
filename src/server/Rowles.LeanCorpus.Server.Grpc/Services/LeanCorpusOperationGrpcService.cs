using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using V1 = Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Grpc.Services;

/// <summary>Starts, follows and cancels long-running operations.</summary>
public sealed class LeanCorpusOperationGrpcService(IOperationService operations) : V1.OperationService.OperationServiceBase
{
    /// <inheritdoc />
    public override async Task<V1.OperationResponse> StartForceMerge(V1.StartForceMergeRequest request, ServerCallContext context) =>
        Respond(await operations.StartForceMergeAsync(new StartForceMergeRequest(request.IndexName, request.MaxSegments == 0 ? 1 : request.MaxSegments), context.CancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public override async Task<V1.OperationResponse> StartBackup(V1.StartBackupRequest request, ServerCallContext context) =>
        Respond(await operations.StartBackupAsync(new StartBackupRequest(request.IndexName, request.BackupName, request.HasParentBackupName ? request.ParentBackupName : null), context.CancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public override async Task<V1.OperationResponse> StartRestore(V1.StartRestoreRequest request, ServerCallContext context) =>
        Respond(await operations.StartRestoreAsync(new StartRestoreRequest(request.BackupName, request.IndexName), context.CancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public override async Task<V1.OperationResponse> StartCodecMigration(V1.StartCodecMigrationRequest request, ServerCallContext context) =>
        Respond(await operations.StartCodecMigrationAsync(new StartCodecMigrationRequest(request.IndexName, DryRun: !request.Execute), context.CancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public override async Task<V1.OperationResponse> StartReindex(V1.StartReindexRequest request, ServerCallContext context)
    {
        StartReindexRequest contract = new(
            request.SourceIndex,
            request.DestinationIndex,
            request.Query is null ? null : GrpcContractMapper.ToContract(request.Query),
            request.BatchSize == 0 ? 500 : request.BatchSize,
            request.HasSwapAlias ? request.SwapAlias : null);
        return Respond(await operations.StartReindexAsync(contract, context.CancellationToken).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public override async Task<V1.OperationResponse> GetOperation(V1.OperationRequest request, ServerCallContext context) =>
        Respond(await operations.GetOperationAsync(request.OperationId, context.CancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public override async Task<V1.ListOperationsResponse> ListOperations(Empty request, ServerCallContext context)
    {
        ServiceResult<IReadOnlyList<OperationStatus>> result = await operations.ListOperationsAsync(context.CancellationToken).ConfigureAwait(false);
        V1.ListOperationsResponse response = new() { Metadata = GrpcContractMapper.ToGrpc(result.Metadata) };
        response.Operations.AddRange(GrpcContractMapper.Unwrap(result).Select(GrpcContractMapper.ToGrpc));
        return response;
    }

    /// <inheritdoc />
    public override async Task<V1.OperationResponse> CancelOperation(V1.OperationRequest request, ServerCallContext context) =>
        Respond(await operations.CancelOperationAsync(request.OperationId, context.CancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public override async Task Watch(V1.OperationRequest request, IServerStreamWriter<V1.OperationStatus> responseStream, ServerCallContext context)
    {
        ServiceResult<IAsyncEnumerable<OperationStatus>> result = await operations.WatchOperationAsync(request.OperationId, context.CancellationToken).ConfigureAwait(false);
        // Each write is awaited, so a slow reader is throttled by flow control while progress reports coalesce.
        await foreach (OperationStatus status in GrpcContractMapper.Unwrap(result).WithCancellation(context.CancellationToken).ConfigureAwait(false))
            await responseStream.WriteAsync(GrpcContractMapper.ToGrpc(status), context.CancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async Task<V1.ListBackupsResponse> ListBackups(Empty request, ServerCallContext context)
    {
        ServiceResult<IReadOnlyList<BackupSummary>> result = await operations.ListBackupsAsync(context.CancellationToken).ConfigureAwait(false);
        V1.ListBackupsResponse response = new() { Metadata = GrpcContractMapper.ToGrpc(result.Metadata) };
        response.Backups.AddRange(GrpcContractMapper.Unwrap(result).Select(GrpcContractMapper.ToGrpc));
        return response;
    }

    private static V1.OperationResponse Respond(ServiceResult<OperationStatus> result) =>
        new() { Metadata = GrpcContractMapper.ToGrpc(result.Metadata), Operation = GrpcContractMapper.ToGrpc(GrpcContractMapper.Unwrap(result)) };
}
