using System.Diagnostics;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Ports;
using Rowles.LeanCorpus.Server.Core.Diagnostics.Telemetry;
using Rowles.LeanCorpus.Server.Core.Operations;
using Rowles.LeanCorpus.Server.Core.Runtime;

namespace Rowles.LeanCorpus.Server.Core.Services;

public sealed partial class LocalServerCore
{
    #region Request pipeline

    /// <summary>
    /// Starts a request. The request's span starts here, in a method that is not async, so it stays
    /// <see cref="Activity.Current"/> for the caller and the engine spans the request causes become its children.
    /// Starting it inside the async part would undo that when the part returns.
    /// </summary>
    private ValueTask<OperationStart> BeginAsync(OperationKind operation, string? indexName, string? correlationId, string? idempotencyKey, CancellationToken cancellationToken)
    {
        string requestId = ServerRequestScope.NewRequestId();
        ServerRequestScope.Record(requestId);
        long startedTimestamp = Stopwatch.GetTimestamp();
        RequestCounter.Add(1, new KeyValuePair<string, object?>("operation", Enum.IsDefined(operation) ? operation.ToString() : "other"));
        Activity? activity = StartRequestActivity(requestId, operation, indexName);
        return AuthenticateRequestAsync(requestId, startedTimestamp, activity, operation, indexName, correlationId, idempotencyKey, cancellationToken);
    }

