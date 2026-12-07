using Microsoft.Playwright;

namespace Rowles.LeanCorpus.Server.Studio.FunctionalTests.Embedding;

/// <summary>The Admin UI hosted by another application, below a path base and under that application's prefix.</summary>
[Area(TestArea.Server)]
[Collection(StudioBrowserTestCollection.Name)]
public sealed class EmbeddedAdminTests
{
    private const string BooksSchema = """{"fields":[{"name":"title","type":0,"indexed":true,"stored":true,"analyser":"standard"},{"name":"id","type":1,"indexed":true,"stored":true}],"analysis":{}}""";

    #region Embedded hosts

    [Fact]
    public async Task AnEmbeddedServerCoreIsManagedFromTheHostsOwnPage()
    {
        await using EmbeddedAdminHost host = await EmbeddedAdminHost.StartAsync(EmbeddedBackend.ServerCore);
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        await using StudioPage page = await OpenAsync(host, browser);

        await Assertions.Expect(page.Page.Locator("h1", new() { HasText = "Indices" })).ToBeVisibleAsync();
        await page.Page.Locator("[data-action='create-index']").ClickAsync();
        await Field(page, "index-name").FillAsync("books");
        await Field(page, "index-schema").FillAsync(BooksSchema);
        await page.Page.Locator("[data-action='confirm-create']").ClickAsync();

        // Navigation stays below the path base and the host's prefix.
        await page.Page.WaitForURLAsync(url => new Uri(url).AbsolutePath == $"{EmbeddedAdminHost.PathBase}/{EmbeddedAdminHost.Prefix}/books");
        await page.GotoAsync($"{EmbeddedAdminHost.Prefix}/books/search");
        await page.Page.Locator("[data-action='search']").ClickAsync();
        await Assertions.Expect(page.Page.Locator(".lc-result-summary")).ToContainTextAsync("0 hits");
        await Assertions.Expect(page.Page.Locator("text=Host application")).ToBeVisibleAsync();
        await page.AssertCleanAsync();
    }

    [Fact]
    public async Task CodeRegisteredIndexesAreListedAndSearchedThroughTheAdapter()
    {
        await using EmbeddedAdminHost host = await EmbeddedAdminHost.StartAsync(EmbeddedBackend.DependencyInjection);
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        await using StudioPage page = await OpenAsync(host, browser);

        // The adapter cannot create indexes, so the host is not offered it.
        Assert.Equal(0, await page.Page.Locator("[data-action='create-index']").CountAsync());
        await page.Page.GetByRole(AriaRole.Link, new() { Name = "products", Exact = true }).First.ClickAsync();
        await page.Page.WaitForURLAsync(url => new Uri(url).AbsolutePath == $"{EmbeddedAdminHost.PathBase}/{EmbeddedAdminHost.Prefix}/products");

        await page.GotoAsync($"{EmbeddedAdminHost.Prefix}/products/search");
        await page.Page.Locator("[data-action='search']").ClickAsync();
        await Assertions.Expect(page.Page.Locator(".lc-result-summary")).ToContainTextAsync("2 hits");
        await Assertions.Expect(page.Page.Locator(".lc-hit-id", new() { HasText = "k1" })).ToBeVisibleAsync();
        await page.AssertCleanAsync();
    }

    #endregion

    #region Helpers

    private static async Task<StudioPage> OpenAsync(EmbeddedAdminHost host, IBrowser browser)
    {
        IBrowserContext context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = host.Address.ToString(),
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
        });
        StudioPage page = await StudioPage.OpenAsync(context);
        await page.GotoAsync(EmbeddedAdminHost.Prefix);
        return page;
    }

    private static ILocator Field(StudioPage page, string name) =>
        page.Page.Locator($"[data-field='{name}'] input, [data-field='{name}'] textarea, input[data-field='{name}'], textarea[data-field='{name}']").First;

    #endregion
}
