using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Rowles.LeanCorpus.AdminUI.Services;

namespace Rowles.LeanCorpus.AdminUI;

/// <summary>Registers and maps the LeanCorpus Admin UI.</summary>
public static class LeanCorpusAdminUIExtensions
{
    internal const string Area = "LeanCorpusAdmin";

    /// <summary>
    /// Adds the Admin UI pages. The host supplies authentication, the authorisation policies named in
    /// <see cref="LeanCorpusAdminUIOptions"/> and the <c>Rowles.LeanCorpus.Server.Abstractions</c> services. Every
    /// action still goes through those services, so the pages can never do more than the signed-in user's own rights.
    /// </summary>
    public static IServiceCollection AddLeanCorpusAdminUI(this IServiceCollection services, Action<LeanCorpusAdminUIOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        LeanCorpusAdminUIOptions options = new();
        configure?.Invoke(options);
        string prefix = options.NormalisedPrefix;
        if (prefix.Length == 0)
            throw new ArgumentException("The Admin UI path prefix must not be empty.", nameof(configure));

        services.TryAddSingleton(options);
        services.TryAddScoped<LeanCorpusAdminQueries>();
        IMvcBuilder mvc = services.AddRazorPages(pages =>
        {
            pages.Conventions.AuthorizeAreaFolder(Area, "/", options.ViewPolicy);
            pages.Conventions.AddAreaFolderRouteModelConvention(Area, "/", model =>
            {
                foreach (SelectorModel selector in model.Selectors)
                {
                    if (selector.AttributeRouteModel?.Template is { } template && template.StartsWith(Area, StringComparison.OrdinalIgnoreCase))
                        selector.AttributeRouteModel.Template = prefix + template[Area.Length..];
                }
            });
        });
        mvc.AddLeanCorpusApplicationPart(typeof(LeanCorpusAdminUIExtensions).Assembly);
        services.AddAuthorization();
        services.PostConfigure<AuthorizationOptions>(authorisation =>
        {
            foreach (string policy in new[] { options.ViewPolicy, options.OperatePolicy, options.AdministerPolicy })
            {
                if (authorisation.GetPolicy(policy) is null)
                    authorisation.AddPolicy(policy, builder => builder.RequireAuthenticatedUser());
            }
        });
        return services;
    }

    /// <summary>
    /// Adds a Razor class library as an application part unless discovery already found it. Hosts whose entry
    /// assembly is not a web project (tests, workers, generic hosts) do not discover referenced Razor libraries.
    /// </summary>
    public static IMvcBuilder AddLeanCorpusApplicationPart(this IMvcBuilder mvc, Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(mvc);
        ArgumentNullException.ThrowIfNull(assembly);
        return mvc.ConfigureApplicationPartManager(manager =>
        {
            string name = assembly.GetName().Name!;
            if (manager.ApplicationParts.Any(part => string.Equals(part.Name, name, StringComparison.Ordinal)))
                return;
            foreach (ApplicationPart part in ApplicationPartFactory.GetApplicationPartFactory(assembly).GetApplicationParts(assembly))
                manager.ApplicationParts.Add(part);
        });
    }

    /// <summary>Maps the Admin UI pages (and any other Razor Pages in the host).</summary>
    public static IEndpointConventionBuilder MapLeanCorpusAdminUI(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints.MapRazorPages();
    }
}
