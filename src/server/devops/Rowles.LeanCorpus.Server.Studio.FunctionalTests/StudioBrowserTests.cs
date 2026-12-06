using Microsoft.Playwright;

namespace Rowles.LeanCorpus.Server.Studio.FunctionalTests;

[Area(TestArea.Functional)]
[Collection(StudioBrowserTestCollection.Name)]
public sealed class StudioBrowserTests
{
    private const string BooksSchema = """{"fields":[{"name":"title","type":0,"indexed":true,"stored":true,"analyser":"standard"},{"name":"id","type":1,"indexed":true,"stored":true}],"analysis":{}}""";

    #region Content Security Policy

    [Fact]
    public async Task EveryStudioPageRunsUnderTheEnforcedPolicyWithoutViolations()
    {
        await using StudioBrowserHost host = await StudioBrowserHost.StartAsync();
        using IPlaywright playwright = await Playwright.CreateAsync();
        await using IBrowser browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
        await using StudioPage page = await host.SignInAsync(browser, "admin", StudioBrowserHost.AdministratorPassword);

        await page.GotoAsync("studio/indices");
        await page.Page.Locator("[data-action='create-index']").ClickAsync();
        await page.Page.Locator("[data-field='index-name'] input, input[data-field='index-name']").First.FillAsync("books");
        await page.Page.Locator("[data-field='index-schema'] textarea, textarea[data-field='index-schema']").First.FillAsync(BooksSchema);
        await page.Page.Locator("[data-action='confirm-create']").ClickAsync();
        await page.Page.WaitForURLAsync(url => new Uri(url).AbsolutePath == "/studio/indices/books");

        foreach (string address in new[] { "studio/indices/books", "studio/indices/books/documents", "studio/indices/books/search", "studio/indices/books/maintenance", "studio/users", "studio/api-keys", "studio/audit", "studio" })
            await page.GotoAsync(address);

        await page.Page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(AppContext.BaseDirectory, "studio-overview.png"), FullPage = true });
        await page.AssertCleanAsync();
    }

    #endregion
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class StudioBrowserTestCollection
{
    public const string Name = "Studio browser tests";
}
