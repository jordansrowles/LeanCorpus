using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RequestDecompression;
using Microsoft.AspNetCore.ResponseCompression;
using Rowles.LeanCorpus.Configuration;
using Rowles.LeanCorpus.Server.AspNetCore;
using Rowles.LeanCorpus.Server.AspNetCore.DependencyInjection;
using Rowles.LeanCorpus.Server.Grpc;
using Rowles.LeanCorpus.Server.Local;
using Rowles.LeanCorpus.Server.Security;
using Rowles.LeanCorpus.Server.Security.DependencyInjection;
using Rowles.LeanCorpus.Server.Security.Hosting;
using Rowles.LeanCorpus.Server.Studio;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
// Relative paths in the settings start at the folder that holds the settings, wherever the host was started from.
string FromContentRoot(string path) => string.IsNullOrWhiteSpace(path) ? path : Path.GetFullPath(path, builder.Environment.ContentRootPath);
string dataRoot = FromContentRoot(builder.Configuration["LeanCorpus:DataRoot"] ?? "data");

string[] configuredListeners = builder.Configuration.GetSection("LeanCorpus:Listeners").Get<string[]>()
    ?? ReferenceHostListeners.DefaultListeners;
string[] configuredGrpcListeners = builder.Configuration.GetSection("LeanCorpus:GrpcListeners").Get<string[]>()
    ?? ReferenceHostListeners.DefaultGrpcListeners;
// An explicit --urls or Kestrel endpoint configuration replaces the host's own listeners, and with them the plain
// HTTP/2 gRPC listener: gRPC then needs an https:// address or an HTTP/2 Kestrel endpoint.
bool hostOwnsListeners = string.IsNullOrWhiteSpace(builder.Configuration["urls"])
    && !builder.Configuration.GetSection("Kestrel:Endpoints").Exists();
// Build output carries the development static web assets manifest, which maps Studio's and Fluent UI's files to their
// project and package folders; without it a host run from build output outside Development serves empty assets.
// Published output has no such manifest and serves its own wwwroot, so this does nothing there.
builder.WebHost.UseStaticWebAssets();
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = builder.Configuration.GetValue<long?>("LeanCorpus:MaximumRequestBodyBytes") ?? 104_857_600;
    if (hostOwnsListeners)
        ReferenceHostListeners.Configure(options, configuredListeners, configuredGrpcListeners);
});

builder.Services
    .AddLeanCorpusServerCore(options =>
    {
        // Every ServerCoreOptions property binds from the LeanCorpus section; OpenAsync validates the result.
        builder.Configuration.GetSection("LeanCorpus").Bind(options);
        options.DataRoot = dataRoot;
        options.BackupRoot = options.BackupRoot is { } backups ? FromContentRoot(backups) : null;
    })
    .AddLeanCorpusOptions(builder.Configuration.GetSection("LeanCorpus"))
    .AddLanguagePacks()
    .AddLeanCorpusServerAspNetCore()
    .AddLeanCorpusServerSecurity(dataRoot, options =>
    {
        builder.Configuration.GetSection(LeanCorpusSecurityOptions.SectionName).Bind(options);
        options.SystemRoot = FromContentRoot(options.SystemRoot);
        options.BootstrapPasswordFile = options.BootstrapPasswordFile is { } file ? FromContentRoot(file) : null;
    })
    .AddLeanCorpusStudio();
// Throw on malformed requests so the exception handler can answer them with the standard problem.
builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
builder.Services.AddLeanCorpusServerGrpc();
builder.Services.AddRequestDecompression();
builder.Services.AddResponseCompression(options =>
{
#if NET11_0_OR_GREATER
    options.Providers.Add<ZstandardCompressionProvider>();
#else
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
#endif
});

WebApplication application = builder.Build();
string[] effectiveListeners = hostOwnsListeners
    ? [.. configuredListeners, .. configuredGrpcListeners]
    : builder.Configuration["urls"]?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        ?? builder.Configuration.GetSection("Kestrel:Endpoints").GetChildren().Select(endpoint => endpoint["Url"]).OfType<string>().ToArray();
// Refuse plain HTTP beyond loopback before binding. SecurityBootstrapService re-checks the bound addresses after start.
ListenerExposureGuard.Validate(effectiveListeners, application.Services.GetRequiredService<LeanCorpusSecurityOptions>().AllowInsecureHttp);

application.UseLeanCorpusServerFailures();
application.UseRequestDecompression();
application.UseResponseCompression();
application.UseStaticFiles();
application.Use(async (context, next) =>
{
    context.Response.Headers["X-Api-Version"] = "1";
    await next(context);
});
application.UseLeanCorpusServerSecurity();
application.UseLeanCorpusStudio();
// Build and publish output carry the static assets manifest. Run straight from a package cache it is absent: the API
// still starts, and Studio needs a built or published host for its scripts and styles.
string staticAssetsManifest = Path.Combine(AppContext.BaseDirectory, $"{application.Environment.ApplicationName}.staticwebassets.endpoints.json");
if (File.Exists(staticAssetsManifest))
    application.MapStaticAssets();
else
    application.Logger.LogWarning("Static assets manifest {Manifest} was not found; Studio pages need a built or published host.", staticAssetsManifest);
application.MapLeanCorpusServerEndpoints();
application.MapLeanCorpusServerGrpc();
application.MapLeanCorpusStudio();
application.Run();

/// <summary>Exposes the reference host entry point to integration tests.</summary>
public partial class Program;
