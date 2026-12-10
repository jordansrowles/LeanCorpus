using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Playwright;
using Rowles.LeanCorpus.Server.AspNetCore;
using Rowles.LeanCorpus.Server.AspNetCore.DependencyInjection;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Security;
using Rowles.LeanCorpus.Server.Security.DependencyInjection;
using Rowles.LeanCorpus.Server.Security.Models;
using Rowles.LeanCorpus.Server.Studio;

namespace Rowles.LeanCorpus.Server.Studio.FunctionalTests;

/// <summary>A secured Server with Studio on a loopback port, wired as the reference host wires it.</summary>
internal sealed class StudioBrowserHost : IAsyncDisposable
{
    internal const string AdministratorPassword = "studio administrator password";
    internal const string OperatorPassword = "studio operator password";
    internal const string ViewerPassword = "studio viewer password";

    private readonly WebApplication _application;
    private readonly string _root;

    private StudioBrowserHost(WebApplication application, string root, Uri address)
    {
        _application = application;
        _root = root;
        Address = address;
    }

    internal Uri Address { get; }

    internal IServiceProvider Services => _application.Services;

    internal static async Task<StudioBrowserHost> StartAsync(Action<ServerCoreOptions>? configure = null)
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "studio-browser-");
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(StudioBrowserHost).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production,
        });
        // The tests run from build output, not a publish folder, so static web assets are mapped from the build manifest.
        builder.WebHost.UseStaticWebAssets();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services
            .AddLeanCorpusServerCore(options =>
            {
                options.DataRoot = root;
                options.MaximumBulkOperations = 100;
                options.MaximumSearchResults = 100;
                configure?.Invoke(options);
            })
            .AddLeanCorpusServerAspNetCore()
            .AddLeanCorpusServerSecurity(root, static options => options.AllowInsecureHttp = true)
            .AddLeanCorpusStudio();

        WebApplication application = builder.Build();
        application.UseLeanCorpusServerSecurity();
        application.UseLeanCorpusStudio();
        application.MapStaticAssets();
        application.MapLeanCorpusServerEndpoints();
        application.MapLeanCorpusStudio();
        await application.StartAsync();

        string address = application.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        StudioBrowserHost host = new(application, root, new Uri(address));
        await host.CreateUserAsync("admin", AdministratorPassword, LeanCorpusRoles.Administrator);
        await host.CreateUserAsync("operator", OperatorPassword, LeanCorpusRoles.Operator);
        await host.CreateUserAsync("viewer", ViewerPassword, LeanCorpusRoles.Viewer);
        return host;
    }

    internal async Task<SecurityResult> WithUsersAsync(Func<LeanCorpusUserService, Task<SecurityResult>> action)
    {
        await using AsyncServiceScope scope = Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<LeanCorpusUserService>());
    }

    private async Task CreateUserAsync(string userName, string password, string role)
    {
        SecurityResult result = await WithUsersAsync(users => users.CreateUserAsync(userName, password, role));
        Assert.True(result.Succeeded, result.Error);
    }

    /// <summary>Opens a signed-in page whose CSP violations and console errors are recorded.</summary>
    internal async Task<StudioPage> SignInAsync(IBrowser browser, string userName, string password, ViewportSize? viewport = null)
    {
        IBrowserContext context = await browser.NewContextAsync(new BrowserNewContextOptions { BaseURL = Address.ToString(), ViewportSize = viewport ?? new ViewportSize { Width = 1440, Height = 900 } });
        StudioPage page = await StudioPage.OpenAsync(context);
        await page.Page.GotoAsync("studio/sign-in");
        await page.Page.Locator("input[name='Input.UserName']").FillAsync(userName);
        await page.Page.Locator("input[name='Input.Password']").FillAsync(password);
        await page.Page.Locator("button[type=submit]").ClickAsync();
        await page.Page.WaitForURLAsync(url => new Uri(url).AbsolutePath == "/studio");
        await page.WaitForInteractiveAsync();
        return page;
    }

    public async ValueTask DisposeAsync()
    {
        await _application.StopAsync();
        await _application.DisposeAsync();
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
