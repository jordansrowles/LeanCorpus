---
adr: ADR-S006
title: "Admin UI and Studio packaging and hosting"
date: 2026-12-04
last-updated: 2026-12-10
status: Proposed
version-added: vNext
summary: "Ships the management UI as Fluent UI Blazor components over the Server service interfaces, rendered with Interactive Server in the Server.Local process as Studio, with no Orchard Core host."
areas: [server, studio, ui, packaging, security]
depends-on: [ADR-S001, ADR-S002]
relates-to: [ADR-S005, ADR-S008]
---

# ADR-S006: Admin UI and Studio packaging and hosting

## Context

Community Server shipped a Blazor placeholder for Studio. An Orchard Core spike showed that a CMS host brings a second identity system, tenant model and admin shell that LeanCorpus does not need. Applications that embed Server Core also want index management pages inside their own admin area, under their own identity.

## Decision

The management UI is split into two packages.

- **`LeanCorpus.Server.AdminUI` (level 2)** is a Razor class library of Fluent UI Blazor components. A host registers it with `AddLeanCorpusAdminUI`, chooses the path prefix and three policies (view, operate, administer), and renders the `LeanCorpusAdmin` component from one page under that prefix in its own interactive Blazor app. The default policies require an authenticated user. The library also offers the workbench, operations and NDJSON import components that a host may place on its own pages. Its stylesheet is a static web asset under `_content/Rowles.LeanCorpus.Server.AdminUI`.
- **`LeanCorpus.Server.Studio` (level 3)** is the Server's own UI: a Blazor app under `/studio` for the overview, indices, aliases, operations, diagnostics, users, API keys and the audit log, plus first-run setup, sign-in and sign-out. It renders the Admin UI at `/studio/indices` with the Server's Viewer, Operator and Administrator policies. It requires Server-owned security ([ADR-S008](ADR-S008-server-owned-security-for-server-local.md)).

Both packages reference `Server.Abstractions` (Studio also references `Server.Security`) and call the service interfaces in-process. They never reference `Server.Core` or the engine. Core enforces authorisation through the [ADR-S001](ADR-S001-public-server-boundary-and-interception-ports.md) ports for every caller, so a page can never do more than the signed-in user could over gRPC or REST.

Pages use Blazor's Interactive Server render mode: the components run in the host process, and the browser holds a SignalR connection that carries events and render updates. Fluent UI Blazor supplies the components, fonts and theme; its script and style assets are served from the host, never from a CDN, and a component that fetches from another origin (such as the IMask-based number input) is not used. Setup, sign-in and sign-out stay static server-rendered forms so that Identity sets its cookie on a normal response. Destructive actions need a typed confirmation, the user's explicit confirmation of data changes, and the server confirmation token where the API requires one. Studio pages carry a Content-Security-Policy described in ADR-S008. Orchard Core is not used for hosting; the only Orchard Core package is the separate CMS search provider.

Each view calls the service interfaces through one gate, `LeanCorpusAdminAccess`: it checks the host policy for the action, revalidates the caller (Studio checks that the user still exists and that the security stamp has not changed), and runs the call inside a caller scope so that Core's authentication port, and the audit log, see the circuit's user with transport `studio`. Views hide what the user's role cannot do, but hiding is presentation only; Core authorises every call. Requests in a view are cancellable and the latest one wins, so a slow earlier response never replaces a newer one, and long-running operations are followed with one `Watch` subscription per visible view.

## Consequences

Server.Local is one process with one listener set, so there is no Studio to Server network hop. Embedding applications get the same components without adopting a CMS, but must host an interactive server Blazor app: `AddRazorComponents().AddInteractiveServerComponents()`, `UseAntiforgery`, `MapStaticAssets` and their own page under the prefix. A host project without `.razor` files of its own must set `RequiresAspNetWebAssets` so that `_framework/blazor.web.js` is published. Each open view holds a circuit and server memory, which suits an administration UI with few concurrent users rather than a public site. Blazor Server and cookie authentication are JIT-only, so Studio and the Admin UI are outside the Native AOT boundary ([ADR-S005](ADR-S005-aot-and-framework-compatibility-boundary.md)). Studio needs a browser with script enabled; the account pages still work without it.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-04 | Proposed | Original decision proposed with the Server and Studio CE workstream. | Uncommitted |
| 2026-12-06 | Amended | Razor Pages replaced by Fluent UI Blazor components rendered with Interactive Server; added the caller scope, the hosting requirements for embedding applications and the workbench, operations and import components; still Proposed. | `c1dfad54e` |
| 2026-12-10 | Amended | Renamed the Studio package to `LeanCorpus.Server.Studio` (assembly `Rowles.LeanCorpus.Server.Studio`, static assets under `_content/Rowles.LeanCorpus.Server.Studio`) to match the other Server packages; still Proposed. | `80bd55421` |
