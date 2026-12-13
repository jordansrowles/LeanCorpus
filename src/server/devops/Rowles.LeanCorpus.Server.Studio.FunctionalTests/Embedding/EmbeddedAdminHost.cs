using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Rowles.LeanCorpus.Server.AdminUI;
using Rowles.LeanCorpus.Server.AdminUI.DependencyInjection;
using Rowles.LeanCorpus.DependencyInjection;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Server.AspNetCore.DependencyInjection;

namespace Rowles.LeanCorpus.Server.Studio.FunctionalTests.Embedding;

/// <summary>Where the embedded Admin UI's services come from.</summary>
internal enum EmbeddedBackend
{
    /// <summary>An embedded Server Core, without Studio or the Server-owned security.</summary>
    ServerCore,

    /// <summary>Indexes registered in code with LeanCorpus.DI, through the Admin UI DI adapter.</summary>
    DependencyInjection,
}

/// <summary>
/// An application that hosts the Admin UI on its own page, under its own prefix and mounted below a path base, with
/// its own sign-in and policies, wired as the Studio page documents.
/// </summary>
internal sealed class EmbeddedAdminHost : IAsyncDisposable
{
    internal const string PathBase = "/apps";
    internal const string Prefix = "search";
    internal const string Policy = "search-staff";

    private readonly WebApplication _application;
    private readonly string _root;

    private EmbeddedAdminHost(WebApplication application, string root, Uri address)
    {
        _application = application;
        _root = root;
        Address = address;
    }

    /// <summary>The application's address, including its path base and a trailing slash.</summary>
    internal Uri Address { get; }

    internal static async Task<EmbeddedAdminHost> StartAsync(EmbeddedBackend backend)
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "embedded-admin-");
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(EmbeddedAdminHost).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production,
        });
        builder.WebHost.UseStaticWebAssets();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddAuthentication(HostSignIn.SchemeName).AddScheme<AuthenticationSchemeOptions, HostSignIn>(HostSignIn.SchemeName, null);
        builder.Services.AddAuthorization(options => options.AddPolicy(Policy, policy => policy.RequireRole("staff")));
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        if (backend == EmbeddedBackend.ServerCore)
        {
            builder.Services
                .AddLeanCorpusServerCore(options => options.DataRoot = root)
                .AddLeanCorpusServerAspNetCore();
        }
        else
        {
            builder.Services
                .AddLeanCorpus(indexes => indexes.Add("products", definition =>
                {
                    definition.Path = Path.Combine(root, "products");
                    definition.Creation = LeanCorpusIndexCreation.OpenOrCreate;
                }))
                .AddLeanCorpusIndexAdmin(options =>
                {
                    options.DocumentIdField = "id";
                    options.DefaultSearchField = "body";
                });
        }
        builder.Services.AddLeanCorpusAdminUI(options =>
        {
            options.PathPrefix = Prefix;
            options.ViewPolicy = Policy;
            options.OperatePolicy = Policy;
            options.AdministerPolicy = Policy;
            options.Title = "Search";
        });

        WebApplication application = builder.Build();
        application.UsePathBase(PathBase);
        // Routing must run after the path base is removed, or the circuit's negotiate request matches no endpoint.
        application.UseRouting();
        application.UseAuthentication();
        application.UseAuthorization();
        application.UseAntiforgery();
        application.MapStaticAssets();
        application.MapRazorComponents<EmbeddedApp>().AddInteractiveServerRenderMode();
        if (backend == EmbeddedBackend.DependencyInjection)
            await SeedProductsAsync(application.Services);
        await application.StartAsync();

        string address = application.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new EmbeddedAdminHost(application, root, new Uri(new Uri(address), PathBase + "/"));
    }

    private static async Task SeedProductsAsync(IServiceProvider services)
    {
        LeanCorpusIndexReference products = await services.GetRequiredService<ILeanCorpusIndexProvider>().AcquireAsync("products");
        using LeanCorpusIndexOperation operation = products.EnterOperation();
        foreach ((string id, string body) in new[] { ("k1", "kettle"), ("k2", "teapot") })
        {
            LeanDocument document = new();
            document.Add(new StringField("id", id, stored: true));
            document.Add(new TextField("body", body, stored: true));
            await operation.Writer.AddDocumentAsync(document);
        }
        operation.Commit(refresh: true);
    }

    public async ValueTask DisposeAsync()
    {
        await _application.StopAsync();
        await _application.DisposeAsync();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    /// <summary>The host application's own sign-in, standing in for cookies or an identity provider.</summary>
    private sealed class HostSignIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        internal const string SchemeName = "host";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "staff member"), new Claim(ClaimTypes.Role, "staff")], SchemeName)), SchemeName)));
    }
}
