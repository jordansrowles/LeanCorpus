using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Rowles.LeanCorpus.AdminUI.Models;
using Rowles.LeanCorpus.AdminUI.Services;

namespace Rowles.LeanCorpus.AdminUI.Areas.LeanCorpusAdmin.Pages;

/// <summary>Index details page with maintenance actions and confirmed delete.</summary>
public sealed class DetailsPageModel(LeanCorpusAdminQueries queries, IAuthorizationService authorisation, LeanCorpusAdminUIOptions options)
    : AdminPageModel(authorisation, options)
{
    /// <summary>The details view model.</summary>
    public IndexDetailsModel Details { get; private set; } = null!;

    /// <summary>Links to the other index pages.</summary>
    public string QueryUrl => PageUrl("/Query", new { name = Details.Name });

    /// <summary>Link to the document page.</summary>
    public string DocumentsUrl => PageUrl("/Documents", new { name = Details.Name });

    /// <summary>Link to the list page.</summary>
    public string ListUrl => PageUrl("/Index");

    /// <summary>Shows the index.</summary>
    public async Task OnGetAsync(string name, CancellationToken cancellationToken) =>
        Details = await LoadAsync(name, cancellationToken).ConfigureAwait(false);

    /// <summary>Runs refresh, commit or force merge.</summary>
    public async Task<IActionResult> OnPostRunAsync(string name, string op, int? maxSegments, CancellationToken cancellationToken)
    {
        await LoadCapabilitiesAsync().ConfigureAwait(false);
        if (!Capabilities.CanOperate)
            return Forbid();
        Outcome = await queries.RunAsync(name, op, maxSegments ?? 1, cancellationToken).ConfigureAwait(false);
        Details = await LoadAsync(name, cancellationToken).ConfigureAwait(false);
        return Page();
    }

    /// <summary>Deletes the index when the typed name matches.</summary>
    public async Task<IActionResult> OnPostDeleteAsync(string name, string? confirmName, CancellationToken cancellationToken)
    {
        await LoadCapabilitiesAsync().ConfigureAwait(false);
        if (!Capabilities.CanAdminister)
            return Forbid();
        Outcome = await queries.DeleteAsync(name, confirmName, cancellationToken).ConfigureAwait(false);
        if (Outcome.Succeeded)
            return Redirect(ListUrl);
        Details = await LoadAsync(name, cancellationToken).ConfigureAwait(false);
        return Page();
    }

    private async Task<IndexDetailsModel> LoadAsync(string name, CancellationToken cancellationToken)
    {
        await LoadCapabilitiesAsync().ConfigureAwait(false);
        IndexDetailsModel model = await queries.DetailsAsync(
            name,
            Capabilities,
            op => PageUrl("/Details", new { name, op }, "Run"),
            cancellationToken).ConfigureAwait(false);
        return model with { LastOutcome = Outcome };
    }
}
