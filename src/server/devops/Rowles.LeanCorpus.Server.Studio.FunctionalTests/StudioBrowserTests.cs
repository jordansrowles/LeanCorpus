using Microsoft.Playwright;

namespace Rowles.LeanCorpus.Server.Studio.FunctionalTests;

[Area(TestArea.Functional)]
[Collection(StudioBrowserTestCollection.Name)]
public sealed class StudioBrowserTests
{
    private const string BooksSchema = """{"fields":[{"name":"title","type":0,"indexed":true,"stored":true,"analyser":"standard"},{"name":"id","type":1,"indexed":true,"stored":true}],"analysis":{}}""";

    #region Content Security Policy

    [Theory]
    [InlineData("chromium")]
    [InlineData("firefox")]
    public async Task EveryStudioPageRunsUnderTheEnforcedPolicyWithoutViolations(string engine)
    {
        await using StudioBrowserHost host = await StudioBrowserHost.StartAsync();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright[engine].LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        await using StudioPage page = await host.SignInAsync(browser, "admin", StudioBrowserHost.AdministratorPassword);

        await CreateIndexAsync(page, "books");

        foreach (string address in new[] { "studio/indices/books", "studio/indices/books/documents", "studio/indices/books/search", "studio/indices/books/maintenance", "studio/users", "studio/api-keys", "studio/audit", "studio" })
            await page.GotoAsync(address);

        await page.Page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(AppContext.BaseDirectory, $"studio-overview-{engine}.png"), FullPage = true });
        await page.AssertCleanAsync();
    }

    #endregion

    #region Callers and sessions

    [Fact]
    public async Task ConcurrentRoleSessionsSeeOnlyWhatTheirRolesAllow()
    {
        await using StudioBrowserHost host = await StudioBrowserHost.StartAsync();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        await using StudioPage administrator = await host.SignInAsync(browser, "admin", StudioBrowserHost.AdministratorPassword);
        await using StudioPage viewer = await host.SignInAsync(browser, "viewer", StudioBrowserHost.ViewerPassword);

        await CreateIndexAsync(administrator, "shared");
        await viewer.GotoAsync("studio/indices");
        await Assertions.Expect(viewer.Page.GetByRole(AriaRole.Link, new() { Name = "shared", Exact = true }).First).ToBeVisibleAsync();
        Assert.Equal(0, await viewer.Page.Locator("[data-action='create-index']").CountAsync());
        Assert.Equal(0, await viewer.Page.GetByRole(AriaRole.Link, new() { Name = "Users" }).CountAsync());

        await viewer.GotoAsync("studio/indices/shared/maintenance");
        await Assertions.Expect(viewer.Page.Locator("[data-section-unavailable='maintenance']")).ToBeVisibleAsync();
        Assert.Equal(0, await viewer.Page.Locator("[data-action='commit']").CountAsync());
        await viewer.GotoAsync("studio/indices/shared/documents");
        Assert.Equal(0, await viewer.Page.Locator("[data-action='index-document']").CountAsync());

        await administrator.GotoAsync("studio/indices/shared/maintenance");
        await administrator.Page.Locator("[data-action='commit']").ClickAsync();
        await Assertions.Expect(administrator.Page.Locator("[data-status='success']").Filter(new() { HasText = "shared" })).ToBeVisibleAsync();

        await administrator.AssertCleanAsync();
        await viewer.AssertCleanAsync();
    }

    [Fact]
    public async Task ARoleChangeInAnotherSessionDeniesTheNextAction()
    {
        await using StudioBrowserHost host = await StudioBrowserHost.StartAsync();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        await using StudioPage administrator = await host.SignInAsync(browser, "admin", StudioBrowserHost.AdministratorPassword);
        await CreateIndexAsync(administrator, "revocable");
        await using StudioPage operatorPage = await host.SignInAsync(browser, "operator", StudioBrowserHost.OperatorPassword);
        await operatorPage.GotoAsync("studio/indices/revocable/maintenance");

        Assert.True((await host.WithUsersAsync(users => users.SetRoleAsync("operator", "Viewer"))).Succeeded);
        await operatorPage.Page.Locator("[data-action='refresh']").ClickAsync();

        await Assertions.Expect(operatorPage.Page.Locator("[data-failure-code='session_expired']")).ToBeVisibleAsync();
        await operatorPage.AssertCleanAsync();
    }

    #endregion

    #region Rendering

    [Fact]
    public async Task HostileDocumentTextIsShownAsTextAndNeverRunsAsMarkup()
    {
        const string hostileId = "<img src=x onerror=window.__pwned=1>";
        const string hostileTitle = "kettle <script>window.__pwned=2</script> <b>bold</b>";
        await using StudioBrowserHost host = await StudioBrowserHost.StartAsync();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        await using StudioPage page = await host.SignInAsync(browser, "admin", StudioBrowserHost.AdministratorPassword);
        await CreateIndexAsync(page, "hostile");

        await page.GotoAsync("studio/indices/hostile/documents");
        await Field(page, "write-id").FillAsync(hostileId);
        await Field(page, "write-json").FillAsync(System.Text.Json.JsonSerializer.Serialize(new { title = hostileTitle, id = "x" }));
        await page.Page.Locator("[data-action='index-document']").ClickAsync();
        await Assertions.Expect(page.Page.Locator("[data-status='success']")).ToBeVisibleAsync();

        await page.GotoAsync("studio/indices/hostile/search");
        await Field(page, "search-request").FillAsync("""{ "query": { "kind": "match", "field": "title", "text": "kettle bold" }, "highlight": { "fields": ["title"] }, "size": 10 }""");
        await page.Page.Locator("[data-action='search']").ClickAsync();
        ILocator hit = page.Page.Locator(".lc-hit").First;
        await Assertions.Expect(hit).ToBeVisibleAsync();

        Assert.Equal(hostileId, await hit.Locator(".lc-hit-id").InnerTextAsync());
        Assert.Equal(0, await page.Page.Locator(".lc-hits img, .lc-hits script, .lc-hits b").CountAsync());
        Assert.True(await hit.Locator("mark").CountAsync() > 0, "The highlight markers were not turned into marks.");
        Assert.Contains("<script>", await hit.Locator(".lc-highlights").InnerTextAsync(), StringComparison.Ordinal);
        Assert.Null(await page.Page.EvaluateAsync<int?>("() => window.__pwned ?? null"));
        await page.AssertCleanAsync();
    }

    [Fact]
    public async Task PhoneWidthPagesDoNotScrollSideways()
    {
        await using StudioBrowserHost host = await StudioBrowserHost.StartAsync();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        await using StudioPage page = await host.SignInAsync(browser, "admin", StudioBrowserHost.AdministratorPassword, new ViewportSize { Width = 390, Height = 844 });
        await CreateIndexAsync(page, "a-rather-long-index-name-for-a-phone-screen");

        foreach (string address in new[] { "studio", "studio/indices", "studio/indices/a-rather-long-index-name-for-a-phone-screen", "studio/indices/a-rather-long-index-name-for-a-phone-screen/search", "studio/users", "studio/api-keys", "studio/audit" })
        {
            await page.GotoAsync(address);
            int overflow = await page.Page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
            Assert.True(overflow <= 0, $"{address} scrolls sideways by {overflow}px at phone width.");
        }
        await page.Page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(AppContext.BaseDirectory, "studio-phone.png"), FullPage = true });
        await page.AssertCleanAsync();
    }

    #endregion

    private static ILocator Field(StudioPage page, string name) =>
        page.Page.Locator($"[data-field='{name}'] input, [data-field='{name}'] textarea, input[data-field='{name}'], textarea[data-field='{name}']").First;

    private static async Task CreateIndexAsync(StudioPage page, string name)
    {
        await page.GotoAsync("studio/indices");
        await page.Page.Locator("[data-action='create-index']").ClickAsync();
        await Field(page, "index-name").FillAsync(name);
        await Field(page, "index-schema").FillAsync(BooksSchema);
        await page.Page.Locator("[data-action='confirm-create']").ClickAsync();
        await page.Page.WaitForURLAsync(url => new Uri(url).AbsolutePath == "/studio/indices/" + name);
        await page.WaitForInteractiveAsync();
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class StudioBrowserTestCollection
{
    public const string Name = "Studio browser tests";
}
