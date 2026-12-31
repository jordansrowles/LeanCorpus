using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Rowles.LeanCorpus.Server.Studio.Authentication;

/// <summary>
/// Re-checks a live Studio connection's user periodically, so an idle page also notices a deleted user or a changed
/// password or role and signs out. Each action is checked again on its own by <see cref="StudioCallerValidator"/>.
/// </summary>
internal sealed class StudioAuthenticationStateProvider(ILoggerFactory loggerFactory, IServiceScopeFactory scopes)
    : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    protected override TimeSpan RevalidationInterval => TimeSpan.FromSeconds(30);

    protected override async Task<bool> ValidateAuthenticationStateAsync(AuthenticationState authenticationState, CancellationToken cancellationToken)
    {
        if (authenticationState.User.Identity?.IsAuthenticated != true)
            return false;
        // The provider outlives a single scope, so the user store is resolved in a new one for each check.
        await using AsyncServiceScope scope = scopes.CreateAsyncScope();
        StudioCallerValidator validator = scope.ServiceProvider.GetRequiredService<StudioCallerValidator>();
        return await validator.IsCurrentAsync(authenticationState.User, cancellationToken).ConfigureAwait(false);
    }
}
