using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Rowles.LeanCorpus.Server.AdminUI;
using Rowles.LeanCorpus.Server.AdminUI.Hosting;
using Rowles.LeanCorpus.Server.Security.DependencyInjection;
using Rowles.LeanCorpus.Server.Studio.Authentication;
using Rowles.LeanCorpus.Server.Studio.Components;
using Rowles.LeanCorpus.Server.Studio.Components.Shared;
using Rowles.LeanCorpus.Server.Studio.Hosting;

namespace Rowles.LeanCorpus.Server.Studio;

/// <summary>Registers and maps the Community Studio.</summary>
public static class LeanCorpusStudioServiceCollectionExtensions
{
    /// <summary>Root path of the Studio pages.</summary>
    public const string BasePath = "/studio";

    /// <summary>Path of the Admin UI pages within Studio.</summary>
    internal const string IndicesPath = BasePath + "/indices";

    /// <summary>
    /// Registers the Studio components, with interactive server rendering, and the Admin UI under <c>/studio/indices</c>,
    /// mapped onto the Server's Viewer, Operator and Administrator policies. Requires <c>AddLeanCorpusServerSecurity</c>.
    /// </summary>
    public static IServiceCollection AddLeanCorpusStudio(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddRazorComponents().AddInteractiveServerComponents();
        services.AddLeanCorpusAdminUI(options =>
        {
            options.PathPrefix = IndicesPath.TrimStart('/');
            options.ViewPolicy = LeanCorpusSecurityServiceCollectionExtensions.ViewerPolicy;
            options.OperatePolicy = LeanCorpusSecurityServiceCollectionExtensions.OperatorPolicy;
            options.AdministerPolicy = LeanCorpusSecurityServiceCollectionExtensions.AdministratorPolicy;
            options.Title = "LeanCorpus Studio";
            options.AuditTransport = "studio";
        });
        services.AddScoped<StudioCallerValidator>();
        services.AddScoped<ILeanCorpusAdminCallerValidator>(static provider => provider.GetRequiredService<StudioCallerValidator>());
        services.AddScoped<AuthenticationStateProvider, StudioAuthenticationStateProvider>();
        services.AddScoped<SecurityActions>();
        return services;
    }

    /// <summary>
    /// Adds the Studio security headers and antiforgery validation. Call after <c>UseLeanCorpusServerSecurity</c> and
    /// before mapping endpoints.
    /// </summary>
    public static IApplicationBuilder UseLeanCorpusStudio(this IApplicationBuilder application)
    {
        ArgumentNullException.ThrowIfNull(application);
        application.UseMiddleware<StudioSecurityHeaders>();
        application.UseAntiforgery();
        return application;
    }

    /// <summary>Maps the Studio pages and their interactive connection.</summary>
    public static IEndpointRouteBuilder MapLeanCorpusStudio(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        // Studio sends its own policy with frame-ancestors 'none', so the framework's weaker default is not added.
        endpoints.MapRazorComponents<App>().AddInteractiveServerRenderMode(static options => options.ContentSecurityFrameAncestorsPolicy = null);
        return endpoints;
    }
}
