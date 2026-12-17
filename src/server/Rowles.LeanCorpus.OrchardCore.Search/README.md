# LeanCorpus.OrchardCore.Search

Embedded Orchard Core 3.0.1 content indexing and site search on .NET 10 and 11.
Enable `Rowles.LeanCorpus.OrchardCore.Search`, create a Content index using
LeanCorpus, select the published types and analysed fields, rebuild, then
select the profile as the default site search index. Visit `/search` as a visitor.

Keep one active Orchard process per tenant directory. The package pins Core
exactly because it uses internal runtime APIs. Upgrade both together.
Rebuild from Orchard content when migrating from Lucene. Existing Lucene
indexes and stored query syntax are incompatible. The example under
`src/examples/Rowles.LeanCorpus.Example.Orchard` includes a setup recipe.
