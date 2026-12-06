using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.RequestDecompression;
using Microsoft.AspNetCore.ResponseCompression;
using Rowles.LeanCorpus.Configuration;
using Rowles.LeanCorpus.Server.AspNetCore;
using Rowles.LeanCorpus.Server.AspNetCore.DependencyInjection;
using Rowles.LeanCorpus.Server.Grpc;
using Rowles.LeanCorpus.Server.Security;
using Rowles.LeanCorpus.Server.Security.DependencyInjection;
using Rowles.LeanCorpus.Server.Security.Hosting;
using Rowles.LeanCorpus.Studio;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
string dataRoot = Path.GetFullPath(builder.Configuration["LeanCorpus:DataRoot"]
    ?? Path.Combine(builder.Environment.ContentRootPath, "data"));

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = builder.Configuration.GetValue<long?>("LeanCorpus:MaximumRequestBodyBytes") ?? 104_857_600;
});
string[] configuredListeners = builder.Configuration.GetSection("LeanCorpus:Listeners").Get<string[]>()
    ?? ["http://127.0.0.1:5080", "http://[::1]:5080"];
if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
{
    builder.WebHost.UseUrls(configuredListeners);
}

builder.Services
    .AddLeanCorpusServerCore(options =>
    {
        // Every ServerCoreOptions property binds from the LeanCorpus section; OpenAsync validates the result.
        builder.Configuration.GetSection("LeanCorpus").Bind(options);
        options.DataRoot = dataRoot;
    })
    .AddLeanCorpusOptions(builder.Configuration.GetSection("LeanCorpus"))
    .AddLeanCorpusServerAspNetCore()
    .AddLeanCorpusServerSecurity(dataRoot, options => builder.Configuration.GetSection(LeanCorpusSecurityOptions.SectionName).Bind(options))
    .AddLeanCorpusStudio();
builder.Services.AddGrpc();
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
string[] effectiveListeners = builder.Configuration["urls"]?
    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    ?? configuredListeners;
// Refuse plain HTTP beyond loopback before binding. SecurityBootstrapService re-checks the bound addresses after start.
ListenerExposureGuard.Validate(effectiveListeners, application.Services.GetRequiredService<LeanCorpusSecurityOptions>().AllowInsecureHttp);

application.UseExceptionHandler();
application.UseRequestDecompression();
application.UseResponseCompression();
application.UseStaticFiles();
application.Use(async (context, next) =>
{
    context.Response.Headers["X-Api-Version"] = "1";
    await next(context);
});
application.UseLeanCorpusServerSecurity();
application.MapLeanCorpusServerEndpoints();
application.MapLeanCorpusServerGrpc();
application.MapLeanCorpusStudio();
application.Run();

/// <summary>Exposes the reference host entry point to integration tests.</summary>
public partial class Program;
