# Upgrade guide

Read the release changelog before upgrading a deployed index.

1. Check the target package and runtime versions in [Compatibility](compatibility.md).
2. Read the release entry for removed APIs, index-format changes and codec migrations.
3. Back up the index or retain a known-good commit before migration.
4. Test opening, searching and writing a copy of production data.
5. Deploy application and package changes together, then monitor recovery and merge diagnostics.

Use [CodecKit migrations](../contributors/codeckit/03-migrations.md) for binary-format work and [Changelog](../changelog/index.md) for release notes: [LeanCorpus 4.0.0](<../changelog/engine/4.0.0 - 2026-11-26.md>) and, for standalone analysis, [Rowles.Text 2.0.0](<../changelog/text/2.0.0 - 2026-11-26.md>).

## Telemetry subscriptions in 5.0

Core keeps the `LeanCorpusTelemetry` scope names. Meters and activity sources now carry their producer's informational version without build metadata. Update dashboards that selected an empty version.
Remove filters and grouping on `index.legacy_segment_count` from `leancorpus.index.position_contract.legacy_segments`. The counter still adds the number of segments and the inspection span retains the tag.
Subscribe separately to `Rowles.LeanCorpus.OrchardCore.Search` for the Orchard shared-close and ownership spans.

## Fuzzy search in 5.0

Fuzzy search counts letters. In 4.x it counted the bytes of UTF-8, where a letter outside ASCII takes two to four, so
`cafe~1` did not find `café`. No reindexing is needed, but results change:

- Words with letters outside ASCII match with fewer edits, so searches for them can find more. For English words nothing
  changes, except that they can also find words with an accent or another letter outside ASCII.
- `new FuzzyQuery(field, term)` and `QueryBuilder.Fuzzy(field, term)` always allowed two edits. Now a term of one or two
  letters allows none, and one of three to five letters allows one. Pass `maxEdits: 2` to keep two. The parser syntax
  `term~2` is unchanged.
- Two swapped letters that are next to each other are one edit. They were two, so `form~1` did not find "from". Searches,
  highlighting and spelling suggestions can find more words, and such words get a higher score.
- `LevenshteinAutomaton` accepts words by letters too, and so do `LevenshteinDistance.Compute` and `ComputeBounded` for
  letters that take two UTF-16 characters. `ComputeAscii` and `ComputeAsciiBounded` return -1 for every text that is not
  ASCII, unless the lengths alone decide the result.

## Spatial fields in 5.0

