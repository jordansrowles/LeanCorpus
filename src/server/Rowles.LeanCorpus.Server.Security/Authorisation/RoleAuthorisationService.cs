using Rowles.LeanCorpus.Server.Abstractions.Ports;

namespace Rowles.LeanCorpus.Server.Security.Authorisation;

/// <summary>Authorises operations against the fixed Viewer, Operator and Administrator roles.</summary>
/// <remarks>The same decision applies to gRPC, REST and Studio pages because all three call the server core.</remarks>
public sealed class RoleAuthorisationService : IAuthorisationService
{
    /// <inheritdoc />
    public ValueTask<AuthorisationDecision> AuthoriseAsync(OperationPermission permission, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(permission);
        int required = LeanCorpusRoles.RequiredRank(permission.Context.Operation);
        if (required == 0)
            return ValueTask.FromResult(new AuthorisationDecision(true));
        if (!permission.Context.Caller.IsAuthenticated)
            return ValueTask.FromResult(new AuthorisationDecision(false, "Authentication is required."));
        int held = LeanCorpusRoles.HighestRank(permission.Context.Caller.Roles);
        return ValueTask.FromResult(held >= required
            ? new AuthorisationDecision(true)
            : new AuthorisationDecision(false, "The caller's role does not permit this operation."));
    }
}
