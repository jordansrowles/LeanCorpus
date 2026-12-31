# Studio

Studio is the Server's management UI. The reference host serves it at:

~~~text
http://127.0.0.1:5080/studio
~~~

Studio is built with Fluent UI Blazor and runs in the Server process. Pages stay connected to the server while they are open, so results, progress and errors appear without reloading. It needs a browser with script enabled. Everything it loads comes from the host: it works offline and fetches nothing from other sites.

## First run

With no users, the host logs a single-use setup link at start-up. Open it, choose an Administrator name and password, and Studio signs you in. The link expires when used or after an hour. Restarting the host while no users exist issues a new link. For containers, set `LeanCorpus:Security:BootstrapUserName` and `LeanCorpus:Security:BootstrapPasswordFile` to create the first Administrator from a secret file instead.

## Pages

| Page | Role | Purpose |
| --- | --- | --- |
| Overview (`/studio`) | Viewer | Server health and readiness, index count and health, and how clients connect |
| Indices (`/studio/indices`) | Viewer | Index list; Administrators create indices from a schema |
| Index overview | Viewer | Statistics, health, segments and reader state |
| Documents | Viewer | Read one or several documents. Operators also index, replace and delete documents, run bulk writes, import NDJSON files and delete by query after previewing the count |
| Search | Viewer | The full search request as JSON, with highlights, facets, aggregations, cursors, count, validation and per-hit explanations; also suggestions, ranking evaluation and search sessions |
| Schema | Viewer | The schema and settings, and checking a proposed schema change. Administrators apply schema and settings changes |
| Analysis | Viewer | The tokens an analyser produces, step by step |
| Inspector | Viewer | Segments, fields, terms, postings, stored documents, commit points and field statistics |
| Maintenance | Operator | Refresh, commit and force merge |
| Delete | Administrator | Deletion needs the index name typed again |
| Aliases (`/studio/aliases`) | Viewer | List aliases. Administrators change them in one atomic request |
| Operations (`/studio/operations`) | Operator | Long-running operations, followed live. Administrators start backups, restores, codec migrations, reindexes and tracked merges, and cancel them |
| Telemetry (`/studio/telemetry`) | Operator | Whether telemetry is on and, while it is, request latency by operation, search latency by index and every collected series. Administrators switch collection on and off and see the most recent spans |
| Diagnostics (`/studio/diagnostics`) | Administrator | Server settings (the effective limits and supported features, read-only), slow queries, search analytics, capabilities, server diagnostics, cluster and licence |
| Users (`/studio/users`) | Administrator | Create users, change roles and passwords, delete users; the last Administrator cannot be removed |
| API keys (`/studio/api-keys`) | Administrator | Create keys for one role with optional expiry, and revoke them. A key is shown once |
| Audit (`/studio/audit`) | Administrator | The 500 most recent audit records, filtered by subject, operation, index or failures only |

Actions a role cannot use are not offered. Studio calls the same service interfaces as gRPC and REST, in process and as the signed-in user, so a page can never do more than that user could through the API. A refused or failed action shows the server's message, its code and the request identifier, and keeps what you typed.

Tools that take a request (bulk writes, schema changes, aliases, inspection and the like) open with a valid example built from the API contract. Edit it and run it; the response is shown as JSON. An action that changes data needs you to confirm it first.

### Importing NDJSON

The Documents page imports a file with one JSON object per line. Each document's identifier is read from a field you name, `id` by default. The file is read as it is sent, in batches no larger than the server's bulk limit, and each batch carries an idempotency key. The import stops at the first line that is not a JSON object with an identifier, or at the first batch the server refuses, and says which lines it reached; batches before that point have been written. Tick the refresh option to make each batch visible to searches as it lands.

### Following operations

Selecting an operation follows it live until it finishes, showing its state, progress and result. Only the selected operation is followed, and leaving the page stops following it. A full operation queue, a server restart during an operation, an index replaced while it ran and an incomplete reindex each have their own message saying what to do next.

## Security

Accounts are ASP.NET Core Identity users. Sign-in uses Identity's application cookie, HttpOnly and SameSite Strict, which expires after a sliding eight hours. Setup, sign-in and sign-out are ordinary forms with antiforgery tokens. Five failed sign-ins in a row lock the account for five minutes, and an administrator password reset clears the lockout.

