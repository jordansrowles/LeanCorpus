using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Services;
using V1 = Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Grpc.Services;

/// <summary>Implements index lifecycle and maintenance.</summary>
public sealed class LeanCorpusIndexGrpcService(IIndexService indices, IIndexMaintenanceService maintenance) : V1.IndexService.IndexServiceBase
{
    /// <inheritdoc />
    public override async Task<V1.ListIndexesResponse> ListIndexes(Empty request, ServerCallContext context)
    {
        ServiceResult<IReadOnlyList<IndexSummary>> result = await indices.ListAsync(context.CancellationToken).ConfigureAwait(false);
        V1.ListIndexesResponse response = new() { Metadata = GrpcContractMapper.ToGrpc(result.Metadata) };
        response.Indices.AddRange(GrpcContractMapper.Unwrap(result).Select(GrpcContractMapper.ToGrpc));
        return response;
    }

    /// <inheritdoc />
    public override async Task<V1.IndexMutationResponse> CreateIndex(V1.CreateIndexRequest request, ServerCallContext context)
    {
        CreateIndexRequest contract = new(
            request.IndexName,
            GrpcContractMapper.ToContract(request.Schema)!,
            new IndexTopologySettings(request.ShardCount == 0 ? 1 : request.ShardCount, request.ReplicaCount),
            GrpcContractMapper.ToContract(request.Settings));
        ServiceResult<IndexSummary> result = await indices.CreateAsync(contract, context.CancellationToken).ConfigureAwait(false);
        return new V1.IndexMutationResponse { Metadata = GrpcContractMapper.ToGrpc(result.Metadata), Index = GrpcContractMapper.ToGrpc(GrpcContractMapper.Unwrap(result)) };
    }

    /// <inheritdoc />
    public override async Task<V1.DeleteIndexResponse> DeleteIndex(V1.DeleteIndexRequest request, ServerCallContext context)
    {
        ServiceResult<bool> result = await indices.DeleteAsync(new DeleteIndexRequest(request.IndexName, request.ConfirmationToken), context.CancellationToken).ConfigureAwait(false);
        return new V1.DeleteIndexResponse { Metadata = GrpcContractMapper.ToGrpc(result.Metadata), Deleted = GrpcContractMapper.Unwrap(result) };
    }

    /// <inheritdoc />
    public override async Task<V1.IndexMutationResponse> UpdateSettings(V1.UpdateSettingsRequest request, ServerCallContext context)
    {
        UpdateIndexSettingsRequest contract = new(request.IndexName, GrpcContractMapper.ToContract(request.Settings), request.ConfirmationToken);
        ServiceResult<IndexSummary> result = await indices.UpdateSettingsAsync(contract, context.CancellationToken).ConfigureAwait(false);
        return new V1.IndexMutationResponse { Metadata = GrpcContractMapper.ToGrpc(result.Metadata), Index = GrpcContractMapper.ToGrpc(GrpcContractMapper.Unwrap(result)) };
    }

    /// <inheritdoc />
    public override async Task<V1.IndexSchemaResponse> GetSchema(V1.IndexRequest request, ServerCallContext context)
    {
        ServiceResult<IndexSchemaResponse> result = await indices.GetSchemaAsync(request.IndexName, context.CancellationToken).ConfigureAwait(false);
        IndexSchemaResponse value = GrpcContractMapper.Unwrap(result);
        return new V1.IndexSchemaResponse
        {
            Metadata = GrpcContractMapper.ToGrpc(result.Metadata),
            IndexName = value.IndexName,
            Schema = GrpcContractMapper.ToGrpc(value.Schema),
            SchemaHash = value.SchemaHash,
            Settings = GrpcContractMapper.ToGrpc(value.Settings),
            Capabilities = { (value.Capabilities ?? new Dictionary<string, IndexFieldCapabilities>()).ToDictionary(pair => pair.Key, pair => GrpcContractMapper.ToGrpc(pair.Value)) },
        };
    }

