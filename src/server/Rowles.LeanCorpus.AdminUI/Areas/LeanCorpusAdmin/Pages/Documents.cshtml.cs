using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Rowles.LeanCorpus.AdminUI.Models;
using Rowles.LeanCorpus.AdminUI.Services;

namespace Rowles.LeanCorpus.AdminUI.Areas.LeanCorpusAdmin.Pages;

/// <summary>Document indexing page.</summary>
public sealed class DocumentsPageModel(LeanCorpusAdminQueries queries, IAuthorizationService authorisation, LeanCorpusAdminUIOptions options)
    : AdminPageModel(authorisation, options)
{
    /// <summary>Index name.</summary>
    public string Name { get; private set; } = string.Empty;

    /// <summary>Document identifier.</summary>
    [BindProperty]
    public string? DocumentId { get; set; }

    /// <summary>Document JSON.</summary>
    [BindProperty]
    public string DocumentJson { get; set; } = "{}";

    /// <summary>Link back to the index.</summary>
    public string DetailsUrl => PageUrl("/Details", new { name = Name });

    /// <summary>Shows the form.</summary>
    public async Task OnGetAsync(string name)
    {
        Name = name;
        await LoadCapabilitiesAsync().ConfigureAwait(false);
    }

    /// <summary>Indexes the document.</summary>
    public async Task<IActionResult> OnPostAsync(string name, CancellationToken cancellationToken)
    {
        Name = name;
        await LoadCapabilitiesAsync().ConfigureAwait(false);
        if (!Capabilities.CanOperate)
            return Forbid();
        Outcome = string.IsNullOrWhiteSpace(DocumentId)
            ? new OperationOutcome(false, "A document identifier is required.")
            : await queries.IndexDocumentAsync(name, DocumentId.Trim(), DocumentJson, cancellationToken).ConfigureAwait(false);
        return Page();
    }
}
