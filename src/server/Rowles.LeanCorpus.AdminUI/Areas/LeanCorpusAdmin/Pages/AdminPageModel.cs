using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Routing;
using Rowles.LeanCorpus.AdminUI.Models;

namespace Rowles.LeanCorpus.AdminUI.Areas.LeanCorpusAdmin.Pages;

/// <summary>Shared helpers for the Admin UI pages.</summary>
public abstract class AdminPageModel(IAuthorizationService authorisation, LeanCorpusAdminUIOptions options) : PageModel
{
    /// <summary>The Admin UI options.</summary>
    public LeanCorpusAdminUIOptions Options => options;

    /// <summary>Status message from the last action.</summary>
    public OperationOutcome? Outcome { get; protected set; }

    /// <summary>Whether the current user satisfies the operate and administer policies.</summary>
    public AdminCapabilities Capabilities { get; private set; } = new(false, false);

    /// <summary>Resolves the current user's capabilities.</summary>
    protected async Task LoadCapabilitiesAsync() => Capabilities = new AdminCapabilities(
        (await authorisation.AuthorizeAsync(User, options.OperatePolicy).ConfigureAwait(false)).Succeeded,
        (await authorisation.AuthorizeAsync(User, options.AdministerPolicy).ConfigureAwait(false)).Succeeded);

    /// <summary>Builds an Admin UI page URL.</summary>
    protected string PageUrl(string page, object? values = null, string? handler = null)
    {
        RouteValueDictionary route = new(values) { ["area"] = LeanCorpusAdminUIExtensions.Area };
        return Url.Page(page, handler, route) ?? "#";
    }
}
