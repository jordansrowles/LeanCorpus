using System.Globalization;
using Google.Protobuf;
using Grpc.Core;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations;
using OperationStatus = Rowles.LeanCorpus.Server.Abstractions.Contracts.Operations.OperationStatus;
using V1 = Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Grpc;

/// <summary>Maps between the typed version-one protobuf contract and the transport-neutral Abstractions contracts.</summary>
internal static partial class GrpcContractMapper
{
    internal const string FailureCodeTrailer = "leancorpus-failure-code";
    internal const string RetryableTrailer = "leancorpus-retryable";
    internal const string RequestIdTrailer = "leancorpus-request-id";

    #region Failures

    /// <summary>Returns the value of a successful result, or throws the failure as a gRPC status with trailers.</summary>
    internal static T Unwrap<T>(ServiceResult<T> result)
    {
        if (result.Failure is { } failure)
            throw ToRpcException(failure, result.Metadata.RequestId);
        return result.Value!;
    }

    internal static RpcException ToRpcException(ApiFailure failure, string? requestId)
    {
        Metadata trailers = new()
        {
            { FailureCodeTrailer, failure.Code },
            { RetryableTrailer, failure.Retryable ? "true" : "false" },
        };
        if (!string.IsNullOrEmpty(requestId))
            trailers.Add(RequestIdTrailer, requestId);
        return new RpcException(new Status(StatusFor(failure.Code), failure.Message), trailers);
    }

    /// <summary>Maps contract failure codes to gRPC status codes, mirroring the REST status mapping.</summary>
    internal static StatusCode StatusFor(string code) => code switch
    {
        "index_not_found" or "document_not_found" or "search_session_not_found" or "operation_not_found" or "backup_not_found" or "alias_not_found" => StatusCode.NotFound,
        "index_exists" or "backup_exists" => StatusCode.AlreadyExists,
        "schema_incompatible" or "alias_conflict" => StatusCode.FailedPrecondition,
        "idempotency_conflict" or "scan_expired" or "write_conflict" => StatusCode.Aborted,
        "unauthenticated" => StatusCode.Unauthenticated,
        "forbidden" or "inspection_denied" or "feature_unavailable" or "telemetry_not_allowed" => StatusCode.PermissionDenied,
        "route_unavailable" or "consistency_unavailable" or "consistency_wait_cancelled" or "server_stopping" or "inspection_unavailable" or "operation_store_unavailable" => StatusCode.Unavailable,
        "consistency_wait_timeout" => StatusCode.DeadlineExceeded,
        "document_too_large" or "scan_limit_reached" or "search_session_limit_reached" or "operation_queue_full" => StatusCode.ResourceExhausted,
        "confirmation_required" or "write_token_required" => StatusCode.FailedPrecondition,
        "unsupported_query" or "unsupported_search" or "unsupported_facet" or "explain_not_supported"
            or "inspection_not_supported" or "durability_not_supported" or "scan_not_supported" => StatusCode.Unimplemented,
        _ when code.StartsWith("invalid_", StringComparison.Ordinal) => StatusCode.InvalidArgument,
        "unknown_field" or "multi_value_not_allowed" or "schema_validation" or "query_too_complex" or "aggregation_too_large" or "inspection_window_exceeded" or "delete_by_query_too_large" => StatusCode.InvalidArgument,
        _ => StatusCode.Internal,
    };

    internal static RpcException InvalidArgument(string message) =>
        ToRpcException(new ApiFailure("invalid_request", message), null);

    internal static V1.ContractFailure? ToGrpc(ApiFailure? failure)
    {
        if (failure is null)
            return null;
        V1.ContractFailure mapped = new() { Code = failure.Code, Message = failure.Message, Retryable = failure.Retryable };
        if (failure.Details is not null)
        {
            foreach ((string key, string value) in failure.Details)
                mapped.Details[key] = value;
        }
        return mapped;
    }

    #region Operations

    internal static V1.OperationStatus ToGrpc(OperationStatus status)
    {
        V1.OperationStatus mapped = new()
        {
            OperationId = status.OperationId,
            Type = (V1.OperationType)(int)status.Type,
            Target = status.Target,
            Actor = status.Actor,
            State = (V1.OperationState)(int)status.State,
            CreatedUtc = status.CreatedUtc.ToString("O", CultureInfo.InvariantCulture),
            ResultJson = status.Result is { } result ? ByteString.CopyFromUtf8(result.GetRawText()) : ByteString.Empty,
            Failure = ToGrpc(status.Failure),
        };
        if (status.StartedUtc is { } started)
            mapped.StartedUtc = started.ToString("O", CultureInfo.InvariantCulture);
        if (status.CompletedUtc is { } completed)
            mapped.CompletedUtc = completed.ToString("O", CultureInfo.InvariantCulture);
        if (status.Progress is { } progress)
        {
            mapped.Progress = new V1.OperationProgress { Completed = progress.Completed };
            if (progress.Total is { } total)
                mapped.Progress.Total = total;
            if (progress.Stage is { } stage)
                mapped.Progress.Stage = stage;
        }
        return mapped;
    }

    internal static V1.BackupSummary ToGrpc(BackupSummary backup)
    {
        V1.BackupSummary mapped = new()
        {
            Name = backup.Name,
            IndexName = backup.IndexName,
            CommitGeneration = backup.CommitGeneration,
            CreatedUtc = backup.CreatedUtc.ToString("O", CultureInfo.InvariantCulture),
            FileCount = backup.FileCount,
        };
        if (backup.ParentBackupName is { } parent)
            mapped.ParentBackupName = parent;
        return mapped;
    }

    #endregion

    internal static V1.ResponseMetadata ToGrpc(ResponseMetadata metadata) => new()
    {
        RequestId = metadata.RequestId,
        ApiVersion = metadata.ApiVersion,
        GeneratedUtc = metadata.GeneratedUtc.ToString("O", CultureInfo.InvariantCulture),
    };

    #endregion
}
