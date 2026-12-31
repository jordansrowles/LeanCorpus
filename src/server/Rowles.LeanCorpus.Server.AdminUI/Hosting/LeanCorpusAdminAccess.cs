using System.Collections.Frozen;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Ports;
using Rowles.LeanCorpus.Server.Abstractions.Services;

namespace Rowles.LeanCorpus.Server.AdminUI.Hosting;

/// <summary>
/// Authorises and runs each Admin UI action for the signed-in user of the current circuit.
/// </summary>
/// <remarks>
/// <para>
/// Interactive components act on a long-lived connection, not on an HTTP request, so the request-based checks that
/// protect REST and gRPC do not see them. Before every action this service reads the circuit's principal, asks any
/// registered <see cref="ILeanCorpusAdminCallerValidator"/> whether it is still current, checks the host policy for
/// the action, and then runs the service call with the verified caller in <see cref="InvocationCallerScope"/>, so
/// the Server's own authorisation and audit see who is acting.
/// </para>
/// <para>Scoped to the circuit. It never caches a principal between actions.</para>
/// </remarks>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "BL0013", Justification = "The state is read afresh for every action and never kept, so there is nothing to go stale.")]
public sealed class LeanCorpusAdminAccess(
    AuthenticationStateProvider authentication,
    IAuthorizationService authorisation,
    LeanCorpusAdminUIOptions options,
    IEnumerable<ILeanCorpusAdminCallerValidator> validators,
    ILogger<LeanCorpusAdminAccess> logger,
    IHttpContextAccessor? httpContextAccessor = null,
    IServiceFeatures? features = null)
{
    // What the services cannot do never changes while the host runs.
    private readonly FrozenSet<OperationKind>? _unsupported = features is null
        ? null
        : Enum.GetValues<OperationKind>().Where(operation => !features.Supports(operation)).ToFrozenSet();

    private readonly ILeanCorpusAdminCallerValidator[] _validators = validators.ToArray();

    /// <summary>Returns what the current user may do, to decide which actions to show.</summary>
    public async Task<AdminAccess> GetAccessAsync(CancellationToken cancellationToken = default)
    {
        ClaimsPrincipal principal = (await authentication.GetAuthenticationStateAsync().ConfigureAwait(false)).User;
        if (principal.Identity?.IsAuthenticated != true)
            return AdminAccess.None;
        cancellationToken.ThrowIfCancellationRequested();
        return new AdminAccess(
            principal.Identity.Name,
            await MeetsAsync(principal, options.ViewPolicy).ConfigureAwait(false),
            await MeetsAsync(principal, options.OperatePolicy).ConfigureAwait(false),
            await MeetsAsync(principal, options.AdministerPolicy).ConfigureAwait(false),
            _unsupported);
    }

    /// <summary>Checks that the current user may take an action that needs the permission.</summary>
    public async ValueTask<AdminInvocation> AuthoriseAsync(AdminPermission permission, CancellationToken cancellationToken = default)
    {
        string correlationId = Guid.NewGuid().ToString("N");
        ClaimsPrincipal principal = (await authentication.GetAuthenticationStateAsync().ConfigureAwait(false)).User;
        if (principal.Identity?.IsAuthenticated != true)
            return AdminInvocation.Refused(new ApiFailure(ApiFailureCodes.Unauthenticated, "Sign in to continue."), correlationId);

        foreach (ILeanCorpusAdminCallerValidator validator in _validators)
        {
            if (!await validator.IsCurrentAsync(principal, cancellationToken).ConfigureAwait(false))
                return AdminInvocation.Refused(new ApiFailure(ApiFailureCodes.SessionExpired, "Your sign-in is no longer valid. Sign in again to continue."), correlationId);
        }

        string policy = permission switch
        {
            AdminPermission.View => options.ViewPolicy,
            AdminPermission.Operate => options.OperatePolicy,
            _ => options.AdministerPolicy,
        };
        if (!await MeetsAsync(principal, policy).ConfigureAwait(false))
            return AdminInvocation.Refused(new ApiFailure(ApiFailureCodes.Forbidden, "You do not have permission to do this."), correlationId);

        CallerIdentity caller = new(
            principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub") ?? principal.Identity.Name ?? "authenticated",
            principal.Identity.AuthenticationType,
            principal.FindAll(ClaimTypes.Role).Select(static claim => claim.Value).Distinct(StringComparer.Ordinal).ToArray(),
            true);
        string? remoteAddress = httpContextAccessor?.HttpContext?.Connection.RemoteIpAddress?.ToString();
        return AdminInvocation.Allowed(new InvocationCaller(caller, options.AuditTransport, correlationId, remoteAddress));
    }

    /// <summary>Authorises the action, then runs the service call as the verified caller.</summary>
    /// <remarks>
    /// A refusal or an unexpected exception is returned as a failed result carrying the correlation identifier, so the
    /// view can show it with the user's input intact. Cancellation is not converted.
    /// </remarks>
    public async ValueTask<ServiceResult<T>> RunAsync<T>(
        AdminPermission permission,
        Func<CancellationToken, ValueTask<ServiceResult<T>>> action,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        AdminInvocation invocation = await AuthoriseAsync(permission, cancellationToken).ConfigureAwait(false);
        if (!invocation.IsAllowed)
            return invocation.AsFailure<T>();
        try
        {
            using IDisposable scope = invocation.Enter();
            return await action(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Admin UI action {CorrelationId} failed.", invocation.CorrelationId);
            return ServiceResult<T>.Failed(
                new ResponseMetadata(invocation.CorrelationId, ServerApiVersions.V1, DateTimeOffset.UtcNow),
                new ApiFailure(ApiFailureCodes.InternalError, "The action failed unexpectedly. The server log has the details."));
        }
    }

    private async Task<bool> MeetsAsync(ClaimsPrincipal principal, string policy) =>
        (await authorisation.AuthorizeAsync(principal, policy).ConfigureAwait(false)).Succeeded;
}
