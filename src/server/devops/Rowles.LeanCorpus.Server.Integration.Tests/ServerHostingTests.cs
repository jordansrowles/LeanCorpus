using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Rowles.LeanCorpus.Configuration;
using Rowles.LeanCorpus.Server.AspNetCore.DependencyInjection;
using Rowles.LeanCorpus.Server.Core.Configuration;
using Rowles.LeanCorpus.Server.Core.Services;

namespace Rowles.LeanCorpus.Server.Integration.Tests;

/// <summary>The server core opens with the host, validates its options at start and takes engine settings from configuration.</summary>
[Area(TestArea.Server)]
public sealed class ServerHostingTests
{
    [Theory]
    [InlineData("null", null)]
    [InlineData("\"\"", null)]
    [InlineData("\"00:00:00.25\"", 250)]
    public void TheSlowQueryLogCanBeTurnedOffInAConfigurationFile(string value, int? milliseconds)
    {
        using var file = new MemoryStream(System.Text.Encoding.UTF8.GetBytes($$"""{ "LeanCorpus": { "SlowQueryThreshold": {{value}} } }"""));
        IConfiguration configuration = new ConfigurationBuilder().AddJsonStream(file).Build();
        ServerCoreOptions options = new() { DataRoot = "unused" };
        configuration.GetSection("LeanCorpus").Bind(options);
        Assert.Equal(milliseconds is { } time ? TimeSpan.FromMilliseconds(time) : null, options.SlowQueryThreshold);
    }

    [Fact]
    public async Task InvalidServerOptionsStopTheHostFromStarting()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "server-hosting-invalid-");
        try
        {
            WebApplication application = Build(root, services => services.Configure<ServerCoreOptions>(static options => options.MaximumBulkOperations = 0));
            await using (application)
            {
                OptionsValidationException failure = await Assert.ThrowsAsync<OptionsValidationException>(() => application.StartAsync(TestContext.Current.CancellationToken));
                Assert.Contains("MaximumBulkOperations", failure.Message, StringComparison.Ordinal);
            }

            // Nothing was opened, so no storage was created.
            Assert.False(Directory.Exists(Path.Combine(root, "indices")));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task TheCoreOpensWhenTheHostStartsWithEngineDefaultsFromConfiguration()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "server-hosting-engine-");
        try
        {
            IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LeanCorpus:Defaults:Writer:RamBufferSizeMB"] = "40",
            }).Build();
            WebApplication application = Build(root, services => services.AddLeanCorpusOptions(configuration.GetSection("LeanCorpus")));
            await using (application)
            {
                Assert.Throws<InvalidOperationException>(() => application.Services.GetRequiredService<LocalServerCore>());
                await application.StartAsync(TestContext.Current.CancellationToken);
                Assert.NotNull(application.Services.GetRequiredService<LocalServerCore>());
                ServerCoreOptions options = application.Services.GetRequiredService<IOptions<ServerCoreOptions>>().Value;
                Assert.Equal(40, options.EngineProfile!.CreateWriterConfig().RamBufferSizeMB);
                await application.StopAsync(TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static WebApplication Build(string root, Action<IServiceCollection> configure)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development,
            ContentRootPath = Directory.GetCurrentDirectory(),
        });
        builder.WebHost.ConfigureKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0, listener => listener.Protocols = HttpProtocols.Http1));
        builder.Services.AddLeanCorpusServerCore(options => options.DataRoot = root).AddLeanCorpusServerAspNetCore();
        configure(builder.Services);
        return builder.Build();
    }
}
