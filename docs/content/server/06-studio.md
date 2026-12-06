# Studio

Studio is the Server's management UI. The reference host serves it at:

~~~text
http://127.0.0.1:5080/studio
~~~

## First run

With no users, the host logs a single-use setup link at start-up. Open it, choose an Administrator name and password, and Studio signs you in. The link expires when used or after an hour. Restarting the host while no users exist issues a new link. For containers, set `LeanCorpus:Security:BootstrapUserName` and `LeanCorpus:Security:BootstrapPasswordFile` to create the first Administrator from a secret file instead.

## Pages

| Page | Role | Purpose |
| --- | --- | --- |
| Overview (`/studio`) | Viewer | Server and index health, and how clients connect |
| Indices (`/studio/indices`) | Viewer | Index list, details, segments, reader state and statistics |
| Query console | Viewer | Run a query with optional explanations |
| Documents | Operator | Index a JSON document |
| Refresh, commit and force merge | Operator | Maintenance actions on an index |
| Create and delete index | Administrator | Deletion needs the index name typed again and the server confirmation token |
| Users (`/studio/users`) | Administrator | Create users, change roles and passwords, delete users; the last Administrator cannot be removed |
| API keys (`/studio/api-keys`) | Administrator | Create keys for one role with optional expiry, and revoke them. A key is shown once |
| Audit (`/studio/audit`) | Administrator | The 500 most recent audit records, filtered by subject, operation, index or failures only |

Pages a role cannot use are hidden and refused. Studio calls the same service interfaces as gRPC and REST, in process and as the signed-in user, so a page can never do more than that user could through the API.

## Security

Accounts are ASP.NET Core Identity users. Sign-in uses Identity's application cookie, HttpOnly and SameSite Strict, which expires after a sliding eight hours. Identity checks the user's security stamp on every request, so changing a user's role or password signs out their existing sessions at once. Five failed sign-ins in a row lock the account for five minutes, and an administrator password reset clears the lockout. Every form carries an antiforgery token. Pages send a Content-Security-Policy that forbids scripts, framing and foreign form targets, and allows the pages' style blocks only through a nonce issued for each response. Studio ships no client script.

## Admin UI in your own application

The index pages come from the `LeanCorpus.AdminUI` package, which an application can host itself over an embedded Server Core:

~~~csharp
builder.Services.AddLeanCorpusAdminUI(options =>
{
    options.PathPrefix = "admin/search";
    options.ViewPolicy = "SearchReaders";
    options.OperatePolicy = "SearchOperators";
    options.AdministerPolicy = "SearchAdministrators";
    options.Layout = "/Pages/Shared/_AdminLayout.cshtml";
});

app.MapLeanCorpusAdminUI();
~~~

Applications that register their indexes in code with `LeanCorpus.DI`, rather than embedding Server Core, can run the same pages over those indexes with the `LeanCorpus.AdminUI.DI` package:

~~~csharp
builder.Services
    .AddLeanCorpus(indexes => indexes.Add("products", definition => definition.Path = "data/products"))
    .AddLeanCorpusIndexAdmin(options =>
    {
        options.DocumentIdField = "id";
        options.DefaultSearchField = "body";
    })
    .AddLeanCorpusAdminUI();
~~~

These indexes have no server schema, so the pages list, inspect and maintain them, search them with match-all, term, terms, prefix, query-string and boolean queries, and show stored fields as they are. Creating, deleting and writing are refused with `feature_unavailable`; the application owns those. The adapter does no authorisation of its own, so do not expose its services through another transport.

The application supplies identity and the three policies; the defaults only require an authenticated user. The pages include their own styles, so they render inside the host layout. If the host sends a Content-Security-Policy, it can allow those style blocks without `'unsafe-inline'` by putting a per-request nonce in `style-src` and storing the same value in `HttpContext.Items[LeanCorpusStyleNonce.ItemKey]` before the page renders.
