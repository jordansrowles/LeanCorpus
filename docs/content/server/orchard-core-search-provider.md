# Orchard Core search provider

`LeanCorpus.OrchardCore.Search` adds an embedded LeanCorpus indexing provider, Orchard's generic search service, and a native LeanCorpus query source. It stores each tenant's indexes locally and does not call an external service.

The package is an optional Orchard Core module. It targets .NET 10 and .NET 11 and is built against Orchard Core 3.0.1. Building from source requires the .NET 11 SDK and preview C# compiler. This line packs the provider as `1.0.0-preview.3`. Since `1.0.0-preview.1`, the package ID, the feature ID, the on-disk layout and the version 1 schema and cursor files stay stable, or change only with a documented migration or rebuild.

The module uses Orchard's Indexing, Search, and Queries packages and depends on exactly one version of the `LeanCorpus` Core package. The provider calls Core runtime APIs that are not public, so its package pins Core with an exact version range such as `[5.0.0]`. Upgrade the provider and Core together; a Core patch needs a matching provider release. Enabling the feature is optional; it does not replace or alter Orchard's Lucene provider. The Core change needed by the provider is the additive public `IndexWriter.UpdateDocuments` batch API, which applies deletes before replacements in an Orchard document batch.

The package also sets minimum versions for two packages that Orchard Core 3.0.1 brings in: `MySqlConnector` 2.6.1 and `System.Security.Cryptography.Pkcs` 10.0.13. The versions Orchard selects have published security advisories. LeanCorpus does not call either package. These minimums do not cover other Orchard modules, so run `dotnet list package --vulnerable --include-transitive` on your own application.

## Install and enable

Add the package to an Orchard Core application and enable the feature with ID `Rowles.LeanCorpus.OrchardCore.Search` (display name **LeanCorpus Search Provider**). The module registers a content indexing source named `LeanCorpus`, an `ISearchService` named `LeanCorpus`, and an Orchard query source named `LeanCorpus`.

In the Orchard admin, create a **Content** index profile and choose **LeanCorpus** as its provider. Select the content types to index and configure their field indexing settings. Build the profile after creating or changing its indexed content types and fields.

Orchard **Reset** clears indexed documents and rewinds the task cursor so Orchard can replay content into the existing physical index. **Rebuild** replaces the physical index, clears its schema and cursor state, and lets Orchard repopulate it. Rebuild after changing an indexed field contract or the default analyser; reset is for replaying content against the current schema.

The provider maps Orchard entries as follows:

| Orchard entry | LeanCorpus representation | Notes |
| --- | --- | --- |
| Text | Analysed text or exact keyword | Orchard's `Keyword` option selects exact terms. HTML content is rendered to text. |
| Boolean | Boolean keyword | Supports exact term and range queries. |
| Integer | Signed 64-bit integer | Supports exact and range queries. |
| Number | Double | Non-finite values are rejected. |
| Date/time | UTC ticks | Supports exact and range queries. Unspecified `DateTime` values are treated as UTC. |
| Geo point | Indexed geo point | Coordinates are range-checked and available to native `geoDistance` queries. |
| Vector | Stored vector with fixed dimensions | Available to native `vectorKnn` queries; dimensions and finite values are checked. |
| Complex | Unsupported schema entry | Recorded in the schema but not indexed. |

Fields can be multi-valued. Null values use companion marker fields so native `exists` and `isNull` queries can distinguish null from missing. A field's type and indexing representation must remain consistent within an index; incompatible later values fail indexing rather than changing the persisted schema. Changing the default analyser after indexing requires a physical profile rebuild.

Unpublishing removes indexed content through Orchard's ordinary indexing-task flow. Hard removal through `IContentManager.RemoveAsync` removes indexed content through Orchard's deferred content-index handler. Orchard Core 3.0.1 also queues a `Delete` indexing task for hard removal, but its background `ContentIndexingService` does not build a `BuildDocumentIndexContext` for that task. Hard-delete propagation therefore relies on Orchard's public content-removal lifecycle; direct task insertion is not a substitute for `IContentManager.RemoveAsync`.

Index data, schema manifests, and indexing cursors are kept below:

```text
<content-root>/App_Data/Sites/<tenant-key>/LeanCorpus/
    indexes/<index-key>/
    schemas/<index-key>.json
    state/<index-key>.json
```

Tenant and index keys are derived from the Orchard names using a readable prefix and hash, so raw names are not used as filesystem paths. Keep this tenant data with the rest of Orchard's persistent `App_Data` when backing up or moving a site.

Replacement shells belonging to the same root host and tenant directory share
one physical runtime per index. During ordinary shell turnover, the last cache
owner closes that runtime. Application shutdown closes admission across
historical and replacement shells, drains admitted operations and search leases,
then waits for physical close. A retained historical shell scope cannot reopen
an index after host shutdown. An independent root host in the same process cannot
attach to an already active writable tenant path; the provider returns a clear
ownership error. After the original root closes successfully, a new root can
open the path with a new runtime. Other tenants and different paths have
independent lifetimes. Close failures remain visible in ownership diagnostics.
When a failed close has still released the index files, the next shell opens the
index again. When it has not, every search and write of that tenant is refused
with an error that names the tenant, until the application restarts.

The provider uses the same internal physical owner as Community Server. The
owner controls the directory, writer and searcher generations; Orchard controls
tenant paths, schema, task cursors and visibility after indexing. A task cursor
advances only after both commit and the required refresh succeed.

