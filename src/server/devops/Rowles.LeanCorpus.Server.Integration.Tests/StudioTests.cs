using Rowles.LeanCorpus.Diagnostics;
using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Rowles.LeanCorpus.Server.AdminUI.Features.Documents;
using Rowles.LeanCorpus.Server.AdminUI.Features.Indices;
using Rowles.LeanCorpus.Server.AdminUI.Features.Search;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Security;
using Rowles.LeanCorpus.Server.Security.Audit;
using Rowles.LeanCorpus.Server.Security.Models;
using Rowles.LeanCorpus.Server.Studio.Components.Shared;

namespace Rowles.LeanCorpus.Server.Integration.Tests;

[Area(TestArea.Server)]
public sealed partial class StudioTests
{
    private const string AdministratorPassword = "studio administrator password";
    private const string ViewerPassword = "studio viewer password";
    private const string BooksSchema = """{"fields":[{"name":"title","type":0,"indexed":true,"stored":true,"analyser":"standard"},{"name":"id","type":1,"indexed":true,"stored":true}],"analysis":{}}""";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    #region Account pages

    [Fact]
    public async Task StudioRequiresSignInWhileTheApiAnswersWithStatusCodes()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1, secured: true);
        using HttpClient browser = CreateBrowser(host);

        foreach (string page in new[] { "/studio", "/studio/indices", "/studio/users" })
        {
            using HttpResponseMessage redirected = await browser.GetAsync(page, Ct);
            Assert.Equal(HttpStatusCode.Redirect, redirected.StatusCode);
            Assert.StartsWith("/studio/sign-in", LocationOf(host, redirected), StringComparison.Ordinal);
        }

        using HttpResponseMessage api = await browser.GetAsync("/v1/indices", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, api.StatusCode);

        string signIn = await GetPageAsync(browser, "/studio/sign-in");
        Assert.Contains("No users exist yet", signIn, StringComparison.Ordinal);

        string? token = host.Security.IssueSetupToken();
        Assert.NotNull(token);
        await SubmitAsync(browser, "/studio/setup?token=" + token, "/studio/setup", "setup", new()
        {
            ["Input.Token"] = "wrong-token",
            ["Input.UserName"] = "admin",
            ["Input.Password"] = AdministratorPassword,
            ["Input.ConfirmPassword"] = AdministratorPassword
        }, HttpStatusCode.OK);
        Assert.False(host.Security.HasUsers);
    }

    [Fact]
    public async Task SetupCreatesTheFirstAdministratorAndRendersStudio()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1, secured: true);
        using HttpClient browser = CreateBrowser(host);
        string token = host.Security.IssueSetupToken()!;

        using HttpResponseMessage setup = await PostFormAsync(browser, "/studio/setup?token=" + token, "/studio/setup", "setup", new()
        {
            ["Input.Token"] = token,
            ["Input.UserName"] = "admin",
            ["Input.Password"] = AdministratorPassword,
            ["Input.ConfirmPassword"] = AdministratorPassword
        }, HttpStatusCode.Redirect);
        Assert.Equal("/studio", LocationOf(host, setup));
        Assert.False(host.Security.IsSetupPending);

        string overview = await GetPageAsync(browser, "/studio");
        Assert.Contains("<h1>Overview</h1>", overview, StringComparison.Ordinal);
        Assert.Contains("href=\"studio/users\"", overview, StringComparison.Ordinal);
        Assert.Contains("_framework/blazor.web.js", overview, StringComparison.Ordinal);

        // Setup cannot run twice.
        using HttpResponseMessage again = await browser.GetAsync("/studio/setup", Ct);
        Assert.Equal(HttpStatusCode.Redirect, again.StatusCode);
        Assert.Equal("/studio/sign-in", LocationOf(host, again));

        // Earlier page addresses still open the same index views.
        foreach ((string old, string current) in new[]
        {
            ("/studio/indices/Details/books", "/studio/indices/books"),
            ("/studio/indices/Documents/books", "/studio/indices/books/documents"),
            ("/studio/indices/Query/books", "/studio/indices/books/search"),
        })
        {
            using HttpResponseMessage redirected = await browser.GetAsync(old, Ct);
            Assert.Equal(HttpStatusCode.Redirect, redirected.StatusCode);
            Assert.Equal(current, LocationOf(host, redirected));
        }
    }

    [Fact]
    public async Task ViewersCannotReachAdministrationPagesAndRoleChangesEndSessions()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1, secured: true);
        await host.CreateUserAsync("admin", AdministratorPassword, LeanCorpusRoles.Administrator);
        await host.CreateUserAsync("reader", ViewerPassword, LeanCorpusRoles.Viewer);
        using HttpClient browser = CreateBrowser(host);

        await SubmitAsync(browser, "/studio/sign-in", "/studio/sign-in", "sign-in",
            new() { ["Input.UserName"] = "reader", ["Input.Password"] = "not the password" }, HttpStatusCode.OK, expectText: "incorrect");
        using HttpResponseMessage signedIn = await PostFormAsync(browser, "/studio/sign-in", "/studio/sign-in", "sign-in",
            new() { ["Input.UserName"] = "reader", ["Input.Password"] = ViewerPassword, ["Input.ReturnUrl"] = "https://evil.example/" }, HttpStatusCode.Redirect);
        Assert.Equal("/studio", LocationOf(host, signedIn));

        string overview = await GetPageAsync(browser, "/studio");
        Assert.DoesNotContain("studio/users", overview, StringComparison.Ordinal);
        string indices = await GetPageAsync(browser, "/studio/indices");
        Assert.DoesNotContain("data-action=\"create-index\"", indices, StringComparison.Ordinal);

        foreach (string page in new[] { "/studio/users", "/studio/api-keys", "/studio/audit" })
        {
            using HttpResponseMessage denied = await browser.GetAsync(page, Ct);
            Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
            Assert.StartsWith("/studio/denied", LocationOf(host, denied), StringComparison.Ordinal);
        }

        Assert.True((await host.WithUsersAsync(users => users.SetRoleAsync("reader", LeanCorpusRoles.Operator))).Succeeded);
        using HttpResponseMessage expired = await browser.GetAsync("/studio", Ct);
        Assert.Equal(HttpStatusCode.Redirect, expired.StatusCode);
        Assert.StartsWith("/studio/sign-in", LocationOf(host, expired), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SignInAttemptsAreRateLimitedPerClientAcrossUserNames()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1, secured: true,
            configureSecurity: options => options.SignInAttemptsPerWindow = 3);
        await host.CreateUserAsync("admin", AdministratorPassword, LeanCorpusRoles.Administrator);
        using HttpClient browser = CreateBrowser(host);

        // Different user names share the client's budget, and the attempts run in parallel. One form token serves them
        // all: fetching a form per attempt would race the antiforgery cookie.
        string token = await FormTokenAsync(browser, "/studio/sign-in");
        HttpStatusCode[] statuses = await Task.WhenAll(Enumerable.Range(0, 8).Select(attempt =>
            PostSignInAsync(browser, token, $"guess-{attempt}", "not the password")));
        Assert.Equal(3, statuses.Count(status => status == HttpStatusCode.OK));
        Assert.Equal(5, statuses.Count(status => status == HttpStatusCode.TooManyRequests));

        // Refused before the password is checked: the right password is refused too, and no account is locked.
        Assert.Equal(HttpStatusCode.TooManyRequests, await PostSignInAsync(browser, token, "admin", AdministratorPassword));
        Assert.False(Assert.Single(host.Security.ListUsers()).IsLockedOut);
    }

    [Fact]
    public async Task ATypedNameReachesTheAuditLogOnlyWhenTheUserExists()
    {
        // People sometimes type their password in the user name field.
        const string typed = "my-secret-passphrase";
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1, secured: true,
            configureSecurity: options => options.SignInAttemptsPerWindow = 3);
        using HttpClient browser = CreateBrowser(host);
        await SubmitAsync(browser, "/studio/setup?token=" + host.Security.IssueSetupToken(), "/studio/setup", "setup", new()
        {
            ["Input.Token"] = "wrong-token",
            ["Input.UserName"] = typed,
            ["Input.Password"] = AdministratorPassword,
            ["Input.ConfirmPassword"] = AdministratorPassword
        }, HttpStatusCode.OK);
        await host.CreateUserAsync("admin", AdministratorPassword, LeanCorpusRoles.Administrator);
        string token = await FormTokenAsync(browser, "/studio/sign-in");
        Assert.Equal(HttpStatusCode.OK, await PostSignInAsync(browser, token, "Admin", "not the password"));
        for (int attempt = 0; attempt < 2; attempt++)
            Assert.Equal(HttpStatusCode.OK, await PostSignInAsync(browser, token, typed, "not the password"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await PostSignInAsync(browser, token, typed, "not the password"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await PostSignInAsync(browser, token, "admin", "not the password"));

        AuditLogReader reader = host.Services.GetRequiredService<AuditLogReader>();
        IReadOnlyList<AuditRecord> records = [];
        for (int attempt = 0; attempt < 200 && records.Count < 6; attempt++)
        {
            records = reader.ReadRecent(100);
            await Task.Delay(25, Ct);
        }
        Assert.Equal(
        [
            ("ManageSecurity", "anonymous", "rejected", "first administrator setup"),
            ("SignIn", "user:admin", "invalid_credentials", null),
            ("SignIn", "anonymous", "invalid_credentials", "The user name is unknown."),
            ("SignIn", "anonymous", "invalid_credentials", "The user name is unknown."),
            ("SignIn", "anonymous", "rate_limited", "The user name is unknown."),
            ("SignIn", "user:admin", "rate_limited", null),
        ], records.Reverse().Select(static record => (record.Operation, record.Subject, record.FailureCode, record.Detail)));
        foreach (string file in Directory.GetFiles(Path.Combine(host.DataRoot, "system", "audit")))
            Assert.DoesNotContain(typed, await File.ReadAllTextAsync(file, Ct), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IdentityLocksOutRepeatedFailuresAndPasswordChangesEndSessions()
    {
        string root = RepositoryTemporaryStorage.NewPath("server-tests", "lean-corpus-identity-");
        try
        {
            await using (ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1, dataRoot: root, deleteRoot: false, secured: true,
                configureSecurity: options => options.MaximumFailedSignIns = 3))
            {
                await host.CreateUserAsync("admin", AdministratorPassword, LeanCorpusRoles.Administrator);
                using HttpClient browser = CreateBrowser(host);

                for (int attempt = 0; attempt < 3; attempt++)
                    await SubmitAsync(browser, "/studio/sign-in", "/studio/sign-in", "sign-in", new() { ["Input.UserName"] = "admin", ["Input.Password"] = "not the password" }, HttpStatusCode.OK);
                await SubmitAsync(browser, "/studio/sign-in", "/studio/sign-in", "sign-in", new() { ["Input.UserName"] = "admin", ["Input.Password"] = AdministratorPassword },
                    HttpStatusCode.OK, expectText: "temporarily locked");
                Assert.True(Assert.Single(host.Security.ListUsers()).IsLockedOut);
                // An unknown user gets the same message, so the page does not reveal which names exist.
                await SubmitAsync(browser, "/studio/sign-in", "/studio/sign-in", "sign-in", new() { ["Input.UserName"] = "nobody", ["Input.Password"] = "not the password" },
                    HttpStatusCode.OK, expectText: "The user name or password is incorrect, or the account is temporarily locked.");

                // Unlocking keeps the password and lets the user sign in again.
                Assert.True((await host.WithUsersAsync(users => users.UnlockUserAsync("admin"))).Succeeded);
                Assert.False(Assert.Single(host.Security.ListUsers()).IsLockedOut);
                for (int attempt = 0; attempt < 3; attempt++)
                    await SubmitAsync(browser, "/studio/sign-in", "/studio/sign-in", "sign-in", new() { ["Input.UserName"] = "admin", ["Input.Password"] = "not the password" }, HttpStatusCode.OK);
                Assert.True(Assert.Single(host.Security.ListUsers()).IsLockedOut);

                // An administrator password reset clears the lockout.
                Assert.True((await host.WithUsersAsync(users => users.SetPasswordAsync("admin", "a replacement password"))).Succeeded);
                Assert.False(Assert.Single(host.Security.ListUsers()).IsLockedOut);
                using (HttpResponseMessage signedIn = await PostFormAsync(browser, "/studio/sign-in", "/studio/sign-in", "sign-in",
                    new() { ["Input.UserName"] = "ADMIN", ["Input.Password"] = "a replacement password" }, HttpStatusCode.Redirect))
                    Assert.Equal("/studio", LocationOf(host, signedIn));
                Assert.Contains("<h1>Overview</h1>", await GetPageAsync(browser, "/studio"), StringComparison.Ordinal);

                // Identity's security stamp ends the session on the next request after a password change.
                Assert.True((await host.WithUsersAsync(users => users.SetPasswordAsync("admin", "a third long password"))).Succeeded);
                using HttpResponseMessage expired = await browser.GetAsync("/studio", Ct);
                Assert.Equal(HttpStatusCode.Redirect, expired.StatusCode);
                Assert.StartsWith("/studio/sign-in", LocationOf(host, expired), StringComparison.Ordinal);

                string store = await File.ReadAllTextAsync(host.Security.StorePath, Ct);
                Assert.DoesNotContain("a third long password", store, StringComparison.Ordinal);
                Assert.Contains("\"passwordHash\": \"AQAAAA", store, StringComparison.Ordinal);
            }

            // Users persist across restarts.
            await using (ServerHostScope reopened = await ServerHostScope.StartAsync(HttpProtocols.Http1, dataRoot: root, secured: true))
            {
                using HttpClient browser = CreateBrowser(reopened);
                await PostFormAsync(browser, "/studio/sign-in", "/studio/sign-in", "sign-in",
                    new() { ["Input.UserName"] = "admin", ["Input.Password"] = "a third long password" }, HttpStatusCode.Redirect);
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void SignInReturnsOnlyToStudioPages()
    {
        Assert.Equal("studio/indices/books", StudioAddresses.LocalReturn("/studio/indices/books"));
        Assert.Equal("studio", StudioAddresses.LocalReturn("/studio"));
        foreach (string? hostile in new string?[] { "https://evil.example/", "//evil.example/studio", "/\\evil.example", "/v1/indices", "/studio-other", "studio", "/studio\n/x", null })
            Assert.Equal("studio", StudioAddresses.LocalReturn(hostile));
    }

    #endregion

    #region Interactive actions

    [Fact]
    public async Task ConcurrentStudioCallersActAsThemselvesAndAreAuditedAsStudio()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1, secured: true);
        await host.CreateUserAsync("admin", AdministratorPassword, LeanCorpusRoles.Administrator);
        await host.CreateUserAsync("reader", ViewerPassword, LeanCorpusRoles.Viewer);
        await using AsyncServiceScope administrator = await SignedInCircuitAsync(host, "admin");
        await using AsyncServiceScope reader = await SignedInCircuitAsync(host, "reader");
        IndexCatalogue adminCatalogue = administrator.ServiceProvider.GetRequiredService<IndexCatalogue>();
        IndexCatalogue readerCatalogue = reader.ServiceProvider.GetRequiredService<IndexCatalogue>();

        // The two connections run at once; each call carries its own caller.
        var created = await Task.WhenAll(
            Task.Run(async () => await adminCatalogue.CreateAsync("studio-books", BooksSchema, Ct), Ct),
            Task.Run(async () => await readerCatalogue.CreateAsync("forbidden", BooksSchema, Ct), Ct));
        Assert.Null(created[0].Failure);
        Assert.Equal("forbidden", created[1].Failure?.Code);
        Assert.Equal(["studio-books"], (await adminCatalogue.ListAsync(Ct)).Value!.Select(static index => index.Name));

        DocumentActions documents = administrator.ServiceProvider.GetRequiredService<DocumentActions>();
        var indexed = await documents.IndexAsync("studio-books", "one", """{"title":"Fluent pages in practice","id":"one"}""", true, RequestedWriteDurability.Memory, "studio-key-1", Ct);
        Assert.Null(indexed.Failure);
        // Spaces are part of an identifier, so this names another document.
        Assert.Null((await documents.IndexAsync("studio-books", " one", """{"title":"Spaced","id":" one"}""", true, RequestedWriteDurability.Memory, "studio-key-2", Ct)).Failure);
        Assert.Equal(" one", (await documents.GetAsync("studio-books", " one", Ct)).Value?.DocumentId);
        Assert.Null((await documents.DeleteAsync("studio-books", " one", true, "studio-key-3", Ct)).Failure);
        Assert.Null((await documents.GetAsync("studio-books", "one", Ct)).Failure);
        SearchActions search = reader.ServiceProvider.GetRequiredService<SearchActions>();
        var request = SearchActions.Parse("""{ "query": { "kind": "match", "field": "title", "text": "fluent" }, "highlight": { "fields": ["title"] } }""").Value!;
        var found = await search.SearchAsync("studio-books", request, Ct);
        Assert.Null(found.Failure);
        // Highlights come back with Studio's own markers, never the request's or the server's markup.
        string fragment = Assert.Single(Assert.Single(found.Value!.Hits).Highlights!["title"]);
        Assert.Contains(HighlightMarkers.Open + "Fluent" + HighlightMarkers.Close, fragment, StringComparison.Ordinal);
        Assert.DoesNotContain("<", fragment, StringComparison.Ordinal);
        Assert.Equal("forbidden", (await reader.ServiceProvider.GetRequiredService<DocumentActions>().DeleteAsync("studio-books", "one", false, "reader-key", Ct)).Failure?.Code);

        Assert.Equal("confirmation_mismatch", (await adminCatalogue.DeleteAsync("studio-books", "wrong", Ct)).Failure?.Code);
        Assert.Null((await adminCatalogue.DeleteAsync("studio-books", "studio-books", Ct)).Failure);

        // Security administration runs through the same checks.
        SecurityActions adminSecurity = administrator.ServiceProvider.GetRequiredService<SecurityActions>();
        LeanCorpusUserService adminUsers = administrator.ServiceProvider.GetRequiredService<LeanCorpusUserService>();
        SecurityOutcome added = await adminSecurity.RunAsync(() => adminUsers.CreateUserAsync("writer", "studio writer password", LeanCorpusRoles.Operator), static () => "create user writer as Operator", Ct);
        Assert.True(added.Succeeded);
        SecurityOutcome refused = await reader.ServiceProvider.GetRequiredService<SecurityActions>().RunAsync(
            () => Task.FromResult(new SecurityResult(true)), static () => "should not run", Ct);
        Assert.Equal("forbidden", refused.Refusal?.Code);

        // A role change in another session denies the reader's next action.
        Assert.True((await host.WithUsersAsync(users => users.SetRoleAsync("reader", LeanCorpusRoles.Operator))).Succeeded);
        Assert.Equal("session_expired", (await readerCatalogue.ListAsync(Ct)).Failure?.Code);

        AuditLogReader audit = host.Services.GetRequiredService<AuditLogReader>();
        IReadOnlyList<AuditRecord> records = [];
        for (int attempt = 0; attempt < 100 && !records.Any(static record => record.Detail == "create user writer as Operator"); attempt++)
        {
            await Task.Delay(50, Ct);
            records = audit.ReadRecent(100);
        }
        AuditRecord createIndex = Assert.Single(records, static record => record.Operation == "CreateIndex");
        Assert.Equal("studio", createIndex.Transport);
        Assert.Equal(LeanCorpusUser.IdFor("admin"), createIndex.Subject);
        Assert.Contains(records, static record => record.Operation == "DeleteIndex" && record.Transport == "studio" && record.Succeeded);
        AuditRecord securityChange = Assert.Single(records, static record => record.Detail == "create user writer as Operator");
        Assert.Equal("studio", securityChange.Transport);
        Assert.Equal(LeanCorpusUser.IdFor("admin"), securityChange.Subject);
        Assert.DoesNotContain(records, static record => record.Subject == LeanCorpusUser.IdFor("reader") && record.Operation == "CreateIndex");
    }

    private static async Task<AsyncServiceScope> SignedInCircuitAsync(ServerHostScope host, string userName)
    {
        // A Studio connection is one service scope whose authentication state is the signed-in cookie principal.
        AsyncServiceScope scope = host.Services.CreateAsyncScope();
        UserManager<LeanCorpusUser> users = scope.ServiceProvider.GetRequiredService<UserManager<LeanCorpusUser>>();
        LeanCorpusUser user = (await users.FindByNameAsync(userName))!;
        ClaimsPrincipal principal = await scope.ServiceProvider.GetRequiredService<IUserClaimsPrincipalFactory<LeanCorpusUser>>().CreateAsync(user);
        IHostEnvironmentAuthenticationStateProvider state = (IHostEnvironmentAuthenticationStateProvider)scope.ServiceProvider.GetRequiredService<AuthenticationStateProvider>();
        state.SetAuthenticationState(Task.FromResult(new AuthenticationState(principal)));
        return scope;
    }

    [Fact]
    public async Task ASessionCannotMakeChangesForAnotherOrigin()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1, secured: true);
        await host.CreateUserAsync("admin", AdministratorPassword, LeanCorpusRoles.Administrator);
        using HttpClient browser = CreateBrowser(host);
        Assert.Equal(HttpStatusCode.Redirect, await PostSignInAsync(browser, await FormTokenAsync(browser, "/studio/sign-in"), "admin", AdministratorPassword));
        string own = host.Address.GetLeftPart(UriPartial.Authority);
        const string change = "/v1/diagnostics/telemetry:disable";

        // Another port of this host is the same site to a browser, so it sends the cookie.
        Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(browser, change, ("Sec-Fetch-Site", "same-site"), ("Origin", "http://127.0.0.1:9")));
        Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(browser, change, ("Sec-Fetch-Site", "cross-site")));
        // Browsers leave the first header out for plain HTTP addresses other than loopback.
        Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(browser, change, ("Origin", "http://127.0.0.1:9")));
        Assert.Equal(HttpStatusCode.Forbidden, await SendAsync(browser, change, ("Origin", "null")));

        Assert.Equal(HttpStatusCode.OK, await SendAsync(browser, change, ("Sec-Fetch-Site", "same-origin"), ("Origin", own)));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(browser, change, ("Origin", own)));
        Assert.Equal(HttpStatusCode.OK, await SendAsync(browser, change));
        using HttpClient program = host.CreateHttpClient(LeanCorpusRoles.Administrator);
        Assert.Equal(HttpStatusCode.OK, await SendAsync(program, change, ("Sec-Fetch-Site", "cross-site"), ("Origin", "http://127.0.0.1:9")));

        static async Task<HttpStatusCode> SendAsync(HttpClient client, string path, params (string Name, string Value)[] headers)
        {
            using HttpRequestMessage request = new(HttpMethod.Post, path);
            foreach ((string name, string value) in headers)
                request.Headers.TryAddWithoutValidation(name, value);
            using HttpResponseMessage response = await client.SendAsync(request, Ct);
            return response.StatusCode;
        }
    }

    [Fact]
    public async Task ARevokedKeyIsFlushedWithItsDirectory()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1, secured: true);
        (CreatedApiKey? created, _) = host.Security.CreateApiKey("reader", LeanCorpusRoles.Viewer, "test");
        using System.Diagnostics.Activity revocation = new System.Diagnostics.Activity("revocation").SetIdFormat(System.Diagnostics.ActivityIdFormat.W3C).Start();
        int flushed = 0;
        using System.Diagnostics.ActivityListener listener = new()
        {
            ShouldListenTo = static source => source.Name == LeanCorpusTelemetry.InvestigationActivitySourceName,
            Sample = static (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) => System.Diagnostics.ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "leancorpus.store.directory.sync" && activity.TraceId == revocation.TraceId)
                    Interlocked.Increment(ref flushed);
            },
        };
        System.Diagnostics.ActivitySource.AddActivityListener(listener);

        Assert.True(host.Security.RevokeApiKey(created!.Summary.Id).Succeeded);

        Assert.Equal(1, flushed);
    }

    #endregion

    #region Helpers

    private static HttpClient CreateBrowser(ServerHostScope host) => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = true,
        CookieContainer = new CookieContainer()
    })
    { BaseAddress = host.Address };

    private static string LocationOf(ServerHostScope host, HttpResponseMessage response) => new Uri(host.Address, response.Headers.Location!).PathAndQuery;

    private static async Task<string> GetPageAsync(HttpClient browser, string path)
    {
        using HttpResponseMessage response = await browser.GetAsync(path, Ct);
        string body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"GET {path}: {(int)response.StatusCode} {response.Headers.Location} {body}");
        AssertHardened(response);
        return body;
    }

    private static void AssertHardened(HttpResponseMessage response)
    {
        string policy = Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("default-src 'none'", policy, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", policy, StringComparison.Ordinal);
        Assert.Contains("connect-src 'self'", policy, StringComparison.Ordinal);
        Match script = ScriptPolicyPattern().Match(policy);
        Assert.True(script.Success, policy);
        Assert.DoesNotContain("unsafe", script.Value, StringComparison.Ordinal);
        // Fluent UI needs inline styles (ADR-S008); scripts stay limited to same-origin files.
        Assert.Contains("style-src 'self' 'unsafe-inline'", policy, StringComparison.Ordinal);
        Assert.Equal("script-src 'self'", script.Value.TrimEnd(';', ' '));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
    }

    private static async Task<string> FormTokenAsync(HttpClient browser, string formPage)
    {
        Match token = AntiforgeryPattern().Match(await GetPageAsync(browser, formPage));
        Assert.True(token.Success, $"No antiforgery token on {formPage}.");
        return WebUtility.HtmlDecode(token.Groups[1].Value);
    }

    private static async Task<HttpStatusCode> PostSignInAsync(HttpClient browser, string token, string userName, string password)
    {
        using HttpResponseMessage response = await browser.PostAsync("/studio/sign-in", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Input.UserName"] = userName,
            ["Input.Password"] = password,
            ["_handler"] = "sign-in",
            ["__RequestVerificationToken"] = token,
        }), Ct);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            Assert.Contains("Too many sign-in attempts", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        return response.StatusCode;
    }

    private static async Task<string> SubmitAsync(HttpClient browser, string formPage, string action, string form, Dictionary<string, string> fields, HttpStatusCode expected, string? expectText = null)
    {
        using HttpResponseMessage response = await PostFormAsync(browser, formPage, action, form, fields, expected);
        string body = await response.Content.ReadAsStringAsync(Ct);
        if (expectText is not null)
            Assert.True(body.Contains(expectText, StringComparison.Ordinal), $"POST {action}: '{expectText}' not found in {body}");
        return body;
    }

    private static async Task<HttpResponseMessage> PostFormAsync(HttpClient browser, string formPage, string action, string form, Dictionary<string, string> fields, HttpStatusCode expected)
    {
        fields["__RequestVerificationToken"] = await FormTokenAsync(browser, formPage);
        fields["_handler"] = form;
        HttpResponseMessage response = await browser.PostAsync(action, new FormUrlEncodedContent(fields), Ct);
        if (response.StatusCode != expected)
        {
            string body = await response.Content.ReadAsStringAsync(Ct);
            response.Dispose();
            Assert.Fail($"POST {action}: expected {(int)expected}, got {(int)response.StatusCode} {response.Headers.Location}: {body}");
        }
        return response;
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex AntiforgeryPattern();

    [GeneratedRegex("script-src [^;]*")]
    private static partial Regex ScriptPolicyPattern();

    #endregion
}
