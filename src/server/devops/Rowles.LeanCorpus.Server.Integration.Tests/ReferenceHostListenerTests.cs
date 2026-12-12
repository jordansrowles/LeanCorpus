using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Rowles.LeanCorpus.Server.Client;

namespace Rowles.LeanCorpus.Server.Integration.Tests;

/// <summary>Starts the real reference host with its own listener arrangement, not a test-configured Kestrel.</summary>
[Area(TestArea.Server)]
public sealed class ReferenceHostListenerTests
{
    private static readonly TimeSpan StartupDeadline = TimeSpan.FromSeconds(90);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TheDefaultListenersServeGrpcOverPlainHttp2AndBrowsersOverHttp11()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "reference-host-");
        Directory.CreateDirectory(root);
        int browserPort = FreePort();
        int grpcPort = FreePort();
        // The working directory has no appsettings.json, so only these listeners are bound.
        using Process host = Start(root,
            $"--LeanCorpus:DataRoot={Path.Combine(root, "data")}",
            $"--LeanCorpus:Listeners:0=http://127.0.0.1:{browserPort}",
            $"--LeanCorpus:GrpcListeners:0=http://127.0.0.1:{grpcPort}");
        try
        {
            using HttpClient browser = new() { BaseAddress = new Uri($"http://127.0.0.1:{browserPort}") };
            await WaitForHealthAsync(browser, host);

            HttpResponseMessage rest = await browser.GetAsync("/v1/health", Ct);
            Assert.Equal(HttpStatusCode.OK, rest.StatusCode);
            Assert.Equal(new Version(1, 1), rest.Version);
            HttpResponseMessage studio = await browser.GetAsync("/studio", Ct);
            Assert.True(studio.IsSuccessStatusCode || (int)studio.StatusCode is >= 300 and < 400, $"Studio returned {(int)studio.StatusCode}.");

            // Run from build output outside Development, Studio's scripts must still be served with their content, and
            // the initialiser list must name Fluent UI's module so its scripts load.
            string initialisers = await AssetAsync(browser, "/Rowles.LeanCorpus.Server.Local.modules.json");
            const string fluentModule = "_content/Microsoft.FluentUI.AspNetCore.Components/Microsoft.FluentUI.AspNetCore.Components.lib.module.js";
            Assert.Contains(fluentModule, initialisers, StringComparison.Ordinal);
            await AssetAsync(browser, "/" + fluentModule);
            await AssetAsync(browser, "/_framework/blazor.web.js");

            // A body that cannot be bound is answered with the standard envelope, naming the JSON location when known.
            using JsonDocument notJson = await RefusedBodyAsync(browser, "/v1/indices/books/search", "not json");
            Assert.Equal("invalid_request", notJson.RootElement.GetProperty("failure").GetProperty("code").GetString());
            using JsonDocument wrongKind = await RefusedBodyAsync(browser, "/v1/indices/books/search", """{"query":{"kind":"NoSuchKind"}}""");
            Assert.Contains("$.query", wrongKind.RootElement.GetProperty("failure").GetProperty("message").GetString(), StringComparison.Ordinal);

            using LeanCorpusClient grpc = new(new Uri($"http://127.0.0.1:{grpcPort}"));
            Assert.True((await grpc.Health.GetHealthAsync(new Empty(), cancellationToken: Ct)).IsHealthy);
            // Authentication applies on the gRPC listener: an anonymous administrative call is refused.
            RpcException refused = await Assert.ThrowsAsync<RpcException>(async () => await grpc.Indices.ListIndexesAsync(new Empty(), cancellationToken: Ct));
            Assert.Equal(StatusCode.Unauthenticated, refused.StatusCode);

            // The browser listener cannot carry gRPC without TLS, which is why the separate listener exists.
            using LeanCorpusClient wrongListener = new(new Uri($"http://127.0.0.1:{browserPort}"));
            await Assert.ThrowsAsync<RpcException>(async () => await wrongListener.Health.GetHealthAsync(new Empty(), cancellationToken: Ct));
        }
        finally
        {
            Stop(host);
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TheReferenceHostServesItsJavaScriptInitialiserListUnderItsApplicationName()
    {
        // Blazor loads JavaScript initialisers, Fluent UI's among them, from {ApplicationName}.modules.json, and the
        // application name is the assembly name. The SDK names that file after the package ID unless told otherwise,
        // which left Studio without Fluent UI's scripts in a published host.
        string assembly = HostAssembly();
        string name = Path.GetFileNameWithoutExtension(assembly);
        string manifest = Path.Combine(Path.GetDirectoryName(assembly)!, name + ".staticwebassets.endpoints.json");
        Assert.True(File.Exists(manifest), $"'{manifest}' does not exist.");

        using JsonDocument endpoints = JsonDocument.Parse(File.ReadAllText(manifest));
        Assert.Contains(
            endpoints.RootElement.GetProperty("Endpoints").EnumerateArray(),
            endpoint => endpoint.GetProperty("Route").GetString() == name + ".modules.json");
    }

    // The muxer that runs this test host: DOTNET_HOST_PATH when the SDK sets it, otherwise the root of the running runtime.
    private static string DotnetHost()
    {
        string? host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (!string.IsNullOrEmpty(host) && File.Exists(host))
            return host;
        string root = Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        return Path.Combine(root, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
    }

    /// <summary>Fetches a static asset and fails unless it is served with content.</summary>
    private static async Task<string> AssetAsync(HttpClient client, string path)
    {
        using HttpResponseMessage response = await client.GetAsync(path, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path} returned {(int)response.StatusCode}.");
        string body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(body.Length > 0, $"{path} was served empty.");
        return body;
    }

    /// <summary>Posts a body the endpoint cannot bind and returns the failure envelope it was refused with.</summary>
    private static async Task<JsonDocument> RefusedBodyAsync(HttpClient client, string path, string body)
    {
        using StringContent content = new(body, System.Text.Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await client.PostAsync(path, content, Ct);
        string text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{path} returned {(int)response.StatusCode}: {text}");
        Assert.True(response.Headers.Contains("X-Request-ID"), $"{path} carried no request ID.");
        return JsonDocument.Parse(text);
    }

    private static Process Start(string workingDirectory, params string[] arguments)
    {
        string assembly = HostAssembly();
        ProcessStartInfo start = new(DotnetHost())
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(assembly);
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment.Remove("ASPNETCORE_URLS");
        Process process = Process.Start(start) ?? throw new InvalidOperationException("The reference host did not start.");
        // Drain output so the host never blocks on a full pipe.
        process.OutputDataReceived += static (_, _) => { };
        process.ErrorDataReceived += static (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    /// <summary>Finds the reference host built beside this test assembly, in the same configuration and framework.</summary>
    private static string HostAssembly()
    {
        DirectoryInfo output = new(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        string path = Path.Combine(output.Parent!.Parent!.FullName, "Rowles.LeanCorpus.Server.Local", output.Name, "Rowles.LeanCorpus.Server.Local.dll");
        Assert.True(File.Exists(path), $"Build the reference host first; '{path}' does not exist.");
        return path;
    }

    private static async Task WaitForHealthAsync(HttpClient client, Process host)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        while (true)
        {
            Assert.False(host.HasExited, $"The reference host exited with code {(host.HasExited ? host.ExitCode : 0)}.");
            try
            {
                using HttpResponseMessage response = await client.GetAsync("/v1/health", Ct);
                if (response.IsSuccessStatusCode)
                    return;
            }
            catch (HttpRequestException) when (elapsed.Elapsed < StartupDeadline)
            {
                // Not listening yet.
            }
            Assert.True(elapsed.Elapsed < StartupDeadline, "The reference host did not become healthy in time.");
            await Task.Delay(TimeSpan.FromMilliseconds(200), Ct);
        }
    }

    private static void Stop(Process host)
    {
        if (host.HasExited)
            return;
        host.Kill(entireProcessTree: true);
        host.WaitForExit(TimeSpan.FromSeconds(30));
    }

    private static int FreePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