An open Studio page keeps its own connection to the server. Before every action Studio checks that the user still exists and that their role and password have not changed, and it rechecks open pages every 30 seconds, so changing a user's role or password stops their open pages at once: the next action is refused with `session_expired` and they must sign in again. Each action is audited with transport `studio` under the user who took it.

Pages send a Content-Security-Policy that allows scripts only from the host, forbids framing, foreign form targets and connections to other origins, and allows inline styles, which Fluent UI's components need. Document text, index names and search results are always shown as text, never as markup.

## Admin UI in your own application

The index pages come from the `LeanCorpus.Server.AdminUI` package, a set of Blazor components that an application with interactive server rendering can host over an embedded Server Core:

~~~csharp
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
builder.Services.AddLeanCorpusAdminUI(options =>
{
    options.PathPrefix = "admin/search";
    options.ViewPolicy = "SearchReaders";
    options.OperatePolicy = "SearchOperators";
    options.AdministerPolicy = "SearchAdministrators";
});

app.UseAntiforgery();
app.MapStaticAssets();
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
~~~

Render the `LeanCorpusAdmin` component from one page under the prefix, passing the rest of the path, and add the Admin UI and Fluent UI stylesheets and `FluentProviders` to your layout:

~~~razor
@page "/admin/search/{*Path}"
@attribute [Authorize(Policy = "SearchReaders")]

<LeanCorpusAdmin Path="@Path" />

@code {
    [Parameter] public string? Path { get; set; }
}
~~~

~~~html
<link rel="stylesheet" href="_content/Microsoft.FluentUI.AspNetCore.Components/Microsoft.FluentUI.AspNetCore.Components.bundle.scp.css" />
<link rel="stylesheet" href="_content/Rowles.LeanCorpus.Server.AdminUI/leancorpus-admin.css" />
~~~

An application mounted below a path base calls `app.UsePathBase("/apps")` and then `app.UseRouting()` before authentication, so that endpoints, including the interactive connection, are matched without the path base, and sets the document's `<base href>` from `Request.PathBase`. The Admin UI builds its links from the base address and its prefix, so it needs nothing more. NDJSON import accepts files up to `MaximumImportBytes` (256 MiB by default), streamed in batches.

`OperationsPanel`, `Workbench` with `IndexTools` or `ServerTools`, and `NdjsonImport` can also be placed on the host's own pages. If the host project has no `.razor` files of its own, set `<RequiresAspNetWebAssets>true</RequiresAspNetWebAssets>` in its project file so that `_framework/blazor.web.js` is published.

Applications that register their indexes in code with `LeanCorpus.DI`, rather than embedding Server Core, can run the same components over those indexes with the `LeanCorpus.Server.AdminUI.DI` package:

~~~csharp
builder.Services
    .AddLeanCorpus(indexes => indexes.Add("products", definition => definition.Path = "data/products"))
    .AddLeanCorpusIndexAdmin(options =>
    {
        options.DocumentIdField = "id";
        options.DefaultSearchField = "body";
        options.FieldAnalysers["code"] = new KeywordAnalyser();
    })
    .AddLeanCorpusAdminUI();
~~~

These indexes have no server schema, so the components list, inspect and maintain them, search them with match-all, term, terms, prefix, query-string and boolean queries, and show stored fields as they are. Creating, deleting, changing settings or schema and writing documents are refused with `feature_unavailable`, because the application owns those; the adapter declares them through `IServiceFeatures` (in `LeanCorpus.Server.Abstractions`), so the components do not offer them. Any other set of services can register `IServiceFeatures` in the same way. Operations, aliases and diagnostics need a Server and are not offered. The adapter does no authorisation of its own, so do not expose its services through another transport.

The application supplies identity and the three policies; the defaults only require an authenticated user. Every action is checked against the policy when it runs and passed to the services as the signed-in user. To check more than the policy on each action, as Studio does with the security stamp, register an `ILeanCorpusAdminCallerValidator`. Set `AuditTransport` to name the UI in the audit log.

If the host sends a Content-Security-Policy, it must allow the Blazor script, the same-origin connection and inline styles, as Studio's own policy does (see ADR-S008).
