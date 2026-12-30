using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Rowles.LeanCorpus.Server.Client;
using Rowles.LeanCorpus.Server.Security;
using Rowles.LeanCorpus.Server.Security.Models;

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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARelativeDataRootLiesInTheContentRootWhereverTheHostIsStarted(bool configured)
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "reference-host-root-");
        string content = Path.Combine(root, "content"), working = Path.Combine(root, "working");
        Directory.CreateDirectory(content);
        Directory.CreateDirectory(working);
        // The host ships with "data", and reads its settings from the content root.
        if (configured)
            await File.WriteAllTextAsync(Path.Combine(content, "appsettings.json"), """
                { "LeanCorpus": { "DataRoot": "data", "Security": { "SystemRoot": "private", "BootstrapUserName": "owner", "BootstrapPasswordFile": "password.txt" } } }
                """, Ct);
        await File.WriteAllTextAsync(Path.Combine(content, "password.txt"), "administrator password", Ct);
        int port = FreePort();
        using Process host = Start(working,
            $"--contentRoot={content}",
            $"--LeanCorpus:Listeners:0=http://127.0.0.1:{port}",
            $"--LeanCorpus:GrpcListeners:0=http://127.0.0.1:{FreePort()}");
        try
        {
            using HttpClient client = new() { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            await WaitForHealthAsync(client, host);
            Assert.True(Directory.Exists(Path.Combine(content, "data")));
            string system = Path.Combine(content, configured ? "private" : Path.Combine("data", "system"));
            Assert.True(Directory.Exists(system));
            Assert.Equal(configured, File.Exists(Path.Combine(system, "security.json")) && (await File.ReadAllTextAsync(Path.Combine(system, "security.json"), Ct)).Contains("owner", StringComparison.Ordinal));
            Assert.Empty(Directory.GetFileSystemEntries(working));
        }
        finally
        {
            Stop(host);
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task EveryLanguagePackWorksInTheShippedHost()
    {
        // Text, the words the pack finds in it, and one of them to search for.
        (string Code, string Text, string[] Words, string Query)[] languages =
        [
            ("zh", "我来到北京清华大学", ["来到", "北京", "清华大学"], "北京"),
            ("ja", "私は東京大学の学生です", ["東京大学", "学生"], "学生"),
            ("ko", "가곡역에서 친구를", ["가곡", "역", "친구"], "친구"),
            ("th", "ภาษาไทยเป็นภาษาราชการ", ["ภาษา", "ไทย", "เป็น", "ภาษา", "ราชการ"], "ไทย"),
            ("lo", "ໝາຈອກທີ່ວ່ອງໄວ", ["ໝາຈອກ", "ທີ່", "ວ່ອງໄວ"], "ວ່ອງໄວ"),
            ("my", "ကလေးများကြည့်နေကြသည်", ["ကလေး", "များ", "ကြည့်", "နေ", "ကြ", "သည်"], "ကြည့်"),
            ("km", "ក្មេងមើលបង្អួច", ["ក្មេង", "មើល", "បង្អួច"], "មើល"),
        ];
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "reference-host-languages-");
        Directory.CreateDirectory(root);
        string data = Path.Combine(root, "data");
        // The key goes into the store before the host reads it.
        (CreatedApiKey? key, string? error) = new LeanCorpusSecurityService(new LeanCorpusSecurityOptions { SystemRoot = Path.Combine(data, "system") })
            .CreateApiKey("languages", LeanCorpusRoles.Administrator, "test");
        Assert.True(key is not null, error);
        int port = FreePort();
        using Process host = Start(root,
            $"--LeanCorpus:DataRoot={data}",
            $"--LeanCorpus:Listeners:0=http://127.0.0.1:{port}",
            $"--LeanCorpus:GrpcListeners:0=http://127.0.0.1:{FreePort()}");
        try
        {
            using HttpClient client = new() { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "ApiKey " + key.Key);
            await WaitForHealthAsync(client, host);

            using JsonDocument capabilities = await SendAsync(client, HttpMethod.Get, "/v1/capabilities", null);
            string[] offered = [.. capabilities.RootElement.GetProperty("value").GetProperty("analysers").EnumerateArray().Select(static name => name.GetString()!)];
            Assert.Empty(languages.Select(static language => language.Code).Except(offered));

            foreach ((string code, string text, string[] words, string query) in languages)
            {
                using JsonDocument analysed = await SendAsync(client, HttpMethod.Post, "/v1/analyse", new { text, analyser = code });
                Assert.Equal(words, analysed.RootElement.GetProperty("value").GetProperty("tokens").EnumerateArray().Select(static token => token.GetProperty("term").GetString()));

                string index = "text-" + code;
                await SendAsync(client, HttpMethod.Put, "/v1/indices/" + index, new
                {
                    indexName = index,
                    schema = new
                    {
                        fields = new[] { new { name = "body", type = 0, indexed = true, stored = true, multiValued = false, analyser = code } },
                        analysis = new Dictionary<string, object>()
                    },
                    topology = new { shardCount = 1, replicaCount = 0 },
                    settings = new { defaultField = "body" }
                });
                await SendAsync(client, HttpMethod.Post, $"/v1/indices/{index}/documents:bulk", new
                {
                    indexName = index,
                    operations = new[] { new { kind = 0, documentId = "one", document = new { body = text } } },
                    refresh = true
                });
                using JsonDocument found = await SendAsync(client, HttpMethod.Post, $"/v1/indices/{index}/search", new { query = new { kind = "match", field = "body", text = query }, size = 5 });
                Assert.Equal("one", Assert.Single(found.RootElement.GetProperty("value").GetProperty("hits").EnumerateArray()).GetProperty("documentId").GetString());
            }
        }
        finally
        {
            Stop(host);
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TheShippedHostCarriesTheLicencesOfItsLanguagePacks()
    {
        string licences = Path.Combine(Path.GetDirectoryName(HostAssembly())!, "licences");
        Assert.Equal(
            ["icu-LICENSE.txt", "jieba-LICENSE.txt", "mecab-ko-dic-AUTHORS.txt", "mecab-ko-dic-COPYING.txt", "mecab-naist-jdic-COPYING.txt"],
            Directory.GetFiles(licences).Select(static file => Path.GetFileName(file)).Order(StringComparer.Ordinal));
    }

    private static async Task<JsonDocument> SendAsync(HttpClient client, HttpMethod method, string path, object? value)
    {
        using HttpRequestMessage request = new(method, path) { Content = value is null ? null : JsonContent.Create(value) };
        using HttpResponseMessage response = await client.SendAsync(request, Ct);
        string body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.IsSuccessStatusCode, $"{method} {path} returned {(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body);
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
