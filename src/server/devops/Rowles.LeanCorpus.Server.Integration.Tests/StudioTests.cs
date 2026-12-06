using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Rowles.LeanCorpus.Server.Security;

namespace Rowles.LeanCorpus.Server.Integration.Tests;

[Area(TestArea.Server)]
public sealed partial class StudioTests
{
    private const string AdministratorPassword = "studio administrator password";
    private const string ViewerPassword = "studio viewer password";

    [Fact]
    public async Task StudioRequiresSignInWhileTheApiAnswersWithStatusCodes()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1, secured: true);
        using HttpClient browser = CreateBrowser(host);

        using HttpResponseMessage overview = await browser.GetAsync("/studio", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, overview.StatusCode);
        Assert.StartsWith("/studio/sign-in", overview.Headers.Location!.PathAndQuery, StringComparison.Ordinal);

        using HttpResponseMessage indices = await browser.GetAsync("/studio/indices", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, indices.StatusCode);

        using HttpResponseMessage api = await browser.GetAsync("/v1/indices", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, api.StatusCode);

        string signIn = await GetPageAsync(browser, "/studio/sign-in");
        Assert.Contains("No users exist yet", signIn, StringComparison.Ordinal);

        string? token = host.Security.IssueSetupToken();
        Assert.NotNull(token);
        await SubmitAsync(browser, "/studio/setup?token=" + token, "/studio/setup", new()
        {
            ["Token"] = "wrong-token",
            ["UserName"] = "admin",
            ["Password"] = AdministratorPassword,
            ["ConfirmPassword"] = AdministratorPassword
        }, HttpStatusCode.OK);
        Assert.False(host.Security.HasUsers);
    }

    [Fact]
    public async Task AdministratorCanSetUpManageIndicesKeysUsersAndReadTheAudit()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1, secured: true);
        using HttpClient browser = CreateBrowser(host);
        string token = host.Security.IssueSetupToken()!;

        using HttpResponseMessage setup = await PostFormAsync(browser, "/studio/setup?token=" + token, "/studio/setup", new()
        {
            ["Token"] = token,
            ["UserName"] = "admin",
            ["Password"] = AdministratorPassword,
            ["ConfirmPassword"] = AdministratorPassword
        }, HttpStatusCode.Redirect);
        Assert.Equal("/studio", setup.Headers.Location!.OriginalString);
        Assert.False(host.Security.IsSetupPending);
        Assert.Contains("Server overview", await GetPageAsync(browser, "/studio"), StringComparison.Ordinal);

        using HttpResponseMessage created = await PostFormAsync(browser, "/studio/indices", "/studio/indices?handler=Create", new()
        {
            ["NewIndexName"] = "studio-books",
            ["SchemaJson"] = """{"fields":[{"name":"title","type":0,"indexed":true,"stored":true,"analyser":"standard"},{"name":"id","type":1,"indexed":true,"stored":true}],"analysis":{}}"""
        }, HttpStatusCode.Redirect);
        Assert.Equal("/studio/indices/Details/studio-books", created.Headers.Location!.OriginalString);
        Assert.Contains("studio-books", await GetPageAsync(browser, "/studio/indices"), StringComparison.Ordinal);

        await SubmitAsync(browser, "/studio/indices/Documents/studio-books", "/studio/indices/Documents/studio-books", new()
        {
            ["DocumentId"] = "one",
            ["DocumentJson"] = """{"title":"Razor pages in practice","id":"one"}"""
        }, HttpStatusCode.OK, expectText: "Indexed document one.");
        await SubmitAsync(browser, "/studio/indices/Query/studio-books", "/studio/indices/Query/studio-books", new()
        {
            ["QueryJson"] = """{"kind":"term","field":"id","value":"one"}""",
            ["Size"] = "5",
            ["ExplainDocumentId"] = "one"
        }, HttpStatusCode.OK, expectText: "Explanation");
        await SubmitAsync(browser, "/studio/indices/Details/studio-books", "/studio/indices/Details/studio-books?op=forcemerge&handler=Run", new()
        {
            ["maxSegments"] = "1"
        }, HttpStatusCode.OK, expectText: "forcemerge on studio-books");

        string keysPage = await SubmitAsync(browser, "/studio/api-keys", "/studio/api-keys?handler=Create", new()
        {
            ["name"] = "ingest",
            ["role"] = LeanCorpusRoles.Operator
        }, HttpStatusCode.OK);
        string key = ApiKeyPattern().Match(keysPage).Value;
        Assert.NotEmpty(key);
        Assert.DoesNotContain(key, await GetPageAsync(browser, "/studio/api-keys"), StringComparison.Ordinal);
        using (HttpClient application = host.CreateHttpClient())
        {
            application.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", "ApiKey " + key);
            using HttpResponseMessage list = await application.GetAsync("/v1/indices", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        }

        await SubmitAsync(browser, "/studio/users", "/studio/users?handler=Create", new()
        {
            ["userName"] = "reader",
            ["password"] = ViewerPassword,
            ["role"] = LeanCorpusRoles.Viewer
        }, HttpStatusCode.OK, expectText: "Created user reader.");
        await SubmitAsync(browser, "/studio/users", "/studio/users?handler=Delete", new() { ["userName"] = "admin" }, HttpStatusCode.OK,
            expectText: "admin");
        Assert.Equal(2, host.Security.ListUsers().Count);

        await SubmitAsync(browser, "/studio/indices/Details/studio-books", "/studio/indices/Details/studio-books?handler=Delete", new()
        {
            ["confirmName"] = "wrong"
        }, HttpStatusCode.OK, expectText: "Type the index name exactly");
        await SubmitAsync(browser, "/studio/indices/Details/studio-books", "/studio/indices/Details/studio-books?handler=Delete", new()
        {
            ["confirmName"] = "studio-books"
        }, HttpStatusCode.Redirect);

        string audit = string.Empty;
        for (int attempt = 0; attempt < 50 && !audit.Contains("DeleteIndex", StringComparison.Ordinal); attempt++)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
            audit = await GetPageAsync(browser, "/studio/audit");
        }
        Assert.Contains("first administrator setup", audit, StringComparison.Ordinal);
        Assert.Contains("create API key", audit, StringComparison.Ordinal);
        Assert.Contains("CreateIndex", audit, StringComparison.Ordinal);
        Assert.Contains("DeleteIndex", audit, StringComparison.Ordinal);
        Assert.Contains("studio", audit, StringComparison.Ordinal);
        Assert.DoesNotContain(key, audit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ViewersCannotReachAdministrationPagesOrActions()
    {
        await using ServerHostScope host = await ServerHostScope.StartAsync(HttpProtocols.Http1, secured: true);
        await host.CreateUserAsync("admin", AdministratorPassword, LeanCorpusRoles.Administrator);
        await host.CreateUserAsync("reader", ViewerPassword, LeanCorpusRoles.Viewer);
        using HttpClient browser = CreateBrowser(host);

        await SubmitAsync(browser, "/studio/sign-in", "/studio/sign-in", new() { ["UserName"] = "reader", ["Password"] = "not the password" },
            HttpStatusCode.OK, expectText: "incorrect");
        using HttpResponseMessage signedIn = await PostFormAsync(browser, "/studio/sign-in", "/studio/sign-in",
            new() { ["UserName"] = "reader", ["Password"] = ViewerPassword, ["ReturnUrl"] = "https://evil.example/" }, HttpStatusCode.Redirect);
        Assert.Equal("/studio", signedIn.Headers.Location!.OriginalString);

        string overview = await GetPageAsync(browser, "/studio");
        Assert.DoesNotContain("/studio/users", overview, StringComparison.Ordinal);
        string indices = await GetPageAsync(browser, "/studio/indices");
        Assert.DoesNotContain("Create index", indices, StringComparison.Ordinal);

        foreach (string page in new[] { "/studio/users", "/studio/api-keys", "/studio/audit" })
        {
            using HttpResponseMessage denied = await browser.GetAsync(page, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Redirect, denied.StatusCode);
            Assert.StartsWith("/studio/denied", denied.Headers.Location!.PathAndQuery, StringComparison.Ordinal);
        }

        using HttpResponseMessage create = await PostFormAsync(browser, "/studio/indices", "/studio/indices?handler=Create", new()
        {
            ["NewIndexName"] = "forbidden",
            ["SchemaJson"] = """{"fields":[],"analysis":{}}"""
        }, HttpStatusCode.Redirect);
        Assert.StartsWith("/studio/denied", create.Headers.Location!.PathAndQuery, StringComparison.Ordinal);
        Assert.Empty((await host.Services.GetRequiredService<Rowles.LeanCorpus.Server.Abstractions.Services.IIndexService>().ListAsync(TestContext.Current.CancellationToken)).Value ?? []);

        Assert.True((await host.WithUsersAsync(users => users.SetRoleAsync("reader", LeanCorpusRoles.Operator))).Succeeded);
        using HttpResponseMessage expired = await browser.GetAsync("/studio", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Redirect, expired.StatusCode);
        Assert.StartsWith("/studio/sign-in", expired.Headers.Location!.PathAndQuery, StringComparison.Ordinal);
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
        string token = await SignInTokenAsync(browser);
        HttpStatusCode[] statuses = await Task.WhenAll(Enumerable.Range(0, 8).Select(attempt =>
            PostSignInAsync(browser, token, $"guess-{attempt}", "not the password")));
        Assert.Equal(3, statuses.Count(status => status == HttpStatusCode.OK));
        Assert.Equal(5, statuses.Count(status => status == HttpStatusCode.TooManyRequests));

        // Refused before the password is checked: the right password is refused too, and no account is locked.
        Assert.Equal(HttpStatusCode.TooManyRequests, await PostSignInAsync(browser, token, "admin", AdministratorPassword));
        Assert.False(Assert.Single(host.Security.ListUsers()).IsLockedOut);
    }

    private static async Task<string> SignInTokenAsync(HttpClient browser)
    {
        using HttpResponseMessage form = await browser.GetAsync("/studio/sign-in", TestContext.Current.CancellationToken);
        Match token = AntiforgeryPattern().Match(await form.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.True(token.Success, "No antiforgery token on the sign-in page.");
        return WebUtility.HtmlDecode(token.Groups[1].Value);
    }

    private static async Task<HttpStatusCode> PostSignInAsync(HttpClient browser, string token, string userName, string password)
    {
        using HttpResponseMessage response = await browser.PostAsync("/studio/sign-in", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["UserName"] = userName,
            ["Password"] = password,
            ["__RequestVerificationToken"] = token,
        }), TestContext.Current.CancellationToken);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            Assert.Contains("Too many sign-in attempts", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken), StringComparison.Ordinal);
        return response.StatusCode;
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
                    await SubmitAsync(browser, "/studio/sign-in", "/studio/sign-in", new() { ["UserName"] = "admin", ["Password"] = "not the password" }, HttpStatusCode.OK);
                await SubmitAsync(browser, "/studio/sign-in", "/studio/sign-in", new() { ["UserName"] = "admin", ["Password"] = AdministratorPassword },
                    HttpStatusCode.OK, expectText: "temporarily locked");
                Assert.True(Assert.Single(host.Security.ListUsers()).IsLockedOut);

                // An administrator password reset clears the lockout.
                Assert.True((await host.WithUsersAsync(users => users.SetPasswordAsync("admin", "a replacement password"))).Succeeded);
                Assert.False(Assert.Single(host.Security.ListUsers()).IsLockedOut);
                using (HttpResponseMessage signedIn = await PostFormAsync(browser, "/studio/sign-in", "/studio/sign-in",
                    new() { ["UserName"] = "ADMIN", ["Password"] = "a replacement password" }, HttpStatusCode.Redirect))
                    Assert.Equal("/studio", signedIn.Headers.Location!.OriginalString);
                Assert.Contains("Server overview", await GetPageAsync(browser, "/studio"), StringComparison.Ordinal);

                // Identity's security stamp ends the session on the next request after a password change.
                Assert.True((await host.WithUsersAsync(users => users.SetPasswordAsync("admin", "a third long password"))).Succeeded);
                using HttpResponseMessage expired = await browser.GetAsync("/studio", TestContext.Current.CancellationToken);
                Assert.Equal(HttpStatusCode.Redirect, expired.StatusCode);
                Assert.StartsWith("/studio/sign-in", expired.Headers.Location!.PathAndQuery, StringComparison.Ordinal);

                string store = await File.ReadAllTextAsync(host.Security.StorePath, TestContext.Current.CancellationToken);
                Assert.DoesNotContain("a third long password", store, StringComparison.Ordinal);
                Assert.Contains("\"passwordHash\": \"AQAAAA", store, StringComparison.Ordinal);
            }

            // Users persist across restarts.
            await using (ServerHostScope reopened = await ServerHostScope.StartAsync(HttpProtocols.Http1, dataRoot: root, secured: true))
            {
                using HttpClient browser = CreateBrowser(reopened);
                await PostFormAsync(browser, "/studio/sign-in", "/studio/sign-in",
                    new() { ["UserName"] = "admin", ["Password"] = "a third long password" }, HttpStatusCode.Redirect);
            }
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static HttpClient CreateBrowser(ServerHostScope host) => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = true,
        CookieContainer = new CookieContainer()
    })
    { BaseAddress = host.Address };

    private static async Task<string> GetPageAsync(HttpClient browser, string path)
    {
        using HttpResponseMessage response = await browser.GetAsync(path, TestContext.Current.CancellationToken);
        string body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"GET {path}: {(int)response.StatusCode} {response.Headers.Location} {body}");
        // Every Studio and Admin UI page carries the hardening headers; Studio ships no script.
        string policy = Assert.Single(response.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("default-src 'none'", policy, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors 'none'", policy, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-inline", policy, StringComparison.Ordinal);
        string nonce = NoncePattern().Match(policy).Groups[1].Value;
        Assert.NotEmpty(nonce);
        Assert.Contains($"<style nonce=\"{nonce}\">", body, StringComparison.Ordinal);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("DENY", Assert.Single(response.Headers.GetValues("X-Frame-Options")));
        Assert.DoesNotContain("<script", body, StringComparison.OrdinalIgnoreCase);
        return body;
    }

    private static async Task<string> SubmitAsync(HttpClient browser, string formPage, string action, Dictionary<string, string> fields, HttpStatusCode expected, string? expectText = null)
    {
        using HttpResponseMessage response = await PostFormAsync(browser, formPage, action, fields, expected);
        string body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        if (expectText is not null)
            Assert.True(body.Contains(expectText, StringComparison.Ordinal), $"POST {action}: '{expectText}' not found in {body}");
        return body;
    }

    private static async Task<HttpResponseMessage> PostFormAsync(HttpClient browser, string formPage, string action, Dictionary<string, string> fields, HttpStatusCode expected)
    {
        string page = await GetPageAsync(browser, formPage);
        Match token = AntiforgeryPattern().Match(page);
        Assert.True(token.Success, $"No antiforgery token on {formPage}.");
        fields["__RequestVerificationToken"] = WebUtility.HtmlDecode(token.Groups[1].Value);
        HttpResponseMessage response = await browser.PostAsync(action, new FormUrlEncodedContent(fields), TestContext.Current.CancellationToken);
        if (response.StatusCode != expected)
        {
            string body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            response.Dispose();
            Assert.Fail($"POST {action}: expected {(int)expected}, got {(int)response.StatusCode} {response.Headers.Location}: {body}");
        }
        return response;
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
    private static partial Regex AntiforgeryPattern();

    [GeneratedRegex("lcs_[0-9a-f]{12}_[A-Za-z0-9_-]{20,}")]
    private static partial Regex ApiKeyPattern();

    [GeneratedRegex("style-src 'nonce-([0-9a-f]{32})'")]
    private static partial Regex NoncePattern();
}
