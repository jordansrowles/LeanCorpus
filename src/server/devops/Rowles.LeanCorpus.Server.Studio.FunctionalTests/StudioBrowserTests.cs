using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Rowles.LeanCorpus.Server.AdminUI;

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

        foreach (string address in new[] { "studio/indices/books", "studio/indices/books/documents", "studio/indices/books/search", "studio/indices/books/schema", "studio/indices/books/analysis", "studio/indices/books/inspector", "studio/indices/books/maintenance", "studio/aliases", "studio/operations", "studio/telemetry", "studio/diagnostics", "studio/users", "studio/api-keys", "studio/audit", "studio" })
        {
            await page.GotoAsync(address);
            await SaveScreenshotAsync(page, engine, address);
        }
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
        // Operators follow operations but cannot start them, so Studio offers them no start controls.
        await operatorPage.GotoAsync("studio/operations");
        await Assertions.Expect(operatorPage.Page.Locator("[data-role='operations-read-only']")).ToBeVisibleAsync();
        await Assertions.Expect(operatorPage.Page.Locator("[data-workbench='operations']")).ToHaveCountAsync(0);
        await operatorPage.GotoAsync("studio/indices/revocable/maintenance");

        Assert.True((await host.WithUsersAsync(users => users.SetRoleAsync("operator", "Viewer"))).Succeeded);
        await operatorPage.Page.Locator("[data-action='refresh']").ClickAsync();

        await Assertions.Expect(operatorPage.Page.Locator("[data-failure-code='session_expired']")).ToBeVisibleAsync();
        await Assertions.Expect(operatorPage.Page.Locator("[data-failure-code='session_expired']")).ToContainTextAsync("Sign in again");
        await operatorPage.AssertCleanAsync();
    }

    [Fact]
    public async Task ARefusedRoleChangeShowsTheRoleTheUserStillHas()
    {
        await using StudioBrowserHost host = await StudioBrowserHost.StartAsync();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        await using StudioPage page = await host.SignInAsync(browser, "admin", StudioBrowserHost.AdministratorPassword);

        await page.GotoAsync("studio/users");
        await page.Page.Locator("#role-viewer").SelectOptionAsync("Operator");
        await Assertions.Expect(page.Page.Locator("[data-status='success']")).ToContainTextAsync("viewer is now Operator");
        await Assertions.Expect(page.Page.Locator("#role-viewer")).ToHaveValueAsync("Operator");

        // The only administrator cannot be demoted.
        await page.Page.Locator("#role-admin").SelectOptionAsync("Viewer");
        await Assertions.Expect(page.Page.Locator("[data-failure='users']")).ToBeVisibleAsync();
        await Assertions.Expect(page.Page.Locator("#role-admin")).ToHaveValueAsync("Administrator");
        await page.AssertCleanAsync();
    }

    #endregion

    #region Data and operations

    [Fact]
    public async Task IndexToolsRunAgainstTheServerAndShowTheirResponses()
    {
        await using StudioBrowserHost host = await StudioBrowserHost.StartAsync();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        await using StudioPage page = await host.SignInAsync(browser, "admin", StudioBrowserHost.AdministratorPassword);
        await CreateIndexAsync(page, "tools");

        await page.GotoAsync("studio/indices/tools/documents");
        string ndjson = string.Join('\n', Enumerable.Range(1, 1203).Select(static i => $$"""{"id":"doc-{{i}}","title":"kettle number {{i}}"}"""));
        // A file of exactly the limit is accepted, and one byte more is not.
        host.Services.GetRequiredService<LeanCorpusAdminUIOptions>().MaximumImportBytes = System.Text.Encoding.UTF8.GetByteCount(ndjson);
        await page.Page.Locator("[data-field='import-file']").SetInputFilesAsync(new FilePayload { Name = "larger.ndjson", MimeType = "application/x-ndjson", Buffer = System.Text.Encoding.UTF8.GetBytes(ndjson + "\n") });
        await Assertions.Expect(page.Page.GetByText("Split it and import each part")).ToBeVisibleAsync();
        await page.Page.Locator("[data-field='import-file']").SetInputFilesAsync(new FilePayload { Name = "books.ndjson", MimeType = "application/x-ndjson", Buffer = System.Text.Encoding.UTF8.GetBytes(ndjson) });
        await Assertions.Expect(page.Page.GetByText("Split it and import each part")).ToHaveCountAsync(0);
        await page.Page.Locator("[data-field='import-refresh']").ClickAsync();
        await page.Page.Locator("[data-action='import']").ClickAsync();
        await Assertions.Expect(page.Page.Locator("[data-status='success']").Filter(new() { HasText = "1,203 documents in 13 batches" })).ToBeVisibleAsync();

        await RunToolAsync(page, "documents", "delete-preview", """{ "query": { "kind": "term", "field": "id", "value": "doc-7" } }""");
        await Assertions.Expect(page.Page.Locator("[data-workbench='documents'] .lc-json")).ToContainTextAsync("\"count\": 1");

        await page.GotoAsync("studio/indices/tools/schema");
        await RunToolAsync(page, "schema", "check-schema", null);

        await page.GotoAsync("studio/indices/tools/analysis");
        await RunToolAsync(page, "analysis", "analyse", null);
        await Assertions.Expect(page.Page.Locator("[data-workbench='analysis'] .lc-json")).ToContainTextAsync("quick");

        await page.GotoAsync("studio/indices/tools/inspector");
        await RunToolAsync(page, "inspector", "field-statistics", null);
        await Assertions.Expect(page.Page.Locator("[data-workbench='inspector'] .lc-json")).ToContainTextAsync("title");

        await page.GotoAsync("studio/aliases");
        await RunToolAsync(page, "aliases", "update-aliases", """{ "actions": [ { "kind": "Add", "alias": "current", "indexName": "tools" } ] }""", confirm: true);
        await RunToolAsync(page, "aliases", "list-aliases", null);
        await Assertions.Expect(page.Page.Locator("[data-workbench='aliases'] .lc-json")).ToContainTextAsync("current");

        // The settings view shows the limits this host was configured with.
        await page.GotoAsync("studio/diagnostics");
        await Assertions.Expect(page.Page.Locator("[data-limit='MaximumBulkOperations'] td").Last).ToHaveTextAsync("100");

        await page.AssertCleanAsync();
    }

    [Fact]
    public async Task AnImportKeepsItsIndexWhenThePageMovesToAnother()
    {
        await using StudioBrowserHost host = await StudioBrowserHost.StartAsync();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        await using StudioPage page = await host.SignInAsync(browser, "admin", StudioBrowserHost.AdministratorPassword);
        await CreateIndexAsync(page, "first");
        await CreateIndexAsync(page, "second");

        await page.GotoAsync("studio/indices/first/documents");
        string ndjson = string.Join('\n', Enumerable.Range(1, 6_000).Select(static i => $$"""{"id":"doc-{{i}}","title":"kettle number {{i}}"}"""));
        await page.Page.Locator("[data-field='import-file']").SetInputFilesAsync(new FilePayload { Name = "books.ndjson", MimeType = "application/x-ndjson", Buffer = System.Text.Encoding.UTF8.GetBytes(ndjson) });
        await page.Page.Locator("[data-field='import-refresh']").ClickAsync();
        await page.Page.Locator("[data-action='import']").ClickAsync();
        await Assertions.Expect(page.Page.Locator("[data-import-progress]")).ToBeVisibleAsync();
        await page.Page.EvaluateAsync("() => Blazor.navigateTo('/studio/indices/second/documents')");
        await page.Page.WaitForURLAsync(url => new Uri(url).AbsolutePath == "/studio/indices/second/documents");
        await Assertions.Expect(page.Page.Locator("[data-action='cancel-import']")).ToBeVisibleAsync();
        await Assertions.Expect(page.Page.Locator("[data-status='success']").Filter(new() { HasText = "6,000 documents in 60 batches into first" })).ToBeVisibleAsync(new() { Timeout = 60_000 });

        await RunToolAsync(page, "documents", "delete-preview", """{ "query": { "kind": "matchAll" } }""");
        await Assertions.Expect(page.Page.Locator("[data-workbench='documents'] .lc-json")).ToContainTextAsync("\"count\": 0");
        await page.AssertCleanAsync();
    }

    [Fact]
    public async Task AStartedOperationIsFollowedLiveToItsEnd()
    {
        await using StudioBrowserHost host = await StudioBrowserHost.StartAsync();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        await using StudioPage page = await host.SignInAsync(browser, "admin", StudioBrowserHost.AdministratorPassword);
        await CreateIndexAsync(page, "kept");

        await page.GotoAsync("studio/operations");
        await RunToolAsync(page, "operations", "start-force-merge", """{ "indexName": "kept", "maxSegments": 1 }""", confirm: true);
        await Assertions.Expect(page.Page.Locator("[data-workbench='operations'] [data-status='success']")).ToContainTextAsync("started as operation");
        await page.Page.Locator("[data-action='list-operations']").ClickAsync();
        await page.Page.Locator("[data-operation] .lc-link-button").First.ClickAsync();
        ILocator watched = page.Page.Locator("[data-watched]");
        await Assertions.Expect(watched.Locator(".lc-state[data-state='Succeeded']")).ToBeVisibleAsync(new() { Timeout = 30_000 });

        await page.GotoAsync("studio/diagnostics");
        await RunToolAsync(page, "diagnostics", "capabilities", null);
        await Assertions.Expect(page.Page.Locator("[data-workbench='diagnostics'] .lc-json")).ToContainTextAsync("analysers");
        await page.AssertCleanAsync();
    }

    [Fact]
    public async Task AViewerIsOfferedOnlyReadingTools()
    {
        await using StudioBrowserHost host = await StudioBrowserHost.StartAsync();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        await using StudioPage administrator = await host.SignInAsync(browser, "admin", StudioBrowserHost.AdministratorPassword);
        await CreateIndexAsync(administrator, "read-only");
        await using StudioPage viewer = await host.SignInAsync(browser, "viewer", StudioBrowserHost.ViewerPassword);

        await viewer.GotoAsync("studio/indices/read-only/documents");
        await Assertions.Expect(viewer.Page.Locator("[data-tool='multi-get']")).ToBeVisibleAsync();
        Assert.Equal(0, await viewer.Page.Locator("[data-tool='delete-by-query'], [data-tool='bulk'], [data-action='import']").CountAsync());
        await viewer.GotoAsync("studio/indices/read-only/schema");
        await Assertions.Expect(viewer.Page.Locator("[data-tool='check-schema']")).ToBeVisibleAsync();
        Assert.Equal(0, await viewer.Page.Locator("[data-tool='update-schema'], [data-tool='update-settings']").CountAsync());
        await viewer.GotoAsync("studio/aliases");
        Assert.Equal(0, await viewer.Page.Locator("[data-tool='update-aliases']").CountAsync());
        Assert.Equal(0, await viewer.Page.GetByRole(AriaRole.Link, new() { Name = "Operations" }).CountAsync());
        Assert.Equal(0, await viewer.Page.GetByRole(AriaRole.Link, new() { Name = "Diagnostics" }).CountAsync());
        await viewer.AssertCleanAsync();
    }

    #endregion

    #region Telemetry

    [Fact]
    public async Task TelemetryIsSwitchedOnByAnAdministratorAndReadByAnOperator()
    {
        await using StudioBrowserHost host = await StudioBrowserHost.StartAsync(static options => options.TelemetryInterval = TimeSpan.FromSeconds(1));
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        await using StudioPage administrator = await host.SignInAsync(browser, "admin", StudioBrowserHost.AdministratorPassword);
        await using StudioPage @operator = await host.SignInAsync(browser, "operator", StudioBrowserHost.OperatorPassword);
        await using StudioPage viewer = await host.SignInAsync(browser, "viewer", StudioBrowserHost.ViewerPassword);

        await viewer.GotoAsync("studio");
        Assert.Equal(0, await viewer.Page.GetByRole(AriaRole.Link, new() { Name = "Telemetry" }).CountAsync());

        await @operator.GotoAsync("studio/telemetry");
        await Assertions.Expect(@operator.Page.Locator("[data-telemetry='off']")).ToContainTextAsync("Telemetry not enabled");
        Assert.Equal(0, await @operator.Page.Locator("[data-action='enable-telemetry']").CountAsync());

        await administrator.GotoAsync("studio/telemetry");
        await administrator.Page.Locator("[data-action='enable-telemetry']").ClickAsync();
        await Assertions.Expect(administrator.Page.Locator("[data-telemetry='on']")).ToContainTextAsync("Collecting since");
        await CreateIndexAsync(administrator, "measured");

        // Readings appear once an interval closes; reload until the operator's view shows the index creation.
        ILocator created = @operator.Page.Locator("[data-table='operations'] tr[data-row='CreateIndex']");
        for (int attempt = 0; attempt < 20 && await created.CountAsync() == 0; attempt++)
        {
            await Task.Delay(500, TestContext.Current.CancellationToken);
            await @operator.GotoAsync("studio/telemetry");
        }
        await Assertions.Expect(created).ToBeVisibleAsync();
        Assert.Equal(0, await @operator.Page.Locator("[data-action='disable-telemetry']").CountAsync());
        Assert.Equal(0, await @operator.Page.Locator("[data-table='spans']").CountAsync());

        await administrator.GotoAsync("studio/telemetry");
        ILocator createSpan = administrator.Page.Locator("[data-table='spans'] tr[data-span='leancorpus.server.request.create_index'][data-depth='0']").First;
        await Assertions.Expect(createSpan).ToBeVisibleAsync();
        // The engine spans the request caused sit under it, in the same trace.
        string trace = (await createSpan.GetAttributeAsync("data-trace"))!;
        Assert.True(await administrator.Page.Locator($"[data-table='spans'] tr[data-trace='{trace}'][data-depth='1']").CountAsync() > 0);
        await SaveScreenshotAsync(administrator, "telemetry", "studio/telemetry-on");
        await administrator.Page.SetViewportSizeAsync(390, 844);
        int overflow = await administrator.Page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
        Assert.True(overflow <= 0, $"The telemetry readings scroll sideways by {overflow}px at phone width.");
        await SaveScreenshotAsync(administrator, "telemetry", "studio/telemetry-on-phone");
        await administrator.Page.SetViewportSizeAsync(1440, 900);
        await administrator.Page.Locator("[data-action='disable-telemetry']").ClickAsync();
        await Assertions.Expect(administrator.Page.Locator("[data-telemetry='off']")).ToBeVisibleAsync();

        await administrator.AssertCleanAsync();
        await @operator.AssertCleanAsync();
        await viewer.AssertCleanAsync();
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
        await Field(page, "search-request").FillAsync("""{ "query": { "kind": "match", "field": "title", "text": "kettle bold" }, "highlight": { "fields": ["title"] }, "facets": [{ "name": "ids", "field": "id", "kind": 0 }], "size": 10 }""");
        await page.Page.Locator("[data-action='search']").ClickAsync();
        ILocator hit = page.Page.Locator(".lc-hit").First;
        await Assertions.Expect(hit).ToBeVisibleAsync();

        Assert.Equal(hostileId, await hit.Locator(".lc-hit-id").InnerTextAsync());
        Assert.Equal(0, await page.Page.Locator(".lc-hits img, .lc-hits script, .lc-hits b").CountAsync());
        Assert.True(await hit.Locator("mark").CountAsync() > 0, "The highlight markers were not turned into marks.");
        Assert.Contains("<script>", await hit.Locator(".lc-highlights").InnerTextAsync(), StringComparison.Ordinal);
        Assert.Null(await page.Page.EvaluateAsync<int?>("() => window.__pwned ?? null"));
        // Facets are tables with their completeness as a word, not a numeric enum.
        ILocator facet = page.Page.Locator("[data-facet='ids']");
        await Assertions.Expect(facet.Locator("caption")).ToHaveTextAsync("ids (complete)");
        await Assertions.Expect(facet.Locator("tbody tr")).ToHaveTextAsync(["x1"]);
        await page.AssertCleanAsync();
    }

    [Fact]
    public async Task TheApiKeyFormControlsLineUp()
    {
        await using StudioBrowserHost host = await StudioBrowserHost.StartAsync();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        await using StudioPage page = await host.SignInAsync(browser, "admin", StudioBrowserHost.AdministratorPassword);

        await page.GotoAsync("studio/api-keys");
        double[] bottoms = new double[3];
        string[] fields = ["key-name", "key-role", "key-expiry"];
        for (int i = 0; i < fields.Length; i++)
        {
            LocatorBoundingBoxResult box = (await page.Page.Locator($"[data-field='{fields[i]}']").BoundingBoxAsync())!;
            bottoms[i] = box.Y + box.Height;
        }
        Assert.True(bottoms.Max() - bottoms.Min() <= 2, $"The key form controls end at {string.Join(", ", bottoms)}.");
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

        foreach (string address in new[] { "studio", "studio/indices", "studio/indices/a-rather-long-index-name-for-a-phone-screen", "studio/indices/a-rather-long-index-name-for-a-phone-screen/search", "studio/telemetry", "studio/users", "studio/api-keys", "studio/audit" })
        {
            await page.GotoAsync(address);
            int overflow = await page.Page.EvaluateAsync<int>("() => document.documentElement.scrollWidth - document.documentElement.clientWidth");
            Assert.True(overflow <= 0, $"{address} scrolls sideways by {overflow}px at phone width.");
            // The header area has a fixed height: anything that wraps out of it is drawn over or clipped.
            string? outside = await page.Page.EvaluateAsync<string?>("""
                () => {
                    const header = document.querySelector('.st-header').getBoundingClientRect();
                    const items = [...document.querySelectorAll('.st-header-bar > *, .st-who > *')];
                    const item = items.find(e => { const r = e.getBoundingClientRect(); return r.height > 0 && (r.top < header.top - 1 || r.bottom > header.bottom + 1 || r.left < header.left - 1 || r.right > header.right + 1); });
                    return item ? item.textContent.trim() : null;
                }
                """);
            Assert.True(outside is null, $"{address} draws '{outside}' outside the header at phone width.");
            await SaveScreenshotAsync(page, "phone", address);
        }
        await page.AssertCleanAsync();
    }

    #endregion

    // Each page is kept beside the test output, so a run's screenshots can be compared and reviewed.
    private static async Task SaveScreenshotAsync(StudioPage page, string set, string address)
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "screenshots", set);
        Directory.CreateDirectory(directory);
        string name = address.Replace('/', '-') + ".png";
        await page.Page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(directory, name), FullPage = true });
    }

    private static async Task RunToolAsync(StudioPage page, string workbench, string tool, string? request, bool confirm = false)
    {
        ILocator bench = page.Page.Locator($"[data-workbench='{workbench}']");
        await bench.Locator($"[data-tool='{tool}']").ClickAsync();
        await Assertions.Expect(bench.Locator($"[data-tool='{tool}'][aria-pressed='true']")).ToBeVisibleAsync();
        if (request is not null)
        {
            // The text area receives the tool's template after the selection renders; typing before it arrives is
            // overwritten. Wait for the template, type, confirm the field holds the request, then leave the field so
            // its change reaches the server before the run.
            ILocator field = bench.Locator("[data-field='workbench-request'] textarea, textarea[data-field='workbench-request']").First;
            await Assertions.Expect(field).Not.ToHaveValueAsync(string.Empty);
            // On a slow runner the template can land again just after the fill; fill again until the field holds only
            // the request.
            for (int attempt = 0; attempt < 5; attempt++)
            {
                await field.FillAsync(request);
                await Task.Delay(100, TestContext.Current.CancellationToken);
                if (await field.InputValueAsync() == request)
                    break;
            }
            await Assertions.Expect(field).ToHaveValueAsync(request);
            await field.PressAsync("Tab");
        }
        if (confirm)
            await bench.Locator("[data-field='workbench-confirm']").ClickAsync();
        await bench.Locator("[data-action='workbench-run']").ClickAsync();
        ILocator done = bench.Locator("[data-status='success'], [data-failure-code]").First;
        await Assertions.Expect(done).ToBeVisibleAsync(new() { Timeout = 15_000 });
        string? code = await done.GetAttributeAsync("data-failure-code");
        Assert.True(code is null, $"{workbench}/{tool} failed with '{code}': {await done.InnerTextAsync()}");
    }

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
