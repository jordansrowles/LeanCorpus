using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Rowles.LeanCorpus.AdminUI;
using Rowles.LeanCorpus.Server.Security.DependencyInjection;

namespace Rowles.LeanCorpus.Studio;

/// <summary>Registers and maps the Community Studio.</summary>
public static class LeanCorpusStudioServiceCollectionExtensions
{
    /// <summary>Root path of the Studio pages.</summary>
    public const string BasePath = "/studio";

    /// <summary>
    /// Registers the Studio Razor Pages and the Admin UI under <c>/studio/indices</c>, mapped onto the Server's
    /// Viewer, Operator and Administrator policies. Requires <c>AddLeanCorpusServerSecurity</c>.
    /// </summary>
    public static IServiceCollection AddLeanCorpusStudio(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddLeanCorpusAdminUI(options =>
        {
            options.PathPrefix = "studio/indices";
            options.ViewPolicy = LeanCorpusSecurityServiceCollectionExtensions.ViewerPolicy;
            options.OperatePolicy = LeanCorpusSecurityServiceCollectionExtensions.OperatorPolicy;
            options.AdministerPolicy = LeanCorpusSecurityServiceCollectionExtensions.AdministratorPolicy;
            options.Layout = "/Pages/Studio/_StudioLayout.cshtml";
            options.Title = "LeanCorpus Studio";
        });
        services.AddRazorPages(pages =>
        {
            pages.Conventions.AuthorizeFolder("/Studio", LeanCorpusSecurityServiceCollectionExtensions.ViewerPolicy);
            pages.Conventions.AllowAnonymousToPage("/Studio/SignIn");
            pages.Conventions.AllowAnonymousToPage("/Studio/Setup");
            pages.Conventions.AllowAnonymousToPage("/Studio/Denied");
            pages.Conventions.AllowAnonymousToPage("/Studio/SignOut");
            pages.Conventions.AuthorizePage("/Studio/Users", LeanCorpusSecurityServiceCollectionExtensions.AdministratorPolicy);
            pages.Conventions.AuthorizePage("/Studio/ApiKeys", LeanCorpusSecurityServiceCollectionExtensions.AdministratorPolicy);
            pages.Conventions.AuthorizePage("/Studio/Audit", LeanCorpusSecurityServiceCollectionExtensions.AdministratorPolicy);
            StudioSecurityHeadersFilter headers = new();
            pages.Conventions.AddFolderApplicationModelConvention("/Studio", model => model.Filters.Add(headers));
            pages.Conventions.AddAreaFolderApplicationModelConvention("LeanCorpusAdmin", "/", model => model.Filters.Add(headers));
        }).AddLeanCorpusApplicationPart(typeof(LeanCorpusStudioServiceCollectionExtensions).Assembly);
        return services;
    }

    /// <summary>Maps the Studio and Admin UI pages.</summary>
    public static IEndpointRouteBuilder MapLeanCorpusStudio(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapLeanCorpusAdminUI();
        return endpoints;
    }
}