    private async ValueTask<OperationStart> AuthenticateRequestAsync(string requestId, long startedTimestamp, Activity? activity, OperationKind operation, string? indexName, string? correlationId, string? idempotencyKey, CancellationToken cancellationToken)
    {
        bool observesLifecycleOnly = operation is OperationKind.ReadHealth or OperationKind.ReadReadiness;
        if (!observesLifecycleOnly && !TryEnterOperation())
        {
            OperationContext rejected = new(requestId, operation, CallerIdentity.Anonymous, DateTimeOffset.UtcNow, indexName, correlationId, idempotencyKey);
            return new OperationStart(this, rejected, new ApiFailure(ApiFailureCodes.ServerStopping, "The server is stopping and is not accepting new operations."), entered: false, startedTimestamp, activity);
        }

        AuthenticationResult authentication;
        try
        {
            authentication = await _ports.Authentication.AuthenticateAsync(new AuthenticationRequest(null, null), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (!observesLifecycleOnly)
                ExitOperation();
            EndRequestActivity(requestId, activity, exception.GetType().Name);
            throw;
        }
        CallerIdentity caller = authentication.Caller ?? CallerIdentity.Anonymous;
        OperationContext context = new(requestId, operation, caller, DateTimeOffset.UtcNow, indexName, correlationId, idempotencyKey);
        return authentication.FailureReason is { Length: > 0 } reason
            ? new OperationStart(this, context, new ApiFailure(ApiFailureCodes.Unauthenticated, reason), !observesLifecycleOnly, startedTimestamp, activity)
            : new OperationStart(this, context, null, !observesLifecycleOnly, startedTimestamp, activity);
    }

    /// <summary>
    /// Starts the request's span when something listens to the Server's activity source, which is only while telemetry
    /// or a host's own tracing is on. The span carries the operation and index name only. Health probes and telemetry
    /// reads start none: they repeat every few seconds and would push every other span out of the recent traces.
    /// </summary>
    private Activity? StartRequestActivity(string requestId, OperationKind operation, string? indexName)
    {
        if (operation is OperationKind.ReadHealth or OperationKind.ReadReadiness or OperationKind.ReadTelemetry)
            return null;
        Activity? activity = ActivitySource.StartActivity(Diagnostics.ServerActivityNames.For(operation), ActivityKind.Server);
        if (activity is null)
            return null;
        activity.SetTag("operation", operation.ToString());
        if (indexName is not null)
            activity.SetTag(TelemetryTraceBuffer.IndexTag, indexName);
        _requestActivities[requestId] = activity;
        return activity;
    }

    /// <summary>Marks the request's span as failed with <paramref name="code"/>.</summary>
    private void MarkRequestFailed(string requestId, string code)
    {
        if (!_requestActivities.IsEmpty && _requestActivities.TryGetValue(requestId, out Activity? activity))
        {
            activity.SetStatus(ActivityStatusCode.Error);
            activity.SetTag(TelemetryTraceBuffer.ErrorTypeTag, code);
        }
    }

    private void EndRequestActivity(string requestId, Activity? activity, string? failureCode)
    {
        if (activity is null)
            return;
        _requestActivities.TryRemove(requestId, out _);
        if (failureCode is not null)
        {
            activity.SetStatus(ActivityStatusCode.Error);
            activity.SetTag(TelemetryTraceBuffer.ErrorTypeTag, failureCode);
        }
        else if (activity.Status == ActivityStatusCode.Unset)
        {
            activity.SetStatus(ActivityStatusCode.Ok);
        }
        activity.Stop();
    }

    private bool TryEnterOperation()
    {
        lock (_operationLock)
        {
            if (_draining != 0)
                return false;
            if (_activeOperations++ == 0)
                _operationsDrained.Reset();
            return true;
        }
    }

    private void ExitOperation()
    {
        lock (_operationLock)
        {
            if (--_activeOperations == 0)
                _operationsDrained.Set();
        }
    }

    private async ValueTask<ApiFailure?> AuthoriseAsync(OperationContext context, EndpointAccess access, CancellationToken cancellationToken)
    {
        AuthorisationDecision decision = await _ports.Authorisation.AuthoriseAsync(new OperationPermission(context, access), cancellationToken).ConfigureAwait(false);
        if (decision.IsAllowed)
            return null;
        ApiFailure failure = context.Caller.IsAuthenticated
            ? new ApiFailure(ApiFailureCodes.Forbidden, "The caller is not authorised to perform this operation.")
            : new ApiFailure(ApiFailureCodes.Unauthenticated, "Authentication is required for this operation.");
        // Denials are always audited so that probing and privilege errors are visible to administrators.
        await PublishAuditAsync(context, false, failure.Code, cancellationToken).ConfigureAwait(false);
        return failure;
    }

    private async ValueTask<bool> CanReadIndexMetadataAsync(OperationContext context, CancellationToken cancellationToken)
    {
        OperationContext metadata = context with { Operation = OperationKind.ReadIndexMetadata };
        AuthorisationDecision decision = await _ports.Authorisation.AuthoriseAsync(new OperationPermission(metadata, EndpointAccess.Public), cancellationToken).ConfigureAwait(false);
        return decision.IsAllowed;
    }

    private async ValueTask<ApiFailure?> RequireLocalFeatureAsync(CancellationToken cancellationToken)
    {
        EntitlementDecision entitlement = await _ports.Entitlements.EvaluateAsync(ServerFeature.LocalServer, cancellationToken).ConfigureAwait(false);
        return entitlement.IsAllowed ? null : new ApiFailure(ApiFailureCodes.FeatureUnavailable, entitlement.Reason ?? "The local server feature is unavailable.");
    }

    private async ValueTask PublishAuditAsync(OperationContext context, bool success, string? failureCode, CancellationToken cancellationToken) =>
        await _ports.Audit.PublishAsync(new AuditEvent(context, success, failureCode), cancellationToken).ConfigureAwait(false);

    internal OperationRegistry OperationsForTesting => _operations;

    internal LocalIndexRegistry RegistryForTesting => _registry;

    private static ResponseMetadata Metadata(OperationContext context) => new(context.RequestId, ServerApiVersions.V1, DateTimeOffset.UtcNow);

    private ServiceResult<T> Success<T>(OperationContext context, T value) => ServiceResult<T>.Success(Metadata(context), value);

    private ServiceResult<T> Failure<T>(OperationContext context, ApiFailure failure)
    {
        MarkRequestFailed(context.RequestId, failure.Code);
        return ServiceResult<T>.Failed(Metadata(context), failure);
    }

    /// <summary>Audits and answers a request the storage failed, and reports the cause for the server log.</summary>
    private async ValueTask<ServiceResult<T>> StorageFailedAsync<T>(OperationContext context, Exception exception, CancellationToken cancellationToken)
    {
        ReportFault(new Diagnostics.ServerFault(context.RequestId, null, context.Operation, exception));
        await PublishAuditAsync(context, false, StorageError, cancellationToken).ConfigureAwait(false);
        return Failure<T>(context, Diagnostics.StorageFailure.From(exception));
    }

    private sealed class OperationStart(LocalServerCore owner, OperationContext context, ApiFailure? failure, bool entered, long startedTimestamp, Activity? activity) : IDisposable
    {
        private int _disposed;

        internal OperationContext Context { get; } = context;

        internal ApiFailure? Failure { get; } = failure;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            RequestDuration.Record(Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds, new KeyValuePair<string, object?>("operation", Enum.IsDefined(Context.Operation) ? Context.Operation.ToString() : "other"));
            owner.EndRequestActivity(Context.RequestId, activity, Failure?.Code);
            if (entered)
                owner.ExitOperation();
        }
    }

    #endregion
}
