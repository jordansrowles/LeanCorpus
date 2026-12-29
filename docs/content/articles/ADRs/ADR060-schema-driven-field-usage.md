---
adr: ADR060
title: "Sort and facet structures follow a persisted, schema-declared field usage"
date: 2026-12-11
status: Accepted
last-updated: 2026-12-29
version-added: v5.0.0
summary: "Fields declare FieldUsage.Sort and FieldUsage.Facet in IndexWriterConfig.Schema; the writer builds only the doc values those usages need, records the usages per segment and per commit, and the searcher refuses sort, facet, collapse and aggregation on a field a segment wrote without them. 4.x indexes have their usages inferred during migration."
areas: [indexing, search, compatibility, storage]
depends-on: [ADR025, ADR058]
relates-to: [ADR036]
---

# ADR060: Sort and facet structures follow a persisted, schema-declared field usage

- **Date:** 2026-12-11
- **Status:** Accepted

## Context

In 4.x every keyword and numeric field writes doc values whether or not anything reads them. A
`StringField` writes sorted, sorted-set and binary doc values; `Int64Field` and `NumericField`
write numeric and sorted-numeric doc values; and every stored string is mirrored into binary doc
values. On the #139 corpus these structures are about 9.3 MiB of live bytes that Lucene.NET and
Tantivy do not write (ADR058, item 3).

The per-field switches that controlled them (`StringDocValues`, `storeDocValues`) describe storage
rather than intent, sit on each field instance rather than in the schema, and are not recorded in
the index. A field written without doc values in one segment and with them in another sorts and
facets silently wrong: documents from the first segment behave as missing. Changing the defaults
without a recorded declaration would turn that into the normal case.

## Decision

1. **Declaration.** `FieldMapping.Usage` takes a `[Flags] FieldUsage` of `None`, `Sort` and
   `Facet`. `IndexSchema.DefaultUsage` applies to fields the schema does not map. Phrase and
   highlight support stay on `FieldIndexOptions`, and retrieval stays `IsStored`.
2. **Structures.** The writer builds only what the usage needs:

   | Field | `Sort` | `Facet` |
   | --- | --- | --- |
   | `StringField` | sorted doc values, and sorted-set doc values for documents with several values | sorted-set doc values |
   | `Int64Field`, `NumericField` | numeric and sorted-numeric doc values | the same |

   Text, stored-only, binary, address, spatial and vector fields keep their own structures and are
   recorded as `None`. Stored strings are no longer mirrored into binary doc values; binary values
   still are. The index sort fields are sortable without a declaration.
3. **Removed switches.** `StringDocValues` and the `storeDocValues` constructor parameters of
   `StringField`, `Int64Field`, `NumericField` and `TextField` are removed.
4. **Effective usage.** For each field the writer uses the schema mapping, else the usage recorded
   in the last commit, else `IndexSchema.DefaultUsage` (`None`). A writer reopened without a schema
   keeps writing what the index already declares. `AddIndexes` adopts the usages the imported
   commit declares (or, without a commit record, its merged segment's): a field the writer's schema
   maps keeps its configured usage, and any other field takes the union of its current and imported
   usages, so documents added afterwards build what the imported content serves. A writer buffer
   keeps the usage it started a field with, so each segment's record stays true.
5. **Persistence.** Every segment records the usage of every field it wrote
   (`SegmentInfo.FieldUsages`), and every commit records the writer's effective usages
   (`CommitData.FieldUsages`). A merge records, per field, the usages common to all its inputs.
   Segments without the record are legacy and are not checked. A segment record must cover every
   indexed field with a defined usage; one that omits an indexed field, names an empty field or
   holds unknown bits is rejected when read, because a missing entry would otherwise read as a field
   absent from the segment. Extra entries, such as stored-only fields, are allowed.
6. **Enforcement.** The searcher throws `FieldUsageException` when a segment holds the field but
   wrote it without an accepted usage: sorting and collapsing need `Sort`; value facets need
   `Facet`; range and date facets and numeric aggregations accept either, both through
   `SearchWithAggregations` and the post-hoc `NumericAggregator.Aggregate` overloads. A field no
   segment holds is not refused, so sparse fields behave as before. Function scores are not checked because they
   fall back to stored values.
7. **Migration.** `IndexCodecMigrator` infers each 4.x segment's usages from the doc values it
   holds (sorted or binary doc values give `Sort`, sorted-set gives `Facet`, numeric doc values give
   both), and records their union as the migrated commit's usages. Migrated indexes sort and facet
   exactly as before.
8. **Consumers.** `LeanStringAttribute` and `LeanNumericAttribute` gain `Usage`, which the source
   generator emits into `CreateSchema`; a stored-only decimal cannot declare one (LCGEN015). The
   Community Server maps a definition's doc values capability to `Sort | Facet`, and the Orchard
   Core provider and CLI presets declare `Sort | Facet` for every field.

## Rationale

Declaring intent in the schema keeps one source of truth for what a field is for, and lets the
writer choose the storage. Recording the usage in the index turns a silent wrong answer into a
clear error that names the field, the missing usage and the fix. Checking per segment, and only
where the field exists, keeps sparse fields and legacy segments working. Inferring usages from the
structures already present makes migration exact without asking users to restate their schema.

Building usage structures retroactively for older segments was considered and deferred: it needs a
segment rewrite path with its own durability story. Until then, adding a usage to an existing field
requires reindexing the documents written before the declaration.

## Consequences

- Fields sort, facet, collapse or aggregate only when declared; undeclared queries fail with
  `FieldUsageException` instead of returning partial results.
- Keyword and numeric fields without a declaration write no doc values, and stored strings write
  no binary doc values.
- Adding a usage to a populated field needs a reindex of the older documents. A backfill rewrite is
  follow-up work.
- The Server's `DocValues` definition flag keeps its contract for now; renaming it to usage terms is
  follow-up work.
- Commit metadata and segment metadata gain an optional `FieldUsages` map; 4.x readers are not
  affected because 5.0 indexes are already unreadable by 4.x (ADR058).

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-11 | Accepted | Original decision recorded as built. | #146 |
| 2026-12-11 | Amended | `AddIndexes` adopts imported usages; post-hoc aggregation is enforced; segment usage records are validated. | #146 |
| 2026-12-25 | Amended | A sortable string field keeps every value of a document that has several, so a sort can use the lowest or the highest. | 5.0.0 |
| 2026-12-29 | Amended | The diagnostic for a usage on a stored-only field is LCGEN015, because 4.4.0 uses LCGEN014 for an invalid numeric encoding. | 5.0.0 |