    /// <inheritdoc />
    public override async Task<V1.SchemaCompatibilityResponse> CheckSchema(V1.UpdateSchemaRequest request, ServerCallContext context)
    {
        ServiceResult<SchemaCompatibilityResponse> result = await indices.CheckSchemaAsync(ToContract(request), context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }

    /// <inheritdoc />
    public override async Task<V1.SchemaCompatibilityResponse> UpdateSchema(V1.UpdateSchemaRequest request, ServerCallContext context)
    {
        ServiceResult<SchemaCompatibilityResponse> result = await indices.UpdateSchemaAsync(ToContract(request), context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }

    /// <inheritdoc />
    public override async Task<V1.ServerCapabilitiesResponse> GetCapabilities(Empty request, ServerCallContext context)
    {
        ServiceResult<ServerCapabilities> result = await indices.GetCapabilitiesAsync(context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }

    /// <inheritdoc />
    public override async Task<V1.AliasesResponse> ListAliases(Empty request, ServerCallContext context) =>
        ToGrpc(await indices.ListAliasesAsync(context.CancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public override async Task<V1.AliasesResponse> UpdateAliases(V1.UpdateAliasesRequest request, ServerCallContext context)
    {
        AliasAction[] actions = request.Actions
            .Select(action => new AliasAction(action.Kind switch
            {
                V1.AliasActionKind.AliasActionAdd => AliasActionKind.Add,
                V1.AliasActionKind.AliasActionRemove => AliasActionKind.Remove,
                _ => throw GrpcContractMapper.InvalidArgument($"'{action.Kind}' is not an alias action."),
            }, action.Alias, action.IndexName))
            .ToArray();
        return ToGrpc(await indices.UpdateAliasesAsync(new UpdateAliasesRequest(actions), context.CancellationToken).ConfigureAwait(false));
    }

    private static V1.AliasesResponse ToGrpc(ServiceResult<AliasesResponse> result)
    {
        V1.AliasesResponse response = new() { Metadata = GrpcContractMapper.ToGrpc(result.Metadata) };
        response.Aliases.AddRange(GrpcContractMapper.Unwrap(result).Aliases.Select(alias => new V1.IndexAlias { Alias = alias.Alias, IndexName = alias.IndexName }));
        return response;
    }

    /// <inheritdoc />
    public override async Task<V1.AnalyseResponse> Analyse(V1.AnalyseRequest request, ServerCallContext context)
    {
        ServiceResult<AnalyseResponse> result = await indices.AnalyseAsync(request.HasIndexName ? request.IndexName : null, GrpcContractMapper.ToContract(request), context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }

    private static UpdateIndexSchemaRequest ToContract(V1.UpdateSchemaRequest request) =>
        new(request.IndexName, GrpcContractMapper.ToContract(request.Schema)!, request.HasConfirmationToken ? request.ConfirmationToken : null);

    /// <inheritdoc />
    public override async Task<V1.IndexStatisticsResponse> GetStatistics(V1.IndexRequest request, ServerCallContext context)
    {
        ServiceResult<IndexStatisticsResponse> result = await indices.GetStatisticsAsync(request.IndexName, context.CancellationToken).ConfigureAwait(false);
        IndexStatisticsResponse value = GrpcContractMapper.Unwrap(result);
        return new V1.IndexStatisticsResponse
        {
            Metadata = GrpcContractMapper.ToGrpc(result.Metadata),
            IndexName = value.IndexName,
            SchemaHash = value.SchemaHash,
            DocumentCount = value.DocumentCount,
            DeletedDocumentCount = value.DeletedDocumentCount,
            StorageBytes = value.StorageBytes,
            SegmentCount = value.SegmentCount,
            CommitGeneration = value.CommitGeneration,
        };
    }

    /// <inheritdoc />
    public override async Task<V1.RefreshIndexResponse> RefreshIndex(V1.IndexRequest request, ServerCallContext context)
    {
        ServiceResult<RefreshIndexResponse> result = await indices.RefreshAsync(new RefreshIndexRequest(request.IndexName), context.CancellationToken).ConfigureAwait(false);
        RefreshIndexResponse value = GrpcContractMapper.Unwrap(result);
        return new V1.RefreshIndexResponse { Metadata = GrpcContractMapper.ToGrpc(result.Metadata), IndexName = value.IndexName, CommitGeneration = value.CommitGeneration };
    }

    /// <inheritdoc />
    public override async Task<V1.MaintenanceResponse> CommitIndex(V1.IndexRequest request, ServerCallContext context)
    {
        ServiceResult<IndexMaintenanceResponse> result = await maintenance.CommitAsync(request.IndexName, context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }

    /// <inheritdoc />
    public override async Task<V1.MaintenanceResponse> ForceMerge(V1.ForceMergeRequest request, ServerCallContext context)
    {
        ServiceResult<IndexMaintenanceResponse> result = await maintenance.ForceMergeAsync(request.IndexName, request.MaxSegments == 0 ? 1 : request.MaxSegments, context.CancellationToken).ConfigureAwait(false);
        return GrpcContractMapper.ToGrpc(result.Metadata, GrpcContractMapper.Unwrap(result));
    }
}
