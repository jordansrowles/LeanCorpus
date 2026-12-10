using Microsoft.Playwright;

namespace Rowles.LeanCorpus.Server.Studio.FunctionalTests;

/// <summary>A browser page that records Content Security Policy violations and console errors.</summary>
internal sealed class StudioPage : IAsyncDisposable
{
    // Runs before any page script, outside the page's policy, and keeps every violation the browser reports.
    private const string ViolationRecorder = """
        window.__cspViolations = [];
        document.addEventListener('securitypolicyviolation', event =>
            window.__cspViolations.push(event.violatedDirective + ' ' + (event.blockedURI || 'inline') + ' ' + (event.sample || '')));
        """;

    // The two ways blazor.web.js reports a send on a connection the browser has closed because the page is going.
    private static readonly string[] InterruptedConnection =
    [
        "uncaught exception: WebSocket is not in the OPEN state",
        "Error: Cannot send data if the connection is not in the 'Connected' State.",
    ];

    private readonly List<string> _consoleErrors = [];
    private volatile bool _navigating;
    private readonly List<string> _externalRequests = [];

    private StudioPage(IBrowserContext context, IPage page)
    {
        Context = context;
        Page = page;
        page.Console += (_, message) =>
        {
            if (message.Type == "error")
                _consoleErrors.Add(message.Text);
        };
        page.PageError += (_, error) =>
        {
            // Firefox reports the outgoing document's interrupted circuit connection when a test loads a new page.
            // Only those messages, and only while the test is navigating, are tolerated.
            if (_navigating && InterruptedConnection.Any(message => error.StartsWith(message, StringComparison.Ordinal)))
                return;
            _consoleErrors.Add($"[{page.Url}] {error}");
        };
        // Studio must work offline: nothing may be fetched from another origin.
        page.Request += (_, request) =>
        {
            if (Uri.TryCreate(request.Url, UriKind.Absolute, out Uri? url) && url.Scheme is "http" or "https" or "ws" or "wss" && !url.IsLoopback)
                _externalRequests.Add(request.Url);
        };
    }

    internal IBrowserContext Context { get; }

    internal IPage Page { get; }

    internal IReadOnlyList<string> ConsoleErrors => _consoleErrors;

    internal static async Task<StudioPage> OpenAsync(IBrowserContext context)
    {
        await context.AddInitScriptAsync(ViolationRecorder);
        return new StudioPage(context, await context.NewPageAsync());
    }

    /// <summary>Goes to a Studio address and waits until the interactive connection is up.</summary>
    internal async Task GotoAsync(string address)
    {
        // The outgoing document can report its interrupted connection until the new one is connected.
        _navigating = true;
        try
        {
            await Page.GotoAsync(address);
            await WaitForInteractiveAsync();
        }
        finally
        {
            _navigating = false;
        }
    }

    /// <summary>Waits until Blazor has connected the page, so clicks reach the server.</summary>
    internal async Task WaitForInteractiveAsync()
    {
        try
        {
            await Page.Locator("main[data-interactive='true']").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached, Timeout = 15_000 });
        }
        catch (TimeoutException exception)
        {
            IReadOnlyList<string> violations = await CspViolationsAsync();
            throw new TimeoutException(
                $"{Page.Url} did not become interactive.\nPolicy violations:\n{string.Join('\n', violations.Distinct())}\nConsole errors:\n{string.Join('\n', _consoleErrors)}",
                exception);
        }
    }

    internal async Task<IReadOnlyList<string>> CspViolationsAsync() =>
        await Page.EvaluateAsync<string[]>("() => window.__cspViolations ?? []");

    /// <summary>Fails if any policy violation or script error was recorded.</summary>
    internal async Task AssertCleanAsync()
    {
        IReadOnlyList<string> violations = await CspViolationsAsync();
        Assert.True(violations.Count == 0, "Content Security Policy violations:\n" + string.Join('\n', violations.Distinct()));
        Assert.True(_consoleErrors.Count == 0, "Console errors:\n" + string.Join('\n', _consoleErrors));
        Assert.True(_externalRequests.Count == 0, "Requests to other origins:\n" + string.Join('\n', _externalRequests.Distinct()));

        // A string parameter given a field name without '@' renders the name itself, such as "_message".
        string? unbound = await Page.EvaluateAsync<string?>("() => (document.body.innerText.match(/(^|\\s)_[a-z][A-Za-z]+(?=\\s|$)/) ?? [null])[0]");
        Assert.True(unbound is null, $"The page shows an unbound component field: '{unbound?.Trim()}'.");
    }

    public async ValueTask DisposeAsync() => await Context.CloseAsync();
}
