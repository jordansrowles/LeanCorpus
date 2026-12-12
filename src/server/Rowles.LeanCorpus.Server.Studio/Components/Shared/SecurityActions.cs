using Rowles.LeanCorpus.Server.AdminUI.Hosting;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Security.Audit;
using Rowles.LeanCorpus.Server.Security.Models;

namespace Rowles.LeanCorpus.Server.Studio.Components.Shared;

/// <summary>Outcome of a Studio security action: success, a refusal of the caller, or a rejection of the change.</summary>
internal sealed record SecurityOutcome(bool Succeeded, string? Message, ApiFailure? Refusal, string? CorrelationId);

/// <summary>
/// Runs user and API key administration for Studio. Every action re-checks that the caller is still an administrator
/// with a current session, runs inside the caller scope and writes a security audit record.
/// </summary>
internal sealed class SecurityActions(LeanCorpusAdminAccess access, JsonlAuditPublisher audit)
{
    /// <summary>Runs one administrator action and audits its result with the detail <paramref name="detail"/> gives afterwards.</summary>
    internal async Task<SecurityOutcome> RunAsync(Func<Task<SecurityResult>> action, Func<string> detail, CancellationToken cancellationToken = default)
    {
        AdminInvocation invocation = await access.AuthoriseAsync(AdminPermission.Administer, cancellationToken).ConfigureAwait(false);
        if (!invocation.IsAllowed)
            return new SecurityOutcome(false, null, invocation.Failure, invocation.CorrelationId);
        SecurityResult result;
        using (invocation.Enter())
        {
            result = await action().ConfigureAwait(false);
            await audit.PublishSecurityEventAsync(OperationKind.ManageSecurity, invocation.Caller!.Caller, result.Succeeded, result.Succeeded ? null : "rejected", detail(), cancellationToken).ConfigureAwait(false);
        }
        return new SecurityOutcome(result.Succeeded, result.Error, null, invocation.CorrelationId);
    }

    /// <summary>Confirms the caller may read security data, returning the refusal otherwise.</summary>
    internal async Task<ApiFailure?> CheckAsync(CancellationToken cancellationToken = default)
    {
        AdminInvocation invocation = await access.AuthoriseAsync(AdminPermission.Administer, cancellationToken).ConfigureAwait(false);
        return invocation.Failure;
    }

    /// <summary>Gets the caller's user name for records such as an API key's creator.</summary>
    internal async Task<string?> CallerNameAsync(CancellationToken cancellationToken = default) =>
        (await access.GetAccessAsync(cancellationToken).ConfigureAwait(false)).UserName;
}
