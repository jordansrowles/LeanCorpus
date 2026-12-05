using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Routing;

namespace Rowles.LeanCorpus.AdminUI.Pages;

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
