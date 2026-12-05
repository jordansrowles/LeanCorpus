using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Rowles.LeanCorpus.AdminUI.Models;
using Rowles.LeanCorpus.AdminUI.Services;

namespace Rowles.LeanCorpus.AdminUI.Areas.LeanCorpusAdmin.Pages;

/// <summary>Index list and creation page.</summary>
public sealed class IndexPageModel(LeanCorpusAdminQueries queries, IAuthorizationService authorisation, LeanCorpusAdminUIOptions options)
    : AdminPageModel(authorisation, options)
{
    /// <summary>The index list.</summary>
    public IndexListModel List { get; private set; } = new([], null, static _ => "#");

    /// <summary>Name of the index to create.</summary>
    [BindProperty]
    public string? NewIndexName { get; set; }

    /// <summary>Schema JSON of the index to create.</summary>
    [BindProperty]
    public string SchemaJson { get; set; } = LeanCorpusAdminQueries.SampleSchema;

    /// <summary>Shows the list.</summary>
    public async Task OnGetAsync(CancellationToken cancellationToken) => await LoadAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>Creates an index.</summary>
    public async Task<IActionResult> OnPostCreateAsync(CancellationToken cancellationToken)
    {
        await LoadCapabilitiesAsync().ConfigureAwait(false);
        if (!Capabilities.CanAdminister)
            return Forbid();
        Outcome = string.IsNullOrWhiteSpace(NewIndexName)
            ? new OperationOutcome(false, "An index name is required.")
            : await queries.CreateAsync(NewIndexName.Trim(), SchemaJson, cancellationToken).ConfigureAwait(false);
        if (Outcome.Succeeded)
            return RedirectToPage("/Details", new { area = LeanCorpusAdminUIExtensions.Area, name = NewIndexName!.Trim() });
        await LoadAsync(cancellationToken).ConfigureAwait(false);
        return Page();
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        await LoadCapabilitiesAsync().ConfigureAwait(false);
        List = await queries.ListAsync(name => PageUrl("/Details", new { name }), cancellationToken).ConfigureAwait(false);
    }
}
