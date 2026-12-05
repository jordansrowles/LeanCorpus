---
adr: ADR-S006
title: "Admin UI and Studio packaging and hosting"
date: 2026-12-04
status: Proposed
version-added: vNext
summary: "Ships the management UI as a Razor Pages class library over the Server service interfaces, hosted in-process by Server.Local as Studio, with no Orchard Core host."
areas: [server, studio, ui, packaging, security]
depends-on: [ADR-S001, ADR-S002]
relates-to: [ADR-S005, ADR-S008]
---

# ADR-S006: Admin UI and Studio packaging and hosting

## Context

Community Server shipped a Blazor placeholder for Studio. An Orchard Core spike showed that a CMS host brings a second identity system, tenant model and admin shell that LeanCorpus does not need. Applications that embed Server Core also want index management pages inside their own admin area, under their own identity.

## Decision

The management UI is split into two packages.

- **`Rowles.LeanCorpus.AdminUI` (level 2)** is a Razor class library: Razor Pages in the `LeanCorpusAdmin` area plus view components. A host adds it with `AddLeanCorpusAdminUI` and `MapLeanCorpusAdminUI`, and chooses the route prefix, layout and three policies (view, operate, administer). The default policies require an authenticated user. Pages include their own style partial, so they render inside any host layout.
- **`Rowles.LeanCorpus.Studio` (level 3)** is the Server's own UI: Razor Pages under `/studio` for the overview, sign-in, first-run setup, users, API keys and the audit log. It mounts the Admin UI at `/studio/indices` with the Studio layout and the Server's Viewer, Operator and Administrator policies. It requires Server-owned security ([ADR-S008](ADR-S008-server-owned-security-for-server-local.md)).

Both packages reference `Server.Abstractions` (Studio also references `Server.Security`) and call the service interfaces in-process. They never reference `Server.Core` or the engine. Core enforces authorisation through the [ADR-S001](ADR-S001-public-server-boundary-and-interception-ports.md) ports for every caller, so a page can never do more than the signed-in user could over gRPC or REST.

The UI is server-rendered Razor Pages: forms with antiforgery tokens, no client script, and destructive actions that need both a typed confirmation and the server confirmation token. Studio pages carry a Content-Security-Policy that forbids scripts and framing. Blazor and Orchard Core are not used for hosting. The only Orchard Core package is the separate CMS search provider.

## Consequences

Server.Local is one process with one listener set, so there is no Studio to Server network hop. Embedding applications get the same pages without adopting a CMS. Razor Pages and cookie authentication are JIT-only, so Studio and the Admin UI are outside the Native AOT boundary ([ADR-S005](ADR-S005-aot-and-framework-compatibility-boundary.md)). Razor class libraries must register themselves as application parts, because the entry assembly is not always a web project. Interactive features that need script (live operation progress, term browsing) must either stay server-rendered or justify relaxing the policy in a later decision.

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-04 | Proposed | Original decision proposed with the Server and Studio CE workstream. | Uncommitted |