A spatial field holds one kind of value: Geo points, XY points, Geo shapes or XY shapes. Another kind is refused with an
`InvalidOperationException`. In 4.x it was refused only while the first documents were still buffered, so an index could
end up with several kinds that no merge could join. Such an index still opens, and accepts those kinds so that the
documents can be replaced. See [Geo and XY point kinds](../advanced/10-geo-search.md#geo-and-xy-point-kinds).

## Wildcards and ranges in 5.0

`QueryParser` prepares the text of wildcards, prefixes and ranges with the analyser, as it does with words. `Universit*`
finds "universities", where 4.x looked for a capital U and found nothing.

This also applies to fields with exact values. If you search a `StringField` with wildcards or ranges, name it, or `AB*`
becomes `ab*`:

```csharp
var parser = new QueryParser("body", new StandardAnalyser())
{
    FieldAnalysers = new Dictionary<string, IAnalyser> { ["code"] = new KeywordAnalyser() }
};
```

`IndexSearcher.Search` with query text uses one analyser for every field, so use a `QueryParser` for such an index.

The Studio over indexes that are registered in code has the same setting in `LeanCorpusIndexAdminOptions`. Fields of a
Server index need nothing, because the schema names their analysers.

A class derived from `QueryParser` that overrides `AnalyseMultiTerm(string)` or `AnalyseRangeBound(string)` no longer
compiles. Both now take the field name first. To use the text as typed, as in 4.x, return the term unchanged.

## Upgrading 4.x indexes to 5.0

LeanCorpus 5.0 writes postings version 5, a smaller layout for the `.pos`
file. It reads postings versions 1 to 4, so a 4.x index opens and searches
unchanged, and `IndexCompatibility.Check` reports a postings rewrite action from
version 4 to version 5. `IndexWriter` refuses to open a 4.x index until it has
been migrated, so a commit never mixes postings versions.

Migrate with `IndexCodecMigrator` or `leancorpus-cli migrate` (dry-run first).
The migration rewrites every segment's `.pos` file and leaves documents and
every other file unchanged. It is staged and resumable like the 3.x to 4.0
migration below.

Migration preserves every term's documents, frequencies, positions and payloads
exactly, and search results and scores are bit-for-bit identical to those from
the 4.1 writer. On a 215,778-document Wikipedia abstracts corpus the postings
file shrank from 109.2 MiB to 66.2 MiB, and the whole index from 238.7 MiB to
195.6 MiB.

An index written or migrated by 5.0 cannot be opened by 4.x. To roll back an
application deployment, restore the 4.x backup instead.

### Declaring sort and facet fields

In 4.x every `StringField`, `NumericField` and `Int64Field` wrote DocValues,
and stored strings were copied into binary DocValues. In 5.0 these fields write
DocValues only for the usages the schema declares, and sorting, collapsing,
faceting or aggregating on an undeclared field throws `FieldUsageException`:

```csharp
var schema = new IndexSchema();
schema.Add(new FieldMapping("category", FieldType.String) { Usage = FieldUsage.Facet });
schema.Add(new FieldMapping("price", FieldType.Numeric) { Usage = FieldUsage.Sort | FieldUsage.Facet });
var config = new IndexWriterConfig { Schema = schema };
```

To keep the 4.x behaviour for every field, set
`new IndexSchema { DefaultUsage = FieldUsage.Sort | FieldUsage.Facet }`.
Source-generated documents declare usage with the `Usage` property of
`[LeanString]` and `[LeanNumeric]`.

Migration infers each field's usages from the DocValues its 4.x segments hold
and records them in the index, so a migrated index sorts and facets exactly as
before, and writers opened on it without a schema keep the same usages.

Code changes:

- Remove `StringDocValues` and the `storeDocValues` arguments of `StringField`,
  `NumericField`, `Int64Field` and `TextField`; declare `FieldMapping.Usage`
  instead.
- Read stored values with stored fields rather than binary DocValues; stored
  strings are no longer mirrored there.
- Adding a usage to a populated field applies to new documents. Reindex the
  older documents before sorting or faceting on it.
- Replace `new AccentFoldingFilter()` with
  `new TextFoldingFilter(TextFolding.AccentsOnly)`. It gives the same terms, so
  the index does not have to be rebuilt.

## Upgrading from 4.3 to 4.4

LeanCorpus 4.4 reads and writes indexes from 4.0 to 4.3 without a migration.

Some calls now fail where they gave a wrong answer or damaged an index before:

- A LINQ query throws `NotSupportedException` for an operator that LeanCorpus
  cannot answer exactly, and throws when it is cancelled or runs out of time. A
  query without `Take` returns every match, not the first 10,000.
- `AddIndexes` refuses an index whose text was analysed in another way than the
  writer would. Reindex it, or use the same analysers.
- `IndexBackup.Restore` refuses to replace an index that a writer has open.

Some searches return different results or scores, because they were wrong before:

- `SpanOrQuery` adds up the scores of the words that a document has.
- In query text, `(york^2)^3` has a boost of 6.
- Sorting by a number that is only stored as text no longer reads commas as
  digits.

Index these fields again to get the corrected results:

- Fields that use `KStemmer`. An index from before 4.4 kept words such as
  `children` and `feet`, and searches now look for their stems.
- Fields that use `MetaphoneFilter`.
- Fields that use `HtmlStripCharFilter`, if their text has entities such as
  `&eacute;` or a `<` that starts no tag.
- Fields whose schema mapping names an analyser. It was ignored before, so the
  writer now refuses the index. Index the documents again, or remove the analyser
  from the mapping.

A load with few commits takes somewhat longer, because segments are merged while
documents are added. It leaves far fewer segments.

Update `LeanCorpus.SourceGen` to 1.2.0 at the same time if you search dates with
LINQ, and rebuild the generated maps.

## Upgrading from 4.2 to 4.3

LeanCorpus 4.3 reads and writes indexes from 4.0 to 4.2 without a migration, and
4.2 can still use an index that 4.3 has written. No public API was removed.

Some searches return different results or scores, because they were wrong before:

- `SpanNearQuery` counts slop over the whole match, not for each gap. An ordered
  query of three or more clauses may need a larger slop.
- `TermRangeQuery` returns and counts each document once.
- `IndexWriterConfig.Similarity` now has an effect. It is used for scoring unless
  the searcher sets its own.
- A phrase no longer matches across two values of a repeated text field. This
  applies to documents indexed with 4.3. Set
  `IndexWriterConfig.RepeatedValuePositionGap` to `0` if the values are pieces of
  one text.

File contents are checked in the background after an index opens. Damage found
then is reported to `IndexSearcherConfig.FileDamaged`, and searches continue. Set
`FileCheckMode` to `OnOpen` to check everything first and fall back to an older
commit, as before.

Reindex these from the original data:

- Fields that use `LengthFilter`, `KeepWordFilter` or `TypeTokenFilter`.
- Polygons with holes, and shapes across the Date Line, if you use `Contains`
  searches with a circle.
- Indexes that were merged with `StorePayloads` on.
- Documents that were lost from an index with document blocks. See the release
  notes.

## Upgrading 3.1.1 indexes to 4.0

LeanCorpus 4.0 reads supported 3.x indexes and can migrate them through
`IndexCodecMigrator`. Run compatibility inspection and a dry-run plan on a copy
before executing migration. Keep the original backup until the migrated copy
has passed deep validation and application search checks. Migration publishes
its new commit after its referenced files are durable; retained older commits
remain available until the normal retention policy removes them.

The current 4.0 writer uses stored-fields body v5 and Sorted DocValues v3.
Readers retain stored-fields v1-v4 support, including the intermediate v4
layout. A 3.1.1 fixture therefore migrates stored fields from v3 directly to
v5 and Sorted DocValues from v2 to v3. The stored-fields data and index files
are rewritten together. Legacy segment deletion state is recorded explicitly
in the migrated commit, preserving the original live-document set.

Downgrading an index written or migrated by 4.x to a 3.x reader is unsupported.
To roll back an application deployment, restore the preserved 3.x backup rather
than opening the 4.x output with the older writer. Rowles.Text has its own
package version and release boundary.

## BBQ-containing indexes in 4.0

LeanCorpus 4.0 keeps historical BBQ data readable and searchable with its
existing scorer. Any committed BBQ field makes the containing index read-only:
writer opening, mutation, import, merge and migration are rejected before
persistent changes, including a no-op migration. This applies to mixed indexes
and BBQ fields whose documents have all been deleted.

New vector output is Float32, searched exactly unless the opt-in Float32 vector
graph (`BuildHnswOnFlush`) is enabled; an index with `.vgr` graph files needs
4.0 or later. New Int8 and `.hnsw` graph writes are retired. Historical Int8 vectors remain readable and use exact scoring on
their decoded stored values; this does not recover the source Float32 ranking.
Historical Int8 `.vq` v1/v2 can still be structurally migrated to v3/tag 1
without requantisation. Merging historical Int8 decodes the stored values and
writes Float32 `.vec` v2. These compatibility paths do not create new Int8
encoding.

To continue indexing data from an old BBQ index, rebuild a separate Float32
index from the original documents and embeddings. BBQ decoding cannot recover
the original component magnitudes, so do not use decoded BBQ vectors as a
substitute for the source embeddings. See [CodecKit migrations](../contributors/codeckit/03-migrations.md)
and [ADR042](../articles/ADRs/ADR042-bbq-v3-osq-canonical-int8.md).

## Reindexing for preserved stop-word positions

LeanCorpus 4.0 and Rowles.Text 2.0 preserve position gaps when analysis removes
stop words. For example, `said the government` retains a gap between `said` and
`government`, so it no longer matches the exact phrase `"said government"`.
Query analysis follows the same rule: `"said the government"` uses positions
0 and 2.

Existing indexes must be rebuilt from the original text to receive corrected
positions. Removed positions cannot be recovered from postings, so codec
migration cannot repair them. Retain the original index or a backup, build a
separate index from source text with the corrected analyser, verify representative
phrase queries, then switch the application to that index.

Until reindexed, quoted phrases containing stop words can miss old segments
because query analysis now preserves gaps that those segments collapsed. Old
segments also retain false positives for phrases without stop words. A mixed
index can therefore return different phrase matches from old and new segments.
There is no per-segment query compatibility shim.

New flushes record `PositionContract` in `.seg` metadata. An absent marker means
legacy; the marker describes the writer's position contract, not the analyser
used. A merge keeps the marker only when every source is marked. Codec migration
carries the existing value and never stamps an old segment as corrected.

Index checks, format inspection, compatibility reports and migration plans emit
warning `LLIDX052` with `ReindexRecommended` guidance for unmarked segments. The
index **may be affected**, since it might not have used stop-word removal. This
warning does not change compatibility status, block an otherwise executable
migration, or prevent strict writers from appending to mixed indexes. Other
codec compatibility requirements still apply.

Inspection records observed legacy segments in
`leancorpus.index.position_contract.legacy_segments`. Repeated inspections count repeated observations.
Term score explanations also include the warning for an unmarked segment,
without changing the score. See [ADR043](../articles/ADRs/ADR043-position-increments-survive-token-removal.md).

## Stemmers and analysis identities

LeanCorpus 4.0 and Rowles.Text 2.0 run the official Snowball 3.2.0 algorithms
for the English (Porter2), French, German, Spanish, Italian, Portuguese, Dutch,
Russian and Arabic stemmers. The 3.x stemmers differed from Snowball on between
2,251 (English) and 21,120 (Dutch) words of the published word lists, so many
stems change. `StemmedAnalyser` moves from the original Porter algorithm to
Porter2; `StemmerAnalyser.Porter()` and `PorterStemmerFilter` keep the original
algorithm. The German stop words also gained `ans`, `aufs`, `ins` and `vom`.
Fields analysed with any of these must be reindexed from source for queries to
match old and new documents consistently. Stemming for these languages is also
slower than in 3.x, which is the cost of matching Snowball exactly. See
[ADR050](../articles/ADRs/ADR050-snowball-stemmers-and-analysis-identities.md).

Each 4.0 commit records the analysis identity of every analysed field, and
`IndexWriter` refuses to analyse a field whose identity would change, with
`AnalysisIdentityMismatchException`. An index written before 4.0 has no
recorded identities, and codec migration carries them over unchanged, so a
migrated 3.1.1 index has none either. The writer therefore refuses to analyse
any field into it. Either:

- reindex from the original text into a new 4.0 index (recommended, and
  required anyway for corrected stems and stop-word positions); or
- set `IndexWriterConfig.AcceptAnalysisIdentityChanges = true` to record the
  current identities and keep writing. Existing terms are not reanalysed, so
  old and new documents keep their different stems and positions.

Check a query analyser against an index with
`IndexAnalysisIdentities.EnsureCompatible(directory, field, analyser)`. See
[Analysis identities and reindexing](../analysis/01-analysers.md#analysis-identities-and-reindexing)
and [ADR051](../articles/ADRs/ADR051-index-analysis-identity-enforcement.md).

## Score and result changes without reindexing

Some 4.0 query changes alter scores, rankings or matches on existing indexes
without any reindexing: phrase queries score by phrase frequency, prefix,
wildcard, regexp and fuzzy expansions score with global document frequency,
Boolean clause boosts apply on every path, span clauses score with their own
term frequencies, regexp queries match whole terms, and wildcard `?` matches
one Unicode character on every route. Compare relevance-sensitive results
after upgrading. See the [LeanCorpus 4.0.0 release notes](<../changelog/engine/4.0.0 - 2026-11-26.md>).
