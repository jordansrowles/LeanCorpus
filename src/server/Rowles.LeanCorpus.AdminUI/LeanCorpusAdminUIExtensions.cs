using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Rowles.LeanCorpus.AdminUI;

/// <summary>Options for the LeanCorpus Admin UI.</summary>
public sealed class LeanCorpusAdminUIOptions
{
    /// <summary>Default policy that may view indices, schemas, statistics and run searches.</summary>
    public const string DefaultViewPolicy = "LeanCorpusAdmin.View";

    /// <summary>Default policy that may write documents and run refresh, commit and force merge.</summary>
    public const string DefaultOperatePolicy = "LeanCorpusAdmin.Operate";

    /// <summary>Default policy that may create and delete indices.</summary>
    public const string DefaultAdministerPolicy = "LeanCorpusAdmin.Administer";

    /// <summary>URL path prefix for the pages, without leading or trailing slashes. Default <c>leancorpus</c>.</summary>
    public string PathPrefix { get; set; } = "leancorpus";

    /// <summary>Policy required for every page. Defaults to any authenticated user when the host defines none.</summary>
    public string ViewPolicy { get; set; } = DefaultViewPolicy;

    /// <summary>Policy required to write documents and run maintenance. Defaults to any authenticated user when the host defines none.</summary>
    public string OperatePolicy { get; set; } = DefaultOperatePolicy;

    /// <summary>Policy required to create and delete indices. Defaults to any authenticated user when the host defines none.</summary>
    public string AdministerPolicy { get; set; } = DefaultAdministerPolicy;

    /// <summary>
    /// Layout used by the pages. Leave <see langword="null"/> for the built-in layout, or give a view path such as
    /// <c>/Pages/Shared/_Layout.cshtml</c> to render inside the host's own layout.
    /// </summary>
    public string? Layout { get; set; }

    /// <summary>Title shown in the built-in layout's header.</summary>
    public string Title { get; set; } = "LeanCorpus";

    /// <summary>Returns the normalised prefix.</summary>
    internal string NormalisedPrefix => PathPrefix.Trim('/');
}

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
