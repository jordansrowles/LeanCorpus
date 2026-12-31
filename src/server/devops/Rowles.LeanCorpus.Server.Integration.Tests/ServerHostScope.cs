using Grpc.Net.Client;
using Rowles.LeanCorpus.Server.Client;
using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Rowles.LeanCorpus.Server.AspNetCore;
using Rowles.LeanCorpus.Server.AspNetCore.DependencyInjection;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Grpc;
using Rowles.LeanCorpus.Server.Security;
using Rowles.LeanCorpus.Server.Security.DependencyInjection;
using Rowles.LeanCorpus.Server.Security.Models;
using Rowles.LeanCorpus.Server.Studio;

namespace Rowles.LeanCorpus.Server.Integration.Tests;

internal sealed class ServerHostScope : IAsyncDisposable
{
    private readonly WebApplication _application;
    private readonly bool _deleteRoot;

    private ServerHostScope(WebApplication application, string dataRoot, Uri address, bool deleteRoot)
    {
        _application = application;
        DataRoot = dataRoot;
        Address = address;
        _deleteRoot = deleteRoot;
    }

    internal string DataRoot { get; }

    internal Uri Address { get; }

    internal IServiceProvider Services => _application.Services;

    internal LeanCorpusSecurityService Security => _application.Services.GetRequiredService<LeanCorpusSecurityService>();

    /// <summary>Runs an action against the scoped Identity-backed user service.</summary>
    internal async Task<T> WithUsersAsync<T>(Func<LeanCorpusUserService, Task<T>> action)
    {
        await using AsyncServiceScope scope = Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<LeanCorpusUserService>());
    }

    /// <summary>Creates a local user and fails the test if Identity refuses it.</summary>
    internal async Task CreateUserAsync(string userName, string password, string role)
    {
        SecurityResult result = await WithUsersAsync(users => users.CreateUserAsync(userName, password, role));
        Assert.True(result.Succeeded, result.Error);
    }

    /// <summary>Creates an API key with the role and returns an HTTP client that presents it.</summary>
    internal HttpClient CreateHttpClient(string role, out string apiKey)
    {
        (CreatedApiKey? created, string? error) = Security.CreateApiKey($"test-{role}-{Guid.NewGuid():N}", role, "test");
        Assert.True(created is not null, error);
        apiKey = created!.Key;
        HttpClient client = CreateHttpClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "ApiKey " + apiKey);
        return client;
    }

    internal HttpClient CreateHttpClient(string role) => CreateHttpClient(role, out _);

    internal HttpClient CreateHttpClient() => new() { BaseAddress = Address };

    internal GrpcChannel CreateGrpcChannel() => GrpcChannel.ForAddress(Address);

    /// <summary>Creates a gRPC client; with a role, it presents a new API key for that role.</summary>
    internal LeanCorpusClient CreateGrpcClient(string? role = null)
    {
        if (role is null)
            return new LeanCorpusClient(Address);
        (CreatedApiKey? created, string? error) = Security.CreateApiKey($"grpc-{role}-{Guid.NewGuid():N}", role, "test");
        Assert.True(created is not null, error);
        return new LeanCorpusClient(Address, created!.Key);
    }

    internal static async ValueTask<ServerHostScope> StartAsync(
        HttpProtocols protocols,
        string? dataRoot = null,
        bool deleteRoot = true,
        bool secured = false,
        Action<LeanCorpusSecurityOptions>? configureSecurity = null,
        Action<ServerCoreOptions>? configureCore = null,
        Action<IServiceCollection>? configureServices = null)
    {
        string root = dataRoot ?? RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-server-integration-");
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development,
            ContentRootPath = Directory.GetCurrentDirectory()
        });
        builder.WebHost.UseStaticWebAssets();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listener => listener.Protocols = protocols));
        builder.Services
            .AddLeanCorpusServerCore(options =>
            {
                options.DataRoot = root;
                options.MaximumBulkOperations = 100;
                options.MaximumSearchResults = 100;
                configureCore?.Invoke(options);
            })
            .AddLeanCorpusServerAspNetCore();
        // Studio needs the Server-owned security services, so it is only hosted on secured scopes.
        if (secured)
            builder.Services.AddLeanCorpusServerSecurity(root, configureSecurity).AddLeanCorpusStudio();
        builder.Services.AddLeanCorpusServerGrpc();
        builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(static options => options.ThrowOnBadRequest = true);
        configureServices?.Invoke(builder.Services);

        WebApplication application = builder.Build();
        application.UseLeanCorpusServerFailures();
        application.UseStaticFiles();
        if (secured)
        {
            application.UseLeanCorpusServerSecurity();
            application.UseLeanCorpusStudio();
        }
        application.MapLeanCorpusServerEndpoints();
        application.MapLeanCorpusServerGrpc();
        if (secured)
            application.MapLeanCorpusStudio();
        await application.StartAsync();

        IServer server = application.Services.GetRequiredService<IServer>();
        string address = server.Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return new ServerHostScope(application, root, new Uri(address), deleteRoot);
    }

    public async ValueTask DisposeAsync()
    {
        await _application.StopAsync();
        await _application.DisposeAsync();
        if (_deleteRoot && Directory.Exists(DataRoot))
            Directory.Delete(DataRoot, recursive: true);
    }
}
