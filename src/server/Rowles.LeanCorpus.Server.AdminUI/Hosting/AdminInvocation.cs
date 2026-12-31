using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Ports;

namespace Rowles.LeanCorpus.Server.AdminUI.Hosting;

/// <summary>The outcome of authorising one Admin UI action: either a refusal or a verified caller to act as.</summary>
public sealed class AdminInvocation
{
    private AdminInvocation(InvocationCaller? caller, ApiFailure? failure, string correlationId)
    {
        Caller = caller;
        Failure = failure;
        CorrelationId = correlationId;
    }

    /// <summary>Gets the verified caller, or <see langword="null"/> when the action was refused.</summary>
    public InvocationCaller? Caller { get; }

    /// <summary>Gets why the action was refused, or <see langword="null"/> when it may run.</summary>
    public ApiFailure? Failure { get; }

    /// <summary>Gets the correlation identifier recorded with the action.</summary>
    public string CorrelationId { get; }

    /// <summary>Gets whether the action may run.</summary>
    public bool IsAllowed => Failure is null;

    internal static AdminInvocation Allowed(InvocationCaller caller) => new(caller, null, caller.CorrelationId ?? string.Empty);

    internal static AdminInvocation Refused(ApiFailure failure, string correlationId) => new(null, failure, correlationId);

    /// <summary>
    /// Makes the verified caller current for the calls made before the returned handle is disposed. Enter it in the
    /// method that awaits the service call, never in a helper that returns before the call is made.
    /// </summary>
    /// <exception cref="InvalidOperationException">The action was refused.</exception>
    public IDisposable Enter() => Caller is null
        ? throw new InvalidOperationException("A refused action cannot be entered.")
        : InvocationCallerScope.Begin(Caller);

    /// <summary>Returns the refusal as a failed service result.</summary>
    public ServiceResult<T> AsFailure<T>() => Failure is null
        ? throw new InvalidOperationException("The action was not refused.")
        : ServiceResult<T>.Failed(new ResponseMetadata(CorrelationId, ServerApiVersions.V1, DateTimeOffset.UtcNow), Failure);
}
