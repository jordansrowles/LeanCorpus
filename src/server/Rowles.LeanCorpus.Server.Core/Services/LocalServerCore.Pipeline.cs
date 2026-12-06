using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Ports;
using Rowles.LeanCorpus.Server.Core.Operations;
using Rowles.LeanCorpus.Server.Core.Runtime;

namespace Rowles.LeanCorpus.Server.Core.Services;

public sealed partial class LocalServerCore
{
    #region Request pipeline

    private async ValueTask<OperationStart> BeginAsync(OperationKind operation, string? indexName, string? correlationId, string? idempotencyKey, CancellationToken cancellationToken)
    {
        string requestId = Guid.NewGuid().ToString("N");
        RequestCounter.Add(1, new KeyValuePair<string, object?>("operation", operation.ToString()));
        bool observesLifecycleOnly = operation is OperationKind.ReadHealth or OperationKind.ReadReadiness;
        if (!observesLifecycleOnly && !TryEnterOperation())
        {
            OperationContext rejected = new(requestId, operation, CallerIdentity.Anonymous, DateTimeOffset.UtcNow, indexName, correlationId, idempotencyKey);
            return new OperationStart(this, rejected, new ApiFailure("server_stopping", "The server is stopping and is not accepting new operations."), entered: false);
        }

        AuthenticationResult authentication;
        try
        {
            authentication = await _ports.Authentication.AuthenticateAsync(new AuthenticationRequest(null, null), cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            if (!observesLifecycleOnly)
                ExitOperation();
            throw;
        }
        CallerIdentity caller = authentication.Caller ?? CallerIdentity.Anonymous;
        OperationContext context = new(requestId, operation, caller, DateTimeOffset.UtcNow, indexName, correlationId, idempotencyKey);
        return authentication.FailureReason is { Length: > 0 } reason
            ? new OperationStart(this, context, new ApiFailure("unauthenticated", reason), !observesLifecycleOnly)
            : new OperationStart(this, context, null, !observesLifecycleOnly);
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
            ? new ApiFailure("forbidden", "The caller is not authorised to perform this operation.")
            : new ApiFailure("unauthenticated", "Authentication is required for this operation.");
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

    private async ValueTask<ApiFailure?> RequireLocalFeatureAsync(OperationContext context, CancellationToken cancellationToken)
    {
        EntitlementDecision entitlement = await _ports.Entitlements.EvaluateAsync(ServerFeature.LocalServer, cancellationToken).ConfigureAwait(false);
        return entitlement.IsAllowed ? null : new ApiFailure("feature_unavailable", entitlement.Reason ?? "The local server feature is unavailable.");
    }

    private async ValueTask PublishAuditAsync(OperationContext context, bool success, string? failureCode, CancellationToken cancellationToken) =>
        await _ports.Audit.PublishAsync(new AuditEvent(context, success, failureCode), cancellationToken).ConfigureAwait(false);

    internal OperationRegistry OperationsForTesting => _operations;

    internal LocalIndexRegistry RegistryForTesting => _registry;

    private ResponseMetadata Metadata(OperationContext context) => new(context.RequestId, ServerApiVersions.V1, DateTimeOffset.UtcNow);

    private ServiceResult<T> Success<T>(OperationContext context, T value) => ServiceResult<T>.Success(Metadata(context), value);

    private ServiceResult<T> Failure<T>(OperationContext context, ApiFailure failure) => ServiceResult<T>.Failed(Metadata(context), failure);

    private sealed class OperationStart(LocalServerCore owner, OperationContext context, ApiFailure? failure, bool entered) : IDisposable
    {
        private int _disposed;

        internal OperationContext Context { get; } = context;

        internal ApiFailure? Failure { get; } = failure;

        public void Dispose()
        {
            if (entered && Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.ExitOperation();
        }
    }

    #endregion
}
