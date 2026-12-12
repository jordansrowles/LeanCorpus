# Documentation

The site is built by DocFX from canonical Markdown under `docs/content/`, YAML navigation, XML API comments, staged reports, and the theme source under `docs/site-config/template/`.

## Source and generated content

Edit canonical Markdown under `docs/content/` and site implementation under
`docs/site-config/`. Do not edit generated output beneath `artifacts/`,
including `artifacts/docs/api`, `artifacts/docs/content`, `artifacts/docs/site`,
generated benchmark and coverage pages, or SDK `bin` and `obj` output.

The docs build keeps authoring and maintainer evidence out of the public site.
The ADR `_template.md`, the `contributors/devops/` working records and the
`server/evidence/` reports remain in the repository but are excluded from the
staged site and checked again after DocFX generates the routes.

API reference pages are generated from XML documentation. If a public member is unclear, improve its XML comment as well as any conceptual guide.

The feature comparison lives in the Markdown pages under
`docs/content/articles/features`. User-visible feature additions or removals
should update the relevant comparison page where applicable. Keep Lucene.NET
4.8 and current Java Lucene as separate comparisons, and use `◐` only for
comparable rather than API-equivalent behaviour.

Repository READMEs and contribution guides remain at their owning repository
paths so they work on GitHub. The documentation build reads
`docs/site-config/imports.json`, stages selected files under
`artifacts/docs/content/`, rewrites local links for their site destinations,
and adds a source notice that links to the current commit. Update that manifest
when adding or moving an imported guide.

## Navigation

The root navigation is authored at `docs/content/toc.yml`. Generated sections
add their own local indexes and TOCs in `artifacts/docs/content/`. Add a page to
the appropriate local TOC when introducing a new hierarchy.

Use relative links between conceptual pages. DocFX validates links during the documentation build.

## Presentation assets

The custom theme self-hosts Inter for body text, Space Grotesk for landing-page
headings and the navigation brand, and JetBrains Mono for code. Font files and
their Open Font Licences live under `docs/site-config/template/public/assets/fonts`.
Lucide 0.468.0 SVG icons and their licence live under `docs/content/assets/lucide`. Keep the licences with these assets when updating them.

Landing-page cards use `lc-feature-card` inside `lc-feature-grid`. Put each
card's `lc-button` link inside a final `lc-card-action` paragraph in the
`lc-card-body`, after its description. Decorative icons have empty alternative text; the heading
provides the accessible label.

The homepage examples use `lc-example-panel` sections inside `lc-examples`.
Each panel has a unique ID, a label and an icon name. Keep prerequisites next
to the snippet and link to the full guide. The theme enhances these sections
into vertical tabs or a mobile selector; without JavaScript all snippets remain
visible. Copy controls support both secure sites and HTTP network previews,
and report a failure if browser permissions prevent copying.

## Diagrams

Use Mermaid for relationships, sequence, state, and flow diagrams. DocFX Modern renders fenced `mermaid` blocks with its built-in renderer, including dark-theme support.

Good choices include:

| Need | Mermaid form |
|---|---|
| Request or commit ordering | `sequenceDiagram` |
| Decision or data flow | `flowchart` |
| Package relationships | `architecture-beta` |
| Compact fixed field layout | `packet-beta` |

Packet diagrams become awkward when a format has variable-length fields, nested frames, or annotations that are not byte offsets. Codec framing therefore uses Bytefield-SVG as a build-time authoring tool.

Bytefield sources live in `docs/site-config/diagrams`. The diagram workflow
stages generated SVG files under `artifacts/docs/content/assets/diagrams`, so
ordinary site builds consume prepared assets without rewriting canonical
documentation.

```powershell
cd docs/site-config/diagrams
npm ci
npm run diagrams
```

Pin diagram-generation dependencies and commit the lock file. Review generated
assets together with their source.

Benchmark charts use the locally staged Chart.js bundle. Its exact package
version is pinned in the diagram package manifest and lock file; generated
pages do not load Chart.js from a CDN.

## Build

Build the site:

```powershell
./devops docs build --skip-benchmarks
```

The console groups DocFX warnings by code rather than printing every instance. Full JSON-lines diagnostics are retained under `artifacts/docs/diagnostics`, and long DocFX stages report elapsed time every 30 seconds.

Resolve broken links, duplicate headings, invalid YAML, and Mermaid parse failures before handing off a documentation change. Generated HTML belongs to the build output and should not be committed manually.

All prepared inputs and site output live under ignored `artifacts/docs/`. A
second documentation build should produce the same content without changing
Git status.

## Style

Use British English (just for consistency). Prefer a direct explanation, then an example, then operational caveats. State defaults explicitly when they affect behaviour. Distinguish public API from contributor internals and avoid promising a binary layout that the implementation does not guarantee.

The homepage installation commands use `lc-install-panel` sections inside
`lc-install`. Keep the NuGet command formats and version aligned across all four
panels. The theme adds horizontal keyboard tabs and copy buttons; without
JavaScript all commands remain readable. Package tables use native `details`
elements, with Core libraries initially open and contrasting summary colours
that follow the selected theme.

Homepage feature cards use native `details` and `summary` elements. Keep the
heading and decorative chevron in the summary, with descriptions and
guide links in `lc-card-body`. They remain keyboard operable without JavaScript.


## Discovery and Markdown versions

The managed docs build publishes `robots.txt`, `sitemap.xml` and `llms.txt`.
Canonical crawler guidance and curated links live in `docs/site-config/discovery`.
The sitemap is generated once from DocFX's public page manifest, with the
production origin `https://leancorpus.com`. It follows Cloudflare Pages' extensionless
HTML routes, excludes raw reports/resources and omits synthetic modification dates.

Every public guide and API page has a sibling `.md` resource and a **View as
Markdown** link next to its contribution controls. The export uses the rendered
article, so API references and included content are resolved. It preserves code,
headings, tables and links, without the site navigation or source front matter.
Local documentation links point to the corresponding Markdown resources.
Each export identifies the canonical page and source revision, including an
explicit marker for uncommitted previews.

The existing maintainer-only publication exclusions apply to both formats.
A static `404.html` prevents Cloudflare's homepage fallback for missing resources;
`_headers` supplies the Markdown content type and keeps duplicate Markdown pages
out of search results. Local DocFX serving does not apply Cloudflare header rules.

Run `./devops docs build --skip-benchmarks` and `./devops docs test --framework
net10.0 --no-restore` to check generation, links and response semantics. The
[llms.txt proposal](https://llmstxt.org/) describes the alternate-link metadata;
[Cloudflare Pages routing](https://developers.cloudflare.com/pages/configuration/serving-pages/)
defines the deployed canonical URLs and missing-page behaviour.

## Repository statistics

Docs preparation runs the existing managed `report all` service and projects a
small aggregate JSON document beside the [statistics page](../about/repository-statistics.md).
It records source revision, dirty-preview status, report run ID and whether Git
history is complete. Raw reports, file lists, contributor identities and process
logs are not copied to the public site. CI checks out full history for this step.
Use `--skip-statistics` on docs preparation/build/serve to publish an unavailable
page and JSON instead. Collection failures fail the docs build rather than
silently publishing older values.
