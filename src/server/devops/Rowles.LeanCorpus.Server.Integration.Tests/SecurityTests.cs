using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Rowles.LeanCorpus.Server.Security;
using Rowles.LeanCorpus.Server.Security.Audit;
using Rowles.LeanCorpus.Server.Security.Hosting;
using Rowles.LeanCorpus.Server.Security.Models;

namespace Rowles.LeanCorpus.Server.Integration.Tests;

[Area(TestArea.Server)]
public sealed class SecurityTests
{
    [Fact]
    public async Task AnonymousCallersGetStatusOnlyHealthAndAreRefusedEverythingElse()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1, secured: true);
        using HttpClient administrator = host.CreateHttpClient(LeanCorpusRoles.Administrator);
        await SendAsync(administrator, HttpMethod.Put, "/v1/indices/secret-index", CreateIndexPayload("secret-index"), HttpStatusCode.OK);

        using HttpClient anonymous = host.CreateHttpClient();
        using JsonDocument health = await SendAsync(anonymous, HttpMethod.Get, "/v1/health", null, HttpStatusCode.OK);
        Assert.Equal(0, health.RootElement.GetProperty("value").GetProperty("indices").GetArrayLength());
        Assert.DoesNotContain("secret-index", health.RootElement.GetRawText(), StringComparison.Ordinal);
        await SendAsync(anonymous, HttpMethod.Get, "/v1/ready", null, HttpStatusCode.OK);

        using JsonDocument list = await SendAsync(anonymous, HttpMethod.Get, "/v1/indices", null, HttpStatusCode.Unauthorized);
        Assert.Equal("unauthenticated", list.RootElement.GetProperty("failure").GetProperty("code").GetString());
        await SendAsync(anonymous, HttpMethod.Post, "/v1/indices/secret-index/search", new { query = new { kind = "term", field = "isbn", value = "x" } }, HttpStatusCode.Unauthorized);

        using HttpClient forged = host.CreateHttpClient();
        forged.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "ApiKey lcs_000000000000_" + new string('a', 43));
        await SendAsync(forged, HttpMethod.Get, "/v1/indices", null, HttpStatusCode.Unauthorized);

        using JsonDocument authorisedHealth = await SendAsync(administrator, HttpMethod.Get, "/v1/health", null, HttpStatusCode.OK);
        Assert.Equal(1, authorisedHealth.RootElement.GetProperty("value").GetProperty("indices").GetArrayLength());
    }

    [Fact]
    public async Task FixedRolesAreEnforcedByTheServerCore()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1, secured: true);
        using HttpClient viewer = host.CreateHttpClient(LeanCorpusRoles.Viewer);
        using HttpClient @operator = host.CreateHttpClient(LeanCorpusRoles.Operator);
        using HttpClient administrator = host.CreateHttpClient(LeanCorpusRoles.Administrator);

        using JsonDocument denied = await SendAsync(viewer, HttpMethod.Put, "/v1/indices/books", CreateIndexPayload("books"), HttpStatusCode.Forbidden);
        Assert.Equal("forbidden", denied.RootElement.GetProperty("failure").GetProperty("code").GetString());
        await SendAsync(@operator, HttpMethod.Put, "/v1/indices/books", CreateIndexPayload("books"), HttpStatusCode.Forbidden);
        await SendAsync(administrator, HttpMethod.Put, "/v1/indices/books", CreateIndexPayload("books"), HttpStatusCode.OK);

        object bulk = new
        {
            indexName = "books",
            operations = new[] { new { kind = 0, documentId = "one", document = new { title = "Secured search", isbn = "1" } } },
            refresh = true
        };
        await SendAsync(viewer, HttpMethod.Post, "/v1/indices/books/documents:bulk", bulk, HttpStatusCode.Forbidden);
        await SendAsync(@operator, HttpMethod.Post, "/v1/indices/books/documents:bulk", bulk, HttpStatusCode.OK);

        object search = new { query = new { kind = "term", field = "isbn", value = "1" }, size = 5 };
        using JsonDocument found = await SendAsync(viewer, HttpMethod.Post, "/v1/indices/books/search", search, HttpStatusCode.OK);
        Assert.Equal("one", found.RootElement.GetProperty("value").GetProperty("hits")[0].GetProperty("documentId").GetString());
        await SendAsync(viewer, HttpMethod.Get, "/v1/indices/books/inspection/segments", null, HttpStatusCode.OK);

        await SendAsync(viewer, HttpMethod.Post, "/v1/indices/books/commit", null, HttpStatusCode.Forbidden);
        await SendAsync(@operator, HttpMethod.Post, "/v1/indices/books/commit", null, HttpStatusCode.OK);
        await SendAsync(@operator, HttpMethod.Post, "/v1/indices/books/forcemerge?maxSegments=1", null, HttpStatusCode.OK);

        using HttpRequestMessage delete = new(HttpMethod.Delete, "/v1/indices/books");
        delete.Headers.Add("X-LeanCorpus-Confirm", "books");
        using HttpResponseMessage operatorDelete = await @operator.SendAsync(delete, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, operatorDelete.StatusCode);
    }

    [Fact]
    public async Task RevokedAndExpiredKeysStopAuthenticatingImmediately()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1, secured: true);
        using HttpClient viewer = host.CreateHttpClient(LeanCorpusRoles.Viewer, out string key);
        await SendAsync(viewer, HttpMethod.Get, "/v1/indices", null, HttpStatusCode.OK);

        Assert.True(LeanCorpusSecurityService.TryParseApiKey(key, out string id, out _));
        Assert.True(host.Security.RevokeApiKey(id).Succeeded);
        await SendAsync(viewer, HttpMethod.Get, "/v1/indices", null, HttpStatusCode.Unauthorized);
        Assert.Null(host.Security.VerifyApiKey(key));
        // The audit record names the retired key, so an administrator can see it is still in use.
        AuditLogReader reader = host.Services.GetRequiredService<AuditLogReader>();
        IReadOnlyList<AuditRecord> records = await WaitForAuditAsync(reader, static records => records.Any(record => record.FailureCode == "unauthenticated"));
        Assert.Equal($"API key '{id}' was revoked.", Assert.Single(records, record => record.FailureCode == "unauthenticated").Detail);
        Assert.Null(host.Security.VerifyApiKey(key + "x", out string? guessed));
        Assert.Equal("The API key is unknown.", guessed);

        (CreatedApiKey? expired, string? error) = host.Security.CreateApiKey("short", LeanCorpusRoles.Viewer, "test", DateTimeOffset.UtcNow.AddMinutes(-1));
        Assert.Null(expired);
        Assert.NotNull(error);
    }

    [Fact]
    public async Task AuditRecordsDenialsAndChangesWithoutSecrets()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1, secured: true);
        using HttpClient viewer = host.CreateHttpClient(LeanCorpusRoles.Viewer, out string viewerKey);
        using HttpClient administrator = host.CreateHttpClient(LeanCorpusRoles.Administrator, out string administratorKey);
        await SendAsync(viewer, HttpMethod.Put, "/v1/indices/audited", CreateIndexPayload("audited"), HttpStatusCode.Forbidden);
        using HttpRequestMessage correlated = new(HttpMethod.Put, "/v1/indices/audited") { Content = JsonContent.Create(CreateIndexPayload("audited")) };
        correlated.Headers.Add("X-Correlation-ID", "trace-me");
        (await administrator.SendAsync(correlated, TestContext.Current.CancellationToken)).Dispose();
        await SendAsync(viewer, HttpMethod.Post, "/v1/indices/audited/search", new { query = new { kind = "term", field = "isbn", value = "x" } }, HttpStatusCode.OK);

        AuditLogReader reader = host.Services.GetRequiredService<AuditLogReader>();
        IReadOnlyList<AuditRecord> records = await WaitForAuditAsync(reader, static records => records.Count >= 2);
        AuditRecord denial = Assert.Single(records, record => record.FailureCode == "forbidden");
        Assert.Equal("CreateIndex", denial.Operation);
        Assert.StartsWith("apikey:", denial.Subject, StringComparison.Ordinal);
        Assert.Equal("rest", denial.Transport);
        AuditRecord created = Assert.Single(records, record => record.Operation == "CreateIndex" && record.Succeeded);
        Assert.Equal("trace-me", created.CorrelationId);
        Assert.DoesNotContain(records, record => record.Operation == "Search");

        StringBuilder auditText = new();
        foreach (string file in Directory.GetFiles(Path.Combine(host.DataRoot, "system", "audit")))
            auditText.Append(await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
        string storeText = await File.ReadAllTextAsync(host.Security.StorePath, TestContext.Current.CancellationToken);
        foreach (string secret in new[] { viewerKey, administratorKey })
        {
            // Keys are lcs_{id}_{secret}; the secret is base64url and may itself contain '_'.
            string secretPart = secret.Split('_', 3)[2];
            Assert.DoesNotContain(secretPart, auditText.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(secretPart, storeText, StringComparison.Ordinal);
        }
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(host.Security.StorePath));
            const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            foreach (string directory in new[] { "system", "system/audit", "system/keys" })
                Assert.Equal(ownerOnly, File.GetUnixFileMode(Path.Combine(host.DataRoot, directory)));
            string[] auditFiles = Directory.GetFiles(Path.Combine(host.DataRoot, "system", "audit"));
            Assert.NotEmpty(auditFiles);
            foreach (string file in auditFiles)
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }
    }

    [Fact]
    public async Task ForceMergeReachesTheRequestedSegmentCount()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1, secured: true);
        using HttpClient administrator = host.CreateHttpClient(LeanCorpusRoles.Administrator);
        await SendAsync(administrator, HttpMethod.Put, "/v1/indices/merged", CreateIndexPayload("merged"), HttpStatusCode.OK);
        for (int batch = 0; batch < 6; batch++)
        {
            object bulk = new
            {
                indexName = "merged",
                operations = Enumerable.Range(batch * 10, 10).Select(i => new { kind = 0, documentId = $"d{i}", document = new { title = $"document {i}", isbn = $"{i}" } }).ToArray(),
                refresh = true,
                durability = "LocalFsync"
            };
            await SendAsync(administrator, HttpMethod.Post, "/v1/indices/merged/documents:bulk", bulk, HttpStatusCode.OK);
        }

        using JsonDocument merged = await SendAsync(administrator, HttpMethod.Post, "/v1/indices/merged/forcemerge?maxSegments=1", null, HttpStatusCode.OK);
        JsonElement value = merged.RootElement.GetProperty("value");
        Assert.True(value.GetProperty("segmentsBefore").GetInt32() > 1, value.GetRawText());
        Assert.True(value.GetProperty("segmentsAfter").GetInt32() == 1, value.GetRawText());
        await SendAsync(administrator, HttpMethod.Post, "/v1/indices/merged/forcemerge?maxSegments=0", null, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task IdentityStoreProtectsTheLastAdministratorAndRejectsStaleUpdates()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1, secured: true);
        Assert.False(host.Security.HasUsers);
        SecurityResult weak = await host.WithUsersAsync(users => users.CreateUserAsync("admin", "short", LeanCorpusRoles.Administrator));
        Assert.False(weak.Succeeded);
        Assert.Contains("12", weak.Error, StringComparison.Ordinal);
        await host.CreateUserAsync("admin", "correct horse battery", LeanCorpusRoles.Administrator);
        Assert.False((await host.WithUsersAsync(users => users.CreateUserAsync("ADMIN", "correct horse battery", LeanCorpusRoles.Viewer))).Succeeded);
        Assert.False((await host.WithUsersAsync(users => users.CreateUserAsync("bad name!", "correct horse battery", LeanCorpusRoles.Viewer))).Succeeded);

        Assert.False((await host.WithUsersAsync(users => users.DeleteUserAsync("admin"))).Succeeded);
        Assert.False((await host.WithUsersAsync(users => users.SetRoleAsync("admin", LeanCorpusRoles.Viewer))).Succeeded);
        Assert.Equal(LeanCorpusRoles.Administrator, Assert.Single(host.Security.ListUsers()).Role);

        // A second administrator makes demotion possible; the store, not the caller, enforces the invariant.
        await host.CreateUserAsync("second", "correct horse battery", LeanCorpusRoles.Administrator);
        Assert.True((await host.WithUsersAsync(users => users.SetRoleAsync("admin", LeanCorpusRoles.Operator))).Succeeded);
        Assert.False((await host.WithUsersAsync(users => users.DeleteUserAsync("second"))).Succeeded);

        await using AsyncServiceScope scope = host.Services.CreateAsyncScope();
        UserManager<LeanCorpusUser> manager = scope.ServiceProvider.GetRequiredService<UserManager<LeanCorpusUser>>();
        LeanCorpusUser first = (await manager.FindByNameAsync("admin"))!;
        LeanCorpusUser stale = (await manager.FindByNameAsync("admin"))!;
        Assert.Equal(LeanCorpusUser.IdFor("admin"), await manager.GetUserIdAsync(first));
        Assert.True((await manager.UpdateSecurityStampAsync(first)).Succeeded);
        IdentityResult rejected = await manager.UpdateSecurityStampAsync(stale);
        Assert.False(rejected.Succeeded);
        Assert.Equal(nameof(IdentityErrorDescriber.ConcurrencyFailure), Assert.Single(rejected.Errors).Code);
    }

    [Fact]
    public async Task SetupTokenIsSingleUseAndOnlyCreatesTheFirstAdministrator()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1, secured: true);
        string token = host.Security.IssueSetupToken()!;
        Assert.True(host.Security.IsSetupPending);
        Assert.False((await host.WithUsersAsync(users => users.CompleteSetupAsync("not-the-token", "first", "first administrator password"))).Succeeded);
        Assert.True((await host.WithUsersAsync(users => users.CompleteSetupAsync(token, "first", "first administrator password"))).Succeeded);
        Assert.False(host.Security.IsSetupPending);
        Assert.False((await host.WithUsersAsync(users => users.CompleteSetupAsync(token, "second", "second administrator password"))).Succeeded);
        Assert.Null(host.Security.IssueSetupToken());
        Assert.Equal(LeanCorpusRoles.Administrator, Assert.Single(host.Security.ListUsers()).Role);
    }

    [Theory]
    [InlineData("http", "127.0.0.1:5080", false)]
    [InlineData("http", "[::1]:5080", false)]
    [InlineData("http", "localhost:5080", false)]
    [InlineData("https", "0.0.0.0:5443", false)]
    [InlineData("http", "0.0.0.0:5080", true)]
    [InlineData("http", "*:5080", true)]
    [InlineData("http", "+:5080", true)]
    [InlineData("http", "192.168.1.10:5080", true)]
    [InlineData("http", "[::]:5080", true)]
    public void ExposureGuardRefusesPlainHttpBeyondLoopback(string scheme, string authority, bool insecure)
    {
        string listener = $"{scheme}://{authority}";
        Assert.Equal(insecure, ListenerExposureGuard.FindInsecureListeners([listener]).Count == 1);
        if (insecure)
        {
            Assert.Throws<InvalidOperationException>(() => ListenerExposureGuard.Validate([listener], allowInsecureHttp: false));
            ListenerExposureGuard.Validate([listener], allowInsecureHttp: true);
        }
    }

    private static async Task<IReadOnlyList<AuditRecord>> WaitForAuditAsync(AuditLogReader reader, Func<IReadOnlyList<AuditRecord>, bool> condition)
    {
        IReadOnlyList<AuditRecord> records = [];
        for (int attempt = 0; attempt < 100; attempt++)
        {
            records = reader.ReadRecent(100);
            if (condition(records))
                return records;
            await Task.Delay(50);
        }
        return records;
    }

    internal static object CreateIndexPayload(string name) => new
    {
        indexName = name,
        schema = new
        {
            fields = new[]
            {
                new { name = "title", type = 0, indexed = true, stored = true, multiValued = false, analyser = (string?)"standard" },
                new { name = "isbn", type = 1, indexed = true, stored = true, multiValued = false, analyser = (string?)null }
            },
            analysis = new Dictionary<string, object>()
        },
        topology = new { shardCount = 1, replicaCount = 0 },
        settings = new { defaultField = "title" }
    };

    private static async Task<JsonDocument> SendAsync(HttpClient client, HttpMethod method, string path, object? value, HttpStatusCode expected)
    {
        using HttpRequestMessage request = new(method, path);
        if (value is not null)
            request.Content = JsonContent.Create(value);
        using HttpResponseMessage response = await client.SendAsync(request);
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, $"{method} {path}: expected {(int)expected}, got {(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(string.IsNullOrEmpty(body) ? "{}" : body);
    }
}
