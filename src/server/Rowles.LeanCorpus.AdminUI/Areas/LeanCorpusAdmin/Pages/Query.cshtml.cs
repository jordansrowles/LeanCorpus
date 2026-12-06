using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Rowles.LeanCorpus.AdminUI.Models;
using Rowles.LeanCorpus.AdminUI.Services;

namespace Rowles.LeanCorpus.AdminUI.Areas.LeanCorpusAdmin.Pages;

/// <summary>Query console with explain.</summary>
public sealed class QueryPageModel(LeanCorpusAdminQueries queries, IAuthorizationService authorisation, LeanCorpusAdminUIOptions options)
    : AdminPageModel(authorisation, options)
{
    /// <summary>Index name.</summary>
    public string Name { get; private set; } = string.Empty;

    /// <summary>Query JSON.</summary>
    [BindProperty]
    public string QueryJson { get; set; } = LeanCorpusAdminQueries.SampleQuery;

    /// <summary>Number of hits to return.</summary>
    [BindProperty]
    public int Size { get; set; } = 10;

    /// <summary>Optional document to explain.</summary>
    [BindProperty]
    public string? ExplainDocumentId { get; set; }

    /// <summary>The last run, if any.</summary>
    public QueryRunModel? Result { get; private set; }

    /// <summary>Link back to the index.</summary>
    public string DetailsUrl => PageUrl("/Details", new { name = Name });

    /// <summary>Shows the console.</summary>
    public void OnGet(string name) => Name = name;

    /// <summary>Runs the query.</summary>
    public async Task OnPostAsync(string name, CancellationToken cancellationToken)
    {
        Name = name;
        Result = await queries.QueryAsync(name, QueryJson, Size, ExplainDocumentId, cancellationToken).ConfigureAwait(false);
    }
}