Each active provider instance assumes exclusive ownership of its tenant's index and cursor files. Do not point multiple active Orchard processes at the same `App_Data` directory. The provider has no cross-process writer lease or distributed cursor coordination. A multi-node deployment needs independent per-node indexes and an explicit rebuild/replay plan after failover; otherwise use a search service that provides shared distributed ownership.

## Make LeanCorpus the default site search

Orchard's search page uses the site's default search index. To serve it from LeanCorpus without Lucene:

1. Reference the Orchard modules the site needs individually instead of `OrchardCore.Application.Cms.Targets`, which brings in the Lucene modules. Include `OrchardCore.Indexing`, `OrchardCore.Search` and this package.
2. Enable `Rowles.LeanCorpus.OrchardCore.Search`, create a **Content** index profile with provider **LeanCorpus**, select the published content types and analysed fields, then build it.
3. In the search settings, select the LeanCorpus profile as the default search index and grant anonymous visitors the search permission if the site is public.
4. Visit `/search`. Orchard generates the form action for the default profile, so visitors do not supply an index name.

The repository example `src/examples/Rowles.LeanCorpus.Example.Orchard` contains a setup recipe that does this, and a browser check covering publish, edit, unpublish, delete, restart and rebuild with no Lucene assemblies in the resolved dependencies or output.

## Configure generic site search

Edit the LeanCorpus index profile's provider settings:

- **Default analyser** is `standard` by default. `keyword` is also available.
- **Site-search fields** selects which indexed analysed-text fields participate in Orchard's generic search. Leaving the selection empty searches every indexed analysed-text field.

Changing the analyser after fields have been indexed requires a physical profile rebuild. Search fields must refer to fields present in the index schema and represented as analysed text. Keyword text fields remain available to native term queries, but are not part of generic analysed-text search.

Orchard's generic search service returns content item IDs, ordered by descending score with a stable ID tie-break. It caps each page at 100 results. Search text is limited to 4,096 characters and at most 64 distinct analysed tokens. The provider does not currently return highlights.

## Create a native LeanCorpus query

Create an Orchard query and select **LeanCorpus** as its source. Choose a LeanCorpus index profile and enter a bounded native query object. The editor validates the query against that index's persisted schema and adds the selected index name when it saves the query.

This query source uses LeanCorpus's native JSON format; it does not parse Orchard Lucene query syntax or provide a drop-in Lucene query migration. Switching providers does not migrate an existing Lucene profile or index: create a LeanCorpus profile and build it from Orchard content. Scores and result order differ, Lucene's tested DateTime lower-bound behaviour differs, and Lucene omits the explicit null field used by the LeanCorpus null marker.

For example, this matches analysed text in one field:

```json
{
  "query": {
    "type": "match",
    "field": "Article.Title",
    "value": "orchard search"
  },
  "skip": 0,
  "take": 20
}
```

Supported clause types are `match`, `term`, `range`, `exists`, `isNull`, `and`, `or`, `not`, `geoDistance`, and `vectorKnn`. Field names and supported operations are checked against the index schema. Boolean clauses accept 1 to 32 child clauses. Queries are limited to 16,384 JSON characters, nesting depth 16, and a `take` value of at most 100; `skip` is limited to 1,000,000. Vector queries must match the indexed dimensions, and their `topK` is limited to 100.

## Failure and recovery

The provider writes the schema and cursor files to a temporary file, flushes it, renames it into place and synchronises the parent directory. Orchard's task cursor is written only after the document batch has been committed and refreshed, so a failure replays work instead of skipping it. Replaying a batch replaces documents by ID and does not create duplicates.

Orchard Core 3.0.1 removes a document directly when content is deleted. Its content indexing service advances the cursor only for a batch with an indexable update. After a deletion the cursor can therefore lag behind even when the document is already absent from search. The next indexed update advances it past the deletion.

Rebuild recreates the schema directory if it is missing. It builds the replacement index beside the live one, stages its schema inside the replacement, rewinds the cursor to zero, then swaps the directories and publishes the staged schema. If the process stops part-way, the next access to the index finishes the swap or restores the previous index, and Orchard replays content from the rewound cursor. Deleting an index does not depend on that recovery succeeding.

If the disk fills, the failed batch is logged, the cursor does not advance and the last committed state remains searchable. Orchard retries the batch once space is available.

These behaviours have been tested by killing the process at each write and rebuild step on Linux and on Windows NTFS. They are not a power-loss guarantee: a power cut or hard reset can still lose acknowledged LeanCorpus commits, which is a Core limit. After an unrecoverable or corrupt index, delete or rebuild the profile from Orchard content.

## Validation and performance status

The functional browser test installs a test Orchard site with paired Lucene and LeanCorpus profiles, then checks search results through publish, update, unpublish, hard removal, reset, and index-queue processing. The provider unit and integration suite covers schema mapping, persistence, replacement, cursor safety, and failure recovery.

This package remains an opt-in preview. No release-qualified provider performance results are published, so this page makes no comparative latency, throughput, allocation or index-size claim. A historical local paired run is retained as maintainer evidence and is not a current release result.

For measurement requirements and reproducibility, see the [Performance overview](../performance.md) and [Benchmarking guide](../tips/03-benchmarking.md). Qualify the provider with a representative corpus and deployment topology before making a performance-based adoption decision.
