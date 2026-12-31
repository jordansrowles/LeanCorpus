---
title: Feature comparison
_description: Compare LeanCorpus with Lucene.NET 4.8 and current Java Lucene.
---

# Feature comparison

LeanCorpus covers the core indexing and search capabilities expected from a
Lucene-style engine while adding .NET-specific features such as Native AOT
support, asynchronous APIs, source-generated mapping, and first-class
operational tooling. This page compares it with Lucene.NET and Java Lucene by
user-visible capability rather than class-for-class API parity.

| Mark | Meaning |
|---|---|
| `✔` | A direct equivalent is available. |
| `◐` | A comparable capability is available, but the API or behaviour is not equivalent. |
| `❌` | No equivalent is currently available. |

Lucene.NET refers to the currently packaged 4.8.0-beta00018 line
([documentation](https://lucenenet.apache.org/docs/4.8.0-beta00018/)). Lucene
(Java) refers to Lucene 10.6.0
([documentation](https://lucene.apache.org/core/10_6_0/)). The LeanCorpus
columns were audited against the 5.0 development source on 12 December 2026; the Lucene
columns were last audited on 18 November 2026.

For package and index compatibility between LeanCorpus releases, see
[Compatibility](../reference/compatibility.md).

---

## Headline comparison

| Capability | LeanCorpus | Lucene.NET 4.8 | Java Lucene | Notes |
|---|---|---|---|---|
| Text indexing and search | ✔ | ✔ | ✔ | Documents, fields, postings, term dictionaries, and common query types. |
| Asynchronous indexing | ✔ | ❌ | ❌ | `ValueTask` admission and completion over synchronous indexing, plus bounded `IAsyncEnumerable<T>` ingestion. |
| Streaming search | ✔ | ❌ | ❌ | Asynchronous and segment-by-segment result streams with resource controls. |
| Native AOT | ✔ | ❌ | ❌ | Trim-safe core and reflection-free serialisation paths. |
| Source-generated document mapping | ✔ | ❌ | ❌ | Compile-time field descriptors and schema validation. |
| Vector and hybrid search | ✔ | ❌ | ✔ | Exact Float32 search, an opt-in vector graph, historical quantised-vector reads, filtering, and reciprocal-rank fusion. |
| Modern query families | ✔ | ◐ | ✔ | Includes intervals, function scoring, rescoring, and disjunction max. |
| Faceting and aggregations | ✔ | ✔ | ✔ | Term, hierarchy, drill-sideways, range and date facets, histograms, numeric and geo aggregations. |
| Analysis and language support | ✔ | ✔ | ✔ | Broad core coverage, optional CJK and South-East Asian language packs, and some specialised Java filters absent. |
| Backup and codec migration | ✔ | ❌ | ❌ | Manifest-backed backup, compatibility checks, inspection, and staged migration. |
| OpenTelemetry and search diagnostics | ✔ | ❌ | ❌ | Activities, metrics, Store and commit diagnostics, slow-query records, analytics, and typed index reports. |
| Desktop index browser | ❌ | ✔ | ✔ | Lucene provides Luke; LeanCorpus provides CLI inspection and a terminal workbench instead. |

LeanCorpus is designed for current .NET deployment rather than API
compatibility with Lucene.NET. Some familiar Lucene capabilities therefore use
a different shape: for example, a hybrid highlighter rather than Java Lucene's
exact Unified Highlighter, and a `GeoPointField` backed by a BKD tree rather
than the `LatLonPoint` API. These are marked comparable where the distinction
matters.

---

## Text Analysis

### Analysers

| Feature | In LeanCorpus | In Lucene.NET | In Lucene (Java) | Notes |
|---|---|---|---|---|
| Standard analyser | ✔   `StandardAnalyser` | ✔ | ✔ | Lucene: `StandardAnalyzer` |
| Whitespace analyser | ✔   `WhitespaceAnalyser` | ✔ | ✔ | Lucene: `WhitespaceAnalyzer` |
| Simple analyser | ✔   `SimpleAnalyser` | ✔ | ✔ | Lucene: `SimpleAnalyzer`; letter-only and lowercase |
| Keyword analyser | ✔   `KeywordAnalyser` | ✔ | ✔ | Lucene: `KeywordAnalyzer`; single-token passthrough |
| Stemmed analyser | ✔   `StemmerAnalyser` / `StemmedAnalyser` | ◐ | ◐ | `StemmerAnalyser` wraps any `ISpanStemmer`; `StemmedAnalyser` is the English Porter2 pipeline. Lucene composes an `Analyzer` with stemming filters. |
| Language analyser (per-language pipelines) | ✔   `LanguageAnalyser` / `AnalyserFactory` | ✔ | ✔ | Lucene language-specific `Analyzer` implementations; EN, FR, DE, ES, IT, PT, NL, RU, AR, EL, CS, PL, HU, RO, SV, DA, NO, FI, SK, ZH, JA, KO, TH, LO, MY, KM |
| Optional language packs | ✔   `LeanCorpus.Chinese`, `.Japanese`, `.Korean`, `.SouthEastAsian` / `AnalyserFactory.UseLexicon` | ◐ | ◐ | Data-only lexicon packages registered explicitly; the pack identity becomes part of the analysis identity. Lucene ships dictionaries inside its analysis modules. |
| ICU analyser (ICU tokenisation) | ✔   `IcuAnalyser` / `IcuTokeniser` | ✔ | ✔ | Unicode segmenter-backed |
| Custom analyser composition | ✔   `Analyser` / `AnalyserFactory` | ✔ | ✔ | |
| Per-field analyser overrides | ✔   `IndexWriterConfig.FieldAnalysers` | ✔ | ✔ | |
| Token budget / truncation policy | ✔   `MaxTokensPerDocument` / `TokenBudgetPolicy` | ❌ | ❌ | Truncates or throws when a document exceeds its index-time token limit. |
| Character-level filters (applied before tokenisation) | ✔   `IndexWriterConfig.CharFilters` | ✔ | ✔ | Ordered character-filter pipeline before analyser tokenisation. |
| Span-based analysis API | ✔   `ISpanTokeniser` / `ISpanTokenFilter` / `ISpanTokenSink` | ❌ | ❌ | Low-allocation, span-based token processing surface. |
| Collation-key analysis | ❌ | ❌ | ✔ | No locale-aware collation-key analyser. |
| Query auto-stop-word analysis | ❌ | ❌ | ✔ | No automatic high-frequency query-term suppression. |

---

### Tokenisers

| Feature | In LeanCorpus | In Lucene.NET | In Lucene (Java) | Notes |
|---|---|---|---|---|
| Standard tokeniser | ✔   `Tokeniser` | ✔ | ✔ | Lucene: `StandardTokenizer` |
| Whitespace tokeniser | ✔   `WhitespaceTokeniser` | ✔ | ✔ | Lucene: `WhitespaceTokenizer` |
| Keyword tokeniser | ✔   `KeywordTokeniser` | ✔ | ✔ | Lucene: `KeywordTokenizer` |
| Letter tokeniser | ✔   `LetterTokeniser` | ✔ | ✔ | Lucene: `LetterTokenizer` |
| N-gram tokeniser | ✔   `NGramTokeniser` | ✔ | ✔ | Lucene: `NGramTokenizer` |
| Edge n-gram tokeniser | ✔   `EdgeNGramTokeniser` | ✔ | ✔ | Lucene: `EdgeNGramTokenizer` |
| CJK bigram tokeniser | ✔   `CJKBigramTokeniser` | ✔ | ✔ | Lucene: `CJKBigramTokenizer` |
| Chinese lexicon tokeniser | ✔   `ChineseLexiconTokeniser` | ✔ | ✔ | Greedy longest-match segmentation with unigram fallback |
| Chinese word-graph tokeniser | ✔   `ChineseWordGraphTokeniser` | ✔ | ✔ | Frequency-based segmentation over a jieba-format dictionary, such as the Chinese language pack. |
| Japanese morphological tokeniser | ✔   `JapaneseTokeniser` | ✔ | ✔ | Least-cost Viterbi segmentation over a `.jlc` lattice codec; MeCab dictionaries, including the Japanese language pack, compile to codec version 2. |
| Korean morphological tokeniser | ✔   `KoreanTokeniser` | ❌ | ✔ | Lattice segmentation with decompounding over the Korean language pack (mecab-ko-dic). Lucene (Java): Nori; Lucene.NET 4.8 predates it. Without the pack, Korean uses `CJKBigramTokeniser`. |
| ICU tokeniser (Unicode segmenter) | ✔   `IcuTokeniser` / `UnicodeTokenisation` | ✔ | ✔ | |
| Thai tokeniser | ✔   `ThaiTokeniser` | ✔ | ✔ | Lucene: `ThaiTokenizer` |
| Lao, Burmese and Khmer segmentation | ✔   `ScriptDictionaryTokeniser` | ✔ | ✔ | Lexicon-free or dictionary-backed with the South-East Asian language pack. Lucene: `ICUTokenizer` dictionary segmentation. |
| URL/email heuristic tokeniser | ✔   `UrlEmailTokeniser` | ✔ | ✔ | Lucene uses `UAX29URLEmailTokenizer`; LeanCorpus preserves these terms with local Unicode-aware heuristics and does not claim UAX #29 conformance. |
| Wikipedia tokeniser | ✔   `MediaWikiTokeniser` | ✔ | ✔ | Lucene: `WikipediaTokenizer` |
| Pattern tokeniser | ✔   `PatternTokeniser` | ✔ | ✔ | Lucene: `PatternTokenizer` |
| Path-hierarchy tokeniser | ✔   `PathTreeTokeniser` | ✔ | ✔ | Lucene: `PathHierarchyTokenizer`; adds suffix mode, depth payloads, root-aware parsing |
| Classic tokeniser | ❌ | ✔ | ✔ | Lucene: legacy `ClassicTokenizer`; use the standard tokeniser for new applications. |

---

### Token Filters

| Feature | In LeanCorpus | In Lucene.NET | In Lucene (Java) | Notes |
|---|---|---|---|---|
| LowercaseFilter | ✔   `LowercaseFilter` | ✔ | ✔ | |
| StopFilter | ✔   `StopWordFilter` | ✔ | ✔ | |
| PorterStemFilter | ✔   `PorterStemmerFilter` | ✔ | ✔ | |
| ASCIIFoldingFilter, ICUFoldingFilter | ✔   `TextFoldingFilter` | ✔ | ✔ | Latin, Greek, Cyrillic, Arabic and Hebrew in one filter, with presets that keep letters such as `ñ` and `å`. Symbols and circled numbers stay. See [Text folding](../analysis/03-token-filters.md#text-folding). |
| SynonymGraphFilter | ✔   `SynonymGraphFilter` + `SynonymMap` | ✔ | ✔ | |
| LengthFilter | ✔   `LengthFilter` | ✔ | ✔ | |
| TruncateTokenFilter | ✔   `TruncateTokenFilter` | ✔ | ✔ | |
| UniqueTokenFilter | ✔   `UniqueTokenFilter` | ✔ | ✔ | |
| DecimalDigitFilter | ✔   `DecimalDigitFilter` | ✔ | ✔ | |
| ReverseStringFilter | ✔   `ReverseStringFilter` | ✔ | ✔ | |
| ElisionFilter | ✔   `ElisionFilter` | ✔ | ✔ | French elision |
| KeywordMarkerFilter | ✔   `KeywordMarkerFilter` | ✔ | ✔ | |
| ShingleFilter | ✔   `ShingleFilter` | ✔ | ✔ | |
| WordDelimiterGraphFilter | ✔   `WordDelimiterFilter` | ✔ | ✔ | |
| FlattenGraphFilter | ✔   `FlattenGraphFilter` | ✔ | ✔ | |
| KeepWordFilter | ✔   `KeepWordFilter` | ✔ | ✔ | |
| LimitTokenCountFilter | ✔   `LimitTokenCountFilter` | ✔ | ✔ | |
| TypeTokenFilter | ✔   `TypeTokenFilter` | ✔ | ✔ | |
| HunspellStemFilter | ✔   `HunspellStemFilter` + `HunspellDictionary` | ✔ | ✔ | |
| Metaphone phonetic filter | ✔   `MetaphoneFilter` | ✔ | ✔ | |
| Phonetic alternates (Beider-Morse style) | ✔   `PhoneticAlternatesFilter` + `PhoneticEncoding` | ✔ | ✔ | Emits bounded phonetic expansions at same position |
| ClassicFilter | ✔   `ClassicFilter` | ✔ | ✔ | |
| CachingTokenFilter | ✔   `CachingTokenFilter` | ✔ | ✔ | |
| CommonGramsFilter | ✔   `CommonGramsFilter` | ✔ | ✔ | |
| HyphenatedWordsFilter | ✔   `HyphenatedWordsFilter` | ✔ | ✔ | |
| PatternReplaceFilter | ✔   `PatternReplaceFilter` | ✔ | ✔ | |
| Generic stem token filter | ✔   `StemTokenFilter` / `SnowballStemmer` | ✔ | ✔ | Lucene: `SnowballFilter` |
| Morfologik dictionary stemmer | ❌ | ✔ | ✔ | Lucene: `MorfologikFilter` / `DictionaryStemmer` |
| Normalisation filters (Arabic, German, Hindi, Indic) | ❌ | ✔ | ✔ | Backlog |
| Scandinavian normalisation and folding | ❌ | ✔ | ✔ | Backlog |
| Compound-word decomposition | ❌ | ◐ | ✔ | Dictionary and hyphenation decomposition are not available. |
| Payload construction filters | ❌ | ◐ | ✔ | Payloads are supported in postings, but specialised payload filters are absent. |
| Specialised graph and conditional filters | ❌ | ❌ | ✔ | Includes concatenate-graph, protected-term, and conditional filtering. |
| MinHash and Word2Vec synonym filters | ❌ | ❌ | ✔ | No equivalent specialised filters. |

---

### Character Filters

| Feature | In LeanCorpus | In Lucene.NET | In Lucene (Java) | Notes |
|---|---|---|---|---|
| HTMLStripCharFilter | ✔   `HtmlStripCharFilter` | ✔ | ✔ | |
| MappingCharFilter | ✔   `MappingCharFilter` | ✔ | ✔ | |
| PatternReplaceCharFilter | ✔   `PatternReplaceCharFilter` | ✔ | ✔ | |

---

### Stemmers

| Feature | In LeanCorpus | In Lucene.NET | In Lucene (Java) | Notes |
|---|---|---|---|---|
| English (Porter / Snowball) | ✔   `EnglishStemmer`, `PorterStemmer` | ✔ | ✔ | `EnglishStemmer` is Snowball 3.2.0 Porter2; `PorterStemmer` is the original Porter |
| Light English (minimal) | ✔   `LightEnglishStemmer` | ✔ | ✔ | Krovetz-inspired light |
| KStem (English) | ✔   `KStemmer` + `KStemLexicon` | ✔ | ✔ | Krovetz stemmer |
| French | ✔   `FrenchStemmer` | ✔ | ✔ | Official Snowball 3.2.0 algorithm |
| German | ✔   `GermanStemmer` | ✔ | ✔ | Official Snowball 3.2.0 algorithm |
| Spanish | ✔   `SpanishStemmer` | ✔ | ✔ | Official Snowball 3.2.0 algorithm |
| Italian | ✔   `ItalianStemmer` | ✔ | ✔ | Official Snowball 3.2.0 algorithm |
| Portuguese | ✔   `PortugueseStemmer` | ✔ | ✔ | Official Snowball 3.2.0 algorithm |
| Dutch | ✔   `DutchStemmer` | ✔ | ✔ | Official Snowball 3.2.0 algorithm |
| Russian | ✔   `RussianStemmer` | ✔ | ✔ | Official Snowball 3.2.0 algorithm |
| Arabic | ✔   `ArabicStemmer` | ✔ | ✔ | Official Snowball 3.2.0 algorithm |
| Greek | ✔   `GreekStemmer` | ✔ | ✔ | Official Snowball 3.2.0 algorithm. Lucene uses its own Greek stemmer |
| Czech | ✔   `CzechStemmer` | ✔ | ✔ | Official Snowball 3.2.0 algorithm. Lucene uses its own Czech stemmer |
| Polish | ✔   `PolishStemmer` | ✔ | ✔ | Official Snowball 3.2.0 algorithm. Lucene uses Stempel |
| Hungarian | ✔   `HungarianStemmer` | ✔ | ✔ | Official Snowball 3.2.0 algorithm |
| Romanian | ✔   `RomanianStemmer` | ✔ | ✔ | Official Snowball 3.2.0 algorithm |
| Swedish | ✔   `SwedishStemmer` | ✔ | ✔ | Official Snowball 3.2.0 algorithm |
| Danish | ✔   `DanishStemmer` | ✔ | ✔ | Official Snowball 3.2.0 algorithm |
| Norwegian | ✔   `NorwegianStemmer` | ✔ | ✔ | Official Snowball 3.2.0 algorithm |
| Finnish | ✔   `FinnishStemmer` | ✔ | ✔ | Official Snowball 3.2.0 algorithm |
| Slovak | ✔   `SlovakStemmer` | ❌ | ❌ | Lucene has no Slovak stemmer; its closest is the Czech stemmer. |
| Chinese | ◐   `ChineseStemmer` | ✔ | ✔ | Identity no-op adapter; Chinese word segmentation is handled by `ChineseLexiconTokeniser` or `ChineseWordGraphTokeniser` |
| Japanese | ◐   `JapaneseStemmer` | ✔ | ✔ | Identity no-op adapter; Japanese segmentation is handled by `JapaneseTokeniser` |
| Korean | ◐   `KoreanStemmer` | ✔ | ✔ | Identity no-op adapter; Korean segmentation is handled by `KoreanTokeniser` with the Korean language pack, or `CJKBigramTokeniser` without it |
| Hindi | ❌ | ✔ | ✔ | Backlog |
| Turkish | ❌ | ✔ | ✔ | Backlog |

---

### Unicode scalars and source offsets

Rowles.Text 2.0 and LeanCorpus 4.0 use Unicode scalar values for letter, digit,
case and punctuation classification. NGram and EdgeNGram gram sizes, LengthFilter
bounds and TruncateTokenFilter limits count scalars, not UTF-16 code units.
Token offsets remain UTF-16 indices into the original source. Truncation preserves
both incoming source offsets, even when preceding filters have changed text length.

Malformed UTF-16 is processed deterministically: each isolated surrogate consumes
one code unit, is not assigned a Unicode category, and is copied unchanged by text
transformations. Valid surrogate pairs are never split. ReverseStringFilter reverses
scalars, not grapheme clusters. Reversing valid text twice restores it exactly;
reversing broken surrogate units can join them into a valid pair, so malformed text
need not have that property.

TextFoldingFilter uses its own tables from Unicode 17, so the result does not depend
on the operating system or the .NET version. Text on either side of an isolated
surrogate is folded independently.

Existing indexes are not automatically rewritten. An index built with an affected
older analysis configuration may need reindexing to restore exact index/query
analyser parity, particularly for supplementary text and the corrected truncation
semantics. These changes introduce no codec format change or postings migration.

---

## Field Types / Document Model

| Feature | In LeanCorpus | In Lucene.NET | In Lucene (Java) | Notes |
|---|---|---|---|---|
| Document model | ✔   `LeanDocument` | ✔ | ✔ | |
| TextField | ✔   `TextField` | ✔ | ✔ | Tokenised; the two-argument constructor stores by default. |
| StringField | ✔   `StringField` | ✔ | ✔ | Exact match; sorted or sorted-set DocValues only for declared sort or facet usages |
| NumericField | ✔   `NumericField` | ✔ | ✔ | BKD-indexed; numeric DocValues only for declared sort or facet usages |
| Int64Field | ✔   `Int64Field` | ◐ | ✔ | Dedicated signed 64-bit field; Lucene.NET uses its older numeric field APIs. |
| StoredField | ✔   `StoredField` | ✔ | ✔ | Stored-only |
| VectorField | ✔   `VectorField` | ❌ | ✔ | `float[]` for exact cosine kNN; Lucene.NET 4.8 has no vector-search API. |
| Byte-vector field | ❌ | ❌ | ✔ | Lucene (Java): `KnnByteVectorField`. |
| Float and double range fields | ❌ | ❌ | ✔ | Lucene (Java): `FloatRange` / `DoubleRange` and their DocValues fields. |
| IP-address field | ✔   `InetAddressField` | ❌ | ✔ | IPv4 and IPv6 points with `InetAddressPointInSetQuery` and `InetAddressRangeQuery`. Lucene (Java): `InetAddressPoint`. |
| GeoPointField | ✔   `GeoPointField` | ◐ | ✔ | Lat/lon encoded as `long`; Lucene.NET provides spatial APIs rather than modern `LatLonPoint`. |
| BinaryField | ✔   `BinaryField` | ✔ | ✔ | Arbitrary byte array storage with binary DocValues |
| Field stored vs indexed toggle | ✔   `stored:` param on field constructors | ✔ | ✔ | |
| Per-field analyser assignment | ✔   `IndexWriterConfig.FieldAnalysers` | ✔ | ✔ | |
| Attribute-based document mapping | ✔   `LeanDocumentMap<T>` / `[LeanDocument]` | ❌ | ❌ | Source-generated, reflection-free typed mapping with compile-time schema validation. |
| JSON-to-document mapping | ✔   `JsonDocumentMapper` | ❌ | ❌ | Maps `JsonElement` trees to `LeanDocument` using prefix-path fields and multi-valued arrays. |
| Term vectors (with offsets) | ✔   `StoreTermVectors` / `TermVectorsWriter` | ✔ | ✔ | |
| Per-field index-time boosting | ✔   `IField.Boost` / field constructor `boost:` | ✔ | ◐ | Lucene.NET retains `Field.Boost`; current Java Lucene recommends similarity or DocValues-based alternatives. |
| Term vector positions + payloads | ✔   `TermVectorEntry.Positions` / `TermVectorEntry.Payloads` | ✔ | ✔ | Preserved through flush, merge, migration, and reading. |
| Field name constraints | ✔   `FieldNameValidator` | ❌ | ❌ | Not in Lucene |
| Declared field usages | ✔   `FieldMapping.Usage` / `FieldUsage` | ◐ | ◐ | Sort and facet structures are written only for the usages the schema declares, and the index records them with each commit (ADR060). Lucene adds separate DocValues fields instead. |

---

## Indexing

| Feature | In LeanCorpus | In Lucene.NET | In Lucene (Java) | Notes |
|---|---|---|---|---|
| `IndexWriter` | ✔   `IndexWriter` | ✔ | ✔ | |
| RAM buffer flush | ✔   `RamBufferSizeMB` / `MaxBufferedDocs` | ✔ | ✔ | |
| Backpressure (`MaxQueuedDocs`) | ✔   `IndexWriterConfig.MaxQueuedDocs` | ❌ | ❌ | Blocks `AddDocument` when the pending queue is full. |
| Segment backpressure | ✔   `IndexWriterConfig.MergeThrottleSegments` | ❌ | ❌ | Blocks writes until merges reduce the segment count. |
| Commit / Rollback | ✔   `writer.Commit()` | ✔ | ✔ | |
| Durable commits (fsync) | ✔   `IndexWriterConfig.DurableCommits` | ◐ | ◐ | Explicit fsync-before-rename guard with graceful fallback. |
| Atomic document add | ✔   `writer.AddDocument()` | ✔ | ✔ | |
| Atomic update (delete-then-add) | ✔   `writer.UpdateDocument()` | ✔ | ✔ | |
| Delete by query | ✔   `writer.DeleteDocuments(Query)` | ✔ | ✔ | Evaluated once over the whole index, as a search would match it. Deletes apply only to documents added before them. |
| Block-join indexing (nested docs) | ✔   `writer.AddDocumentBlock()` | ✔ | ✔ | |
| Index sort at write time | ✔   `IndexSort` / `IndexWriterConfig.IndexSort` | ❌ | ✔ | Supports numeric and string DocValues field sorts; Lucene.NET 4.8 has no native index sorting. |
| Schema validation | ✔   `IndexSchema` / `SchemaValidationException` | ❌ | ❌ | Enforces field types and required fields during `AddDocument`. |
| Concurrent indexing | ✔   `IndexWriterConfig.IndexingConcurrency` / `AddDocumentsConcurrent` / `AddDocumentsConcurrentAsync` | ✔ | ✔ | `IndexingConcurrency` bounds DWPT producers; detached flushes and background merges run off the producer path. |
| Segment merges (background) | ✔   `SegmentMerger` | ✔ | ✔ | |
| Wait for background merges | ✔   `IndexWriter.WaitForMerges(CancellationToken)` | ✔ | ✔ | Includes merges scheduled while waiting. |
| Tiered merge policy | ✔   `TieredMergePolicy` | ✔ | ✔ | Count threshold per size tier |
| Async indexing API | ✔   `AddDocumentAsync` / `AddDocumentsAsync` | ❌ | ❌ | LeanCorpus-native `ValueTask` indexing API; Lucene writers are synchronous. |
| `IAsyncEnumerable` bulk ingestion | ✔   `AddDocumentsAsync(IAsyncEnumerable<>, batchSize)` | ❌ | ❌ | LeanCorpus-native streamed, bounded-batch ingestion. |
| HNSW graph build config | ◐   `IndexWriterConfig.HnswBuildConfig` / `HnswSeed` / `BuildHnswOnFlush` | ❌ | ◐ | Build the opt-in Float32 vector graph (`.vgr`); release qualification is open (ADR052). |
| Vector normalisation at index time | ✔   `IndexWriterConfig.NormaliseVectors` | ❌ | ❌ | L2-normalises vectors so dot product equals cosine similarity. |
| Soft deletes | ✔   `IndexWriter.SoftDeleteDocuments(Query)` | ❌ | ✔ | Accepts any query. Lucene.NET 4.8 predates soft deletes. |
| Update by query | ✔   `UpdateDocuments(Query, LeanDocument)` | ◐ | ✔ | Replaces exactly the documents the query matches, atomically. |
| Sequence numbers | ❌ | ◐ | ✔ | Removed in 5.0. Delete ordering uses an internal admission order that is not exposed. |
| `AddIndexes` (merge from directory) | ✔   `IndexWriter.AddIndexes(MMapDirectory)` | ✔ | ✔ | |
| Payloads on postings | ✔   `StorePayloads` / `PostingsEnum.GetPayload()` | ✔ | ✔ | Written, merged, migrated, and read by the postings codec. |
| Per-field index options | ✔   `FieldIndexOptions` | ✔ | ✔ | Supports documents, frequencies, positions, and offsets. |
| Per-document index-time boosting | ❌ | ❌ | ❌ | LeanCorpus supports per-field index-time boosts and query-time boosts, not a document-wide index boost. |
| LogByteSizeMergePolicy | ✔   `LogByteSizeMergePolicy` | ✔ | ✔ | |
| NoMergePolicy | ✔   `NoMergePolicy` | ✔ | ✔ | |
| TwoPhaseCommit (IndexWriter) | ✔   `PrepareCommit()` / `Commit()` / `Rollback()` | ✔ | ✔ | Prepared commits remain invisible until committed and can be rolled back. |

---

## Query Types

| Feature | In LeanCorpus | In Lucene.NET | In Lucene (Java) | Notes |
|---|---|---|---|---|
| TermQuery | ✔   `TermQuery` | ✔ | ✔ | |
| BooleanQuery | ✔   `BooleanQuery` | ✔ | ✔ | Must / Should / MustNot |
| PhraseQuery (with slop) | ✔   `PhraseQuery` | ✔ | ✔ | Phrases score by phrase frequency. |
| PrefixQuery | ✔   `PrefixQuery` | ✔ | ✔ | |
| WildcardQuery | ✔   `WildcardQuery` | ✔ | ✔ | `?` (one Unicode character), `*` and backslash escapes; optional distinct-term limit. |
| FuzzyQuery | ✔   `FuzzyQuery` | ✔ | ✔ | Edits are counted in Unicode characters, and two swapped neighbours are one edit. Expansions score with global document frequency. |
| RangeQuery / TermRangeQuery | ✔   `RangeQuery` / `TermRangeQuery` | ✔ | ✔ | |
| NumericRangeQuery (BKD-backed) | ✔   `RangeQuery` on `NumericField` | ✔ | ✔ | |
| Int64RangeQuery | ✔   `Int64RangeQuery` | ◐ | ✔ | Dedicated signed 64-bit inclusive range query. |
| Int64PointInSetQuery | ✔   `Int64PointInSetQuery` | ◐ | ✔ | Dedicated signed 64-bit point-set query. |
| IP-address range and set queries | ✔   `InetAddressRangeQuery` / `InetAddressPointInSetQuery` | ❌ | ✔ | Lucene (Java): `InetAddressPoint` range and set queries. |
| RegexpQuery | ◐   `RegexpQuery` | ✔ | ✔ | Matches whole terms like Lucene, but with `System.Text.RegularExpressions` syntax rather than Lucene's automaton implementation; optional distinct-term limit. |
| ConstantScoreQuery | ✔   `ConstantScoreQuery` | ✔ | ✔ | |
| DisjunctionMaxQuery | ✔   `DisjunctionMaxQuery` | ✔ | ✔ | |
| FunctionScoreQuery | ✔   `FunctionScoreQuery` | ◐ | ✔ | Lucene.NET provides comparable `FunctionQuery`, `ValueSource`, and custom-scoring APIs. |
| MoreLikeThisQuery | ✔   `MoreLikeThisQuery` | ✔ | ✔ | |
| VectorQuery / kNN | ✔   `VectorQuery` | ❌ | ✔ | Lucene (Java): `KnnFloatVectorQuery`; Lucene.NET 4.8 has no vector API. |
| SpanNearQuery | ✔   `SpanNearQuery` | ✔ | ✔ | |
| SpanOrQuery | ✔   `SpanOrQuery` | ✔ | ✔ | |
| SpanNotQuery | ✔   `SpanNotQuery` | ✔ | ✔ | |
| SpanTermQuery | ✔   `SpanTermQuery` | ✔ | ✔ | |
| BlockJoinQuery | ✔   `BlockJoinQuery` | ✔ | ✔ | Single-level parent/child |
| GeoBoundingBoxQuery | ✔   `GeoBoundingBoxQuery` | ✔ | ✔ | |
| GeoDistanceQuery | ✔   `GeoDistanceQuery` | ✔ | ✔ | |
| RrfQuery (Reciprocal Rank Fusion) | ✔   `RrfQuery` | ❌ | ◐ | Java Lucene provides result-level fusion through `TopDocs.rrf()`, not a query type. |
| MultiPhraseQuery | ✔   `MultiPhraseQuery` | ✔ | ✔ | |
| IntervalsQuery family | ✔   `IntervalsQuery` | ❌ | ✔ | Lucene (Java): `Intervals`; Lucene.NET 4.8 has no intervals API. |
| PointInSetQuery | ✔   `PointInSetQuery` | ✔ | ✔ | |
| MatchAllDocsQuery | ✔   `MatchAllDocsQuery` | ✔ | ✔ | |
| MatchNoDocsQuery | ✔   `MatchNoDocsQuery` | ✔ | ✔ | |
| FieldExistsQuery | ✔   `FieldExistsQuery` | ❌ | ✔ | Lucene (Java): `FieldExistsQuery`; Lucene.NET 4.8 has no equivalent query. |
| CombinedFieldsQuery (BM25F) | ✔   `CombinedFieldsQuery` | ❌ | ✔ | Lucene (Java): `CombinedFieldsQuery`; Lucene.NET 4.8 predates it. |
| TermInSetQuery | ✔   `TermInSetQuery` | ✔ | ✔ | |
| Multi-level BlockJoinQuery | ❌ | ✔ | ✔ | Backlog |
| ToParentBlockJoinSortField | ❌ | ✔ | ✔ | Backlog |
| Join queries (term-based join) | ❌ | ✔ | ✔ | Backlog |
| Function queries / DoubleValuesSource | ✔   `FunctionQuery` / `DoubleValuesSource` | ◐ | ✔ | Numeric fields, constants, scores and composed arithmetic sources. |
| BoostQuery (wrapper) | ✔   `Query.Boost` / `QueryExtensions.WithBoost()` | ✔ | ✔ | LeanCorpus uses a base-query property rather than a wrapper type. |
| TermsQuery / TermInSetQuery (byte-ref variant) | ✔   `TermsQuery` | ✔ | ✔ | Accepts exact UTF-8 terms and performs byte-oriented FST lookups. |
| MonitorQuery / Percolator | ❌ | ✔ | ✔ | Backlog |
| MemoryIndex (single-doc in-memory) | ❌ | ✔ | ✔ | Backlog |
| QueryRescorer | ✔   `QueryRescorer` | ✔ | ✔ | Candidate-only second-pass scoring with configurable score combination. |
| SearchAfter (pagination) | ✔   `IndexSearcher.SearchAfter()` | ✔ | ✔ | Score/document-ID and multi-field sort cursors. |
| Count-only search | ✔   `IndexSearcher.Count()` / `CountCollector` | ✔ | ✔ | |
| SpanFirstQuery | ✔   `SpanFirstQuery` | ✔ | ✔ | |
| SpanContainingQuery / SpanWithinQuery | ✔ | ✔ | ✔ | |
| SpanMultiTermQueryWrapper | ✔ | ✔ | ✔ | Prefix, wildcard, fuzzy, regex and term-range expansion. |
| SpanFieldMaskingQuery | ✔   `FieldMaskingSpanQuery` | ✔ | ✔ | |
| Byte-vector kNN | ❌ | ❌ | ✔ | Lucene (Java): `KnnByteVectorField` / `KnnByteVectorQuery`. |
| Vector similarity-threshold query | ❌ | ❌ | ✔ | Lucene (Java): `FloatVectorSimilarityQuery`. |

---

## Query Parsing

| Feature | In LeanCorpus | In Lucene.NET | In Lucene (Java) | Notes |
|---|---|---|---|---|
| Lucene classic query parser | ✔   `QueryParser` | ✔ | ✔ | `field:term`, phrases, proximity, fuzzy, prefix, boost |
| Programmatic query builder | ✔   `BooleanQuery.Builder` / `QueryBuilder.Bool` | ✔ | ✔ | |
| Query extensions / helpers | ✔   `QueryExtensions` | ✔ | ✔ | |
| Typed LINQ query provider | ✔   `LeanQueryable<T>` / `LeanQueryProvider<T>` / `LeanExpressionVisitor` | ❌ | ❌ | Translates strongly typed LINQ expressions through source-generated document mappings. |
| `+`/`-` required/excluded syntax | ✔   `QueryParser` | ✔ | ✔ | |
| Range syntax `[a TO b]` | ✔   `QueryParser` | ✔ | ✔ | |
| Grouping `(...)` | ✔   `QueryParser` | ✔ | ✔ | |
| Boost `^N` | ✔   `QueryParser` | ✔ | ✔ | |
| Lenient parsing mode | ❌ | ✔ | ✔ | Removed from LeanCorpus until deterministic clause-boundary recovery is defined. |
| Full grammar error positions | ❌ | ✔ | ✔ | Backlog |
| Standard query parser (SQP) | ❌ | ✔ | ✔ | Backlog |
| Analysing query parser | ✔   `AnalysingQueryParser` | ✔ | ✔ | `QueryParser` prepares wildcards and ranges with the analyser of each field. This one throws when it cannot. |
| Complex phrase query parser | ◐   `ComplexPhraseQueryParser` | ✔ | ✔ | LeanCorpus supports analysed quoted phrases and flat OR-alternative phrase slots. Embedded wildcard, fuzzy, regexp, range, boost and other query operators inside complex phrases are rejected rather than translated to spans. |
| Surround query parser | ❌ | ✔ | ✔ | `SurroundQueryParser` supports span-oriented query syntax. |
| XML query parser | ❌ | ✔ | ✔ | `CoreParser` / `XmlQueryParser`. |

---

## Scoring / Similarity

| Feature | In LeanCorpus | In Lucene.NET | In Lucene (Java) | Notes |
|---|---|---|---|---|
| BM25 | ✔   `Bm25Similarity` / `Bm25Scorer` | ✔ | ✔ | Default |
| TF-IDF | ✔   `TfIdfSimilarity` | ✔ | ✔ | |
| BlockMaxWAND early termination | ✔   `BlockMaxWandScorer` | ◐ | ◐ | Lucene uses BMWAND internally; LeanCorpus exposes the scorer publicly. |
| Score explanations | ✔   `searcher.Explain()` | ✔ | ✔ | TermQuery and VectorQuery explanations |
| Field boosting (query-time boost in parser) | ✔   `^boost` in query parser | ✔ | ✔ | |
| Pluggable similarity | ✔   `ISimilarity` | ✔ | ✔ | |
| LMDirichletSimilarity | ✔   `DirichletSimilarity` | ✔ | ✔ | |
| LMJelinekMercerSimilarity | ✔   `LMJelinekMercerSimilarity` | ✔ | ✔ | |
| LMAbsoluteDiscountingSimilarity | ✔   `LMAbsoluteDiscountingSimilarity` | ❌ | ❌ | Not in classic Lucene similarity set. |
| BM25L / BM25+ | ✔   `Bm25LSimilarity` / `Bm25PlusSimilarity` | ❌ | ❌ | LeanCorpus extensions to the BM25 family, not built-in Lucene similarities. |
| Augmented TF-IDF | ✔   `TfIdfAugmentedSimilarity` | ❌ | ❌ | Augmented term-frequency variant. |
| Double-normalisation TF-IDF | ✔   `TfIdfDoubleNormSimilarity` | ❌ | ❌ | Double-normalisation term-frequency variant. |
| Pivoted TF-IDF | ✔   `TfIdfPivotedSimilarity` | ◐ | ◐ | Pivoted length normalisation; Lucene can compose related scoring models but has no direct equivalent. |
| Named ranking profiles and query rules | ✔   `RankingProfile` / `QueryRuleSet` | ❌ | ❌ | Immutable identities bind similarities, bounded ranking stages, filters, boosts, and pins to a result. |

---

## DocValues

| Feature | In LeanCorpus | In Lucene.NET | In Lucene (Java) | Notes |
|---|---|---|---|---|
| NumericDocValues | ✔   `NumericDocValues` / `NumericDocValuesReader` | ✔ | ✔ | |
| SortedDocValues | ✔   `SortedDocValues` / `SortedDocValuesReader` | ✔ | ✔ | |
| SortedSetDocValues | ✔   `SortedSetDocValues` / `SortedSetDocValuesReader` | ✔ | ✔ | |
| SortedNumericDocValues | ✔   `SortedNumericDocValues` / `SortedNumericDocValuesReader` | ✔ | ✔ | |
| BinaryDocValues | ✔   `BinaryDocValues` / `BinaryDocValuesReader` | ✔ | ✔ | |
| Cross-segment ordinal mapping | ✔   `OrdinalMap` | ✔ | ✔ | Immutable term-order mappings for sorted and sorted-set DocValues, including federated facet merging. |
| Norms | ✔   `NormsReader` / `NormsWriter` | ✔ | ✔ | |
| Field lengths | ✔   `FieldLengthReader` / `FieldLengthWriter` | ✔ | ✔ | |
| DocValues-backed sort fields | ✔   `SortField.Numeric` / `SortField.String` | ✔ | ✔ | Uses DocValues internally; the field must declare `FieldUsage.Sort` |

---

## Storage / Codecs

| Feature | In LeanCorpus | In Lucene.NET | In Lucene (Java) | Notes |
|---|---|---|---|---|
| FST term dictionary | ✔   `FstBuilder` / `FstReader` | ✔ | ✔ | |
| BKD tree (numeric + geo) | ✔   `BKDWriter` / `BKDReader` | ✔ | ✔ | |
| HNSW vector graph | ◐   `VectorGraphBuilder` / `VectorGraphWriter` / `VectorGraphReader` (historical `HnswReader`) | ❌ | ✔ | Opt-in Float32 `.vgr` graph with exact rescoring (ADR052); historical `.hnsw` graphs are read but no longer written. |
| Block postings | ✔   `BlockPostingsWriter` / `PostingsReader` / `BlockPostingsEnum` | ✔ | ✔ | |
| Stored fields | ✔   `StoredFieldsWriter` / `StoredFieldsReader` | ✔ | ✔ | |
| Term vectors | ✔   `TermVectorsWriter` / `TermVectorsReader` | ✔ | ✔ | |
| Memory-mapped directory | ✔   `MMapDirectory` | ✔ | ✔ | |
| Atomic file writes | ✔   `IndexAtomicFileWriter` | ✔ | ✔ | |
| Pluggable stored-field compression | ✔   `IFieldCompressionCodec` / `CompressionCodecRegistry` | ◐ | ◐ | Module-initialiser registration; Lucene exposes pluggable `Codec` and `StoredFieldsFormat` APIs at codec level. |
| BCL codecs (None, Deflate, Brotli) | ✔   `NoneCompressionCodec` / `DeflateCompressionCodec` / `BrotliCompressionCodec` | ❌ | ❌ | Built-in LeanCorpus stored-field codecs. |
| LZ4 codec (optional package) | ✔   `LeanCorpus.Compression.LZ4` | ✔ | ✔ | Optional extension package with zero-change registration; Lucene uses LZ4 within its stored-field formats. |
| Snappy codec (optional package) | ✔   `LeanCorpus.Compression.Snappy` | ❌ | ❌ | Optional extension package with zero-change registration. |
| Zstandard codec (optional package) | ✔   `LeanCorpus.Compression.Zstandard` | ❌ | ❌ | Optional extension package with zero-change registration. |
| Compound file (.cfs/.cfe) | ✔   `IndexWriterConfig.UseCompoundFile` | ✔ | ✔ | Immutable codec members are packed into `.cfs` and opened through memory-mapped slices; deletion and segment-statistics files remain separate. |
| SIMD vector ops | ✔   `SimdVectorOps` | ❌ | ◐ | Runtime-vectorised `Vector<T>` cosine and dot-product paths that use the widest hardware vectors available; Java Lucene has platform-vectorised implementations but not this .NET API. |
| Roaring bitmap | ✔   `RoaringBitmap` | ❌ | ◐ | Java Lucene exposes `RoaringDocIdSet`, not the same public bitmap abstraction. |
| Per-field stored-field compression selection | ✔   `FieldCompressionPolicy` | ❌ | ❌ | Compression policy is selected per stored field; Lucene stored-field compression is selected at codec or segment level. |
| Postings format variants (Direct, BlockTree) | ❌ | ✔ | ✔ | Backlog |
| Chunked stored-field format | ❌ | ✔ | ✔ | Backlog |
| Vector quantisation (historical Int8 and BBQ read support) | ◐   `IndexWriterConfig.VectorQuantisation.Int8` | ❌ | ✔ | New Int8 writes are retired. Historical Int8 is searched exactly over decoded stored values; BBQ data keeps its historical scorer and BBQ-containing indexes are read-only. |
| 4-bit scalar and product quantisation (PQ) | ❌ | ❌ | ✔ | Lucene (Java) vector formats; Backlog. |
| Filtered kNN | ✔   `VectorQuery` filter | ❌ | ✔ | Exact Float32 and historical Int8 routes scan matching documents; Lucene.NET 4.8 has no vector-search API. |
| NioFSDirectory equivalent | ❌ | ✔ | ✔ | Backlog |
| Read-only directory wrapper | ❌ | ◐ | ◐ | Backlog; Lucene directories can be opened for reading or wrapped, but there is no matching first-class API. |
| Object-store pluggable directory | ❌ | ❌ | ❌ | Backlog; none of the compared libraries includes a built-in object-store directory. |
| Directory abstraction | ✔   `LeanDirectory` | ✔ | ✔ | Base abstraction for index storage implementations. |
| Codec composition framework | ✔   `ICodec<T>` / `Codec` / `CodecRegistry` | ◐ | ◐ | LeanCorpus CodecKit provides composable binary codecs, framing, checksums, validation, and versioning beyond index-format selection. |
| Catalogue-driven codec migration | ✔   immutable descriptors and migration policies | ❌ | ❌ | Plans and executes supported persistent-format migrations. |

---

## Index Management

| Feature | In LeanCorpus | In Lucene.NET | In Lucene (Java) | Notes |
|---|---|---|---|---|
| Near-real-time search | ✔   `SearcherManager` | ✔ | ✔ | |
| Searcher acquire / release (ref-counted) | ✔   `SearcherManager.Acquire()` / `Release()` | ✔ | ✔ | |
| Background refresh loop | ✔   `SearcherManager` | ✔ | ✔ | |
| Refresh failure tracking | ✔   `LastRefreshError` / `ConsecutiveRefreshFailures` | ❌ | ❌ | Structured refresh-error tracking and a failure event. |
| Index deletion policies | ✔   `IIndexDeletionPolicy` / `KeepLatestCommitPolicy` / `KeepLastNCommitsPolicy` | ✔ | ✔ | |
| Snapshot deletion policy | ✔   `IndexWriter.CreateSnapshot()` / `ReleaseSnapshot()` | ✔ | ✔ | |
| Index recovery | ✔   `IndexRecovery` | ✔ | ✔ | |
| Live docs (deletion bitmap) | ✔   `LiveDocs` | ✔ | ✔ | |
| Format inspection API | ✔   `IndexFormatInspector.Inspect()` | ❌ | ❌ | Structured inventory of codec versions, sidecars, and orphan files. |
| Read-only index inspection | ✔   `IndexInspector` | ◐ | ◐ | Typed overviews of segments, fields, terms, postings, documents, vectors and spatial metadata; Lucene provides Luke and `CheckIndex` instead. |
| Compatibility check API | ✔   `IndexCompatibility.Check()` | ❌ | ❌ | Programmatic read/write compatibility verdict before opening an index. |
| Compatibility guardrails for open | ✔   `IndexWriterConfig.CompatibilityMode` / `IndexOpenGuard` | ❌ | ❌ | Blocks or warns before opening an incompatible index. |
| Codec migration API | ✔   `IndexCodecMigrator.Plan()` / `Migrate()` | ❌ | ❌ | Dry-run planning, staged migration, rollback, and abandon without full reindexing. |
| Backup / restore with CRC manifest | ✔   `IndexBackup.Backup()` / `Restore()` | ❌ | ❌ | CRC manifest with file roles, lengths, and checksums; Lucene requires snapshot plus file copy. |
| Index validation / checker | ✔   `IndexValidator.Check()` | ✔ | ✔ | |
| Searcher lease | ✔   `SearcherLease` | ❌ | ❌ | Ref-counted searcher handle with a configurable refresh interval. |
| Index handle | ✔   `LeanCorpusIndexHandle` / `LeanCorpusConfigurationProfile` | ❌ | ❌ | Opens one index with a writer or read-only, hands out operation and searcher leases, and closes only after both are released (ADR059). |
| Snapshot-bound cursor sessions | ✔   `SearchSessionManager` | ◐ | ◐ | Versioned cursors remain bound to a retained commit, query, sort, and optional ranking identity. |
| Query result cache | ✔   `QueryCache` | ❌ | ✔ | Thread-safe, generation-keyed LRU cache per `SearcherManager`; Java Lucene provides `LRUQueryCache`. |
| MultiReader (N directories as one) | ✔   `MultiReader` | ✔ | ✔ | Composes immutable directory snapshots with deterministic global document IDs and field sorting. |
| ReaderManager | ✔   `ReaderManager<TReader>` | ✔ | ✔ | Generic reference-counted reader lifecycle used by `SearcherManager`. |
| InfoStream (writer diagnostic logging) | ◐   `IndexWriterConfig.StoreTraceLevel` / `IndexWriter.LastCommitDiagnostics` | ✔ | ✔ | Bounded, typed Store traces and commit phase diagnostics rather than Lucene's free-text `InfoStream`. |
| Live field values | ❌ | ✔ | ✔ | Lucene: `LiveFieldValues` tracks updates not yet visible through a refreshed searcher. |
| TaxonomyReader / TaxonomyWriter | ❌ | ✔ | ✔ | Backlog |
| ForceMerge (optimise) | ✔   `IndexWriter.ForceMerge(int maxSegments)` | ✔ | ✔ | |
| Incremental backup | ✔   `IndexBackup.Backup()` | ◐ | ◐ | Parent-linked manifests reuse unchanged files across backup directories and restore the complete chain. |

---

## Faceting and Aggregations

| Feature | In LeanCorpus | In Lucene.NET | In Lucene (Java) | Notes |
|---|---|---|---|---|
| Term facets | ✔   `SearchWithFacets()` → `FacetsCollector` | ✔ | ✔ | Sorted or sorted-set DocValues with bounded exact bucket collection. |
| Numeric aggregations (min, max, sum, avg, count) | ✔   `SearchWithAggregations()` / `NumericAggregator` / `AggregationRequest` | ◐ | ◐ | Lucene exposes value-source and facet aggregation primitives, not the same request API. |
| Histogram aggregation | ✔   `AggregationType.Histogram` | ❌ | ❌ | Fixed-bucket LeanCorpus aggregation; neither Lucene baseline has a direct histogram aggregation API. |
| Field collapsing / result grouping | ✔   `SearchWithCollapse()` / `CollapseField` / `CollapseMode` | ◐ | ◐ | Single-field deduplication by top score or first occurrence; Lucene grouping is broader but not the same API. |
| Drill-down facets | ✔   `DrillDownQuery` | ✔ | ✔ | AND across dimensions and OR within one dimension; exact values and hierarchical paths. |
| Drill-sideways facets | ✔   `SearchWithDrillSideways()` | ✔ | ✔ | One base-query traversal computes selected-dimension alternatives alongside drill-down results. |
| Range facets (numeric + date) | ✔   `NumericRangeFacetRequest` / `DateRangeFacetRequest` | ✔ | ✔ | Explicit inclusive/exclusive ranges over numeric and UTC Unix-millisecond fields. |
| Hierarchical / taxonomy facets | ◐   `FacetPath` / `HierarchicalFacetRequest` | ✔ | ✔ | Hierarchical prefixes use existing postings and sorted-set DocValues; no separate taxonomy index. |
| Date histogram with calendar rounding | ✔   `DateHistogramFacetRequest` | ❌ | ❌ | Fixed and UTC calendar intervals over Int64 Unix-millisecond DocValues. |
| Percentile aggregator (HDR / t-digest) | ✔   `AggregationType.TDigestPercentiles` / `HdrPercentiles` | ❌ | ❌ | t-digest accepts finite doubles; HDR targets bounded non-negative Int64 values. |
| Cardinality aggregator (HyperLogLog) | ✔   `AggregationType.Cardinality` | ❌ | ❌ | Bounded HLL-style sparse/dense estimate over numeric DocValues. |
| Geo bounds and centroid aggregations | ✔   `GeoBoundsAggregationRequest` / `GeoCentroidAggregationRequest` | ❌ | ❌ | Shape aggregations require complete shape DocValues (`.dvg`) coverage for the field. |

---

## Search Extensions

| Feature | In LeanCorpus | In Lucene.NET | In Lucene (Java) | Notes |
|---|---|---|---|---|
| Document classification | ❌ | ✔ | ✔ | Lucene classification modules include k-nearest-neighbour and Naive Bayes classifiers. |
| Diversified top-doc collection | ◐   `SearchWithCollapse()` | ✔ | ✔ | LeanCorpus can collapse on a field but does not expose Lucene's `DiversifiedTopDocsCollector` contract. |
| Numeric expression scoring | ❌ | ✔ | ✔ | Lucene Expressions compiles formulae over scores and numeric values; unrelated to LeanCorpus's LINQ query provider. |

---

## Highlighting

| Feature | In LeanCorpus | In Lucene.NET | In Lucene (Java) | Notes |
|---|---|---|---|---|
| Standard Highlighter | ✔   `Highlighter` | ✔ | ✔ | |
| Unified Highlighter | ◐   `HybridHighlighter` | ✔ | ✔ | LeanCorpus hybrid strategy rather than Lucene's exact `UnifiedHighlighter` implementation. |
| Postings Highlighter | ✔   `PostingsHighlighter` | ✔ | ◐ | Java Lucene's current unified highlighting supersedes the older standalone postings highlighter. |
| Fast Vector Highlighter | ◐   `TermVectorHighlighter` | ✔ | ✔ | Term-vector-based equivalent rather than Lucene's exact `FastVectorHighlighter`. |
| Offset source selection | ✔   `Highlighter`, `PostingsHighlighter`, `TermVectorHighlighter`, `HybridHighlighter` | ✔ | ✔ | Select the implementation appropriate to available offsets. |

---

## Suggestions / Spell Check

| Feature | In LeanCorpus | In Lucene.NET | In Lucene (Java) | Notes |
|---|---|---|---|---|
| DidYouMean spell checker | ✔   `DidYouMeanSuggester` / `SpellIndex` | ✔ | ✔ | |
| Prefix-based suggestion | ◐   `IndexSearcher.Suggest()` | ✔ | ✔ | Built-in FST completion ranked by global document frequency; comparable to Lucene completion suggesters. |
| Analysing suggester | ✔   `AnalysingSuggester` | ✔ | ✔ | Applies the selected analyser to completion input. |
| Free-text suggester | ✔   `FreeTextSuggester` | ✔ | ✔ | Uses analysed phrase context to suggest the next term. |
| Context suggester | ◐   `AnalysingSuggester` `contextFilter` | ✔ | ✔ | Filters analysing suggestions with a query rather than exposing Lucene's context-suggester API. |
| Fuzzy suggester | ◐   `DidYouMeanSuggester` | ✔ | ✔ | Edit-distance spelling suggestions rather than Lucene's weighted fuzzy completion API. |

---

## Geo / Spatial

| Feature | In LeanCorpus | In Lucene.NET | In Lucene (Java) | Notes |
|---|---|---|---|---|
| Geo bounding box query | ✔   `GeoBoundingBoxQuery` | ✔ | ✔ | |
| Geo distance query | ✔   `GeoDistanceQuery` | ✔ | ✔ | |
| Geo encoding utilities | ✔   `GeoEncodingUtils` | ✔ | ✔ | |
| LatLonPoint (BKD-backed lat/lon) | ◐   `GeoPointField` + BKD tree | ❌ | ✔ | LeanCorpus provides equivalent point indexing under a different field API; Lucene.NET 4.8 predates `LatLonPoint`. |
| Lat/lon shape field and queries | ◐   Geo shape fields | ❌ | ✔ | `Intersects`, `Within`, `Contains` and `Disjoint` relations over Packed BKD; Lucene (Java): `LatLonShape`. |
| Cartesian points | ✔   `XYPointField` | ❌ | ✔ | Box and distance queries. Lucene (Java): `XYPointField`. Geo and XY point kinds are distinct and cannot share a field name. |
| Cartesian shapes | ◐   `XYShapeField` / `XYShapeQuery` | ❌ | ✔ | Lucene (Java): `XYShape`. |
| Polygon / line string spatial | ✔ | ◐ | ✔ | Lucene.NET offers comparable Spatial4n strategies rather than Java Lucene's BKD shape API. |
| Recursive prefix tree strategies | ❌ | ✔ | ✔ | Backlog |

---

## Diagnostics / Observability

| Feature | In LeanCorpus | In Lucene.NET | In Lucene (Java) | Notes |
|---|---|---|---|---|
| Metrics collector | ✔   `IMetricsCollector` / `DefaultMetricsCollector` / `MeterMetricsCollector` | ❌ | ❌ | Not in Lucene |
| OpenTelemetry ActivitySource (traces) | ✔   `LeanCorpusActivitySource` | ❌ | ❌ | ActivitySource spans across indexing, search, recovery, migration, and backup. |
| Meter instruments (counters, histograms) | ✔   `LeanCorpusMaintenanceMetrics` | ❌ | ❌ | First-class Meter instruments across index maintenance, commits and the Store. |
| Store diagnostics | ✔   `MMapDirectory.CaptureDiagnostics()` / `IndexWriter.CaptureStoreDiagnostics()` | ❌ | ❌ | `StoreDiagnosticSnapshot` of open inputs, mappings, shared slices, leases and deferred deletes. |
| Slow query log | ✔   `SlowQueryLog` | ❌ | ❌ | Ring buffer of queries exceeding a configurable threshold. |
| Search analytics | ✔   `SearchAnalytics` | ❌ | ❌ | In-process ring buffer of recent search events. |
| Index size report | ✔   `IndexSizeReport` / `IndexSizeCalculator` | ◐ | ◐ | Lucene exposes low-level file and segment information rather than the same report API. |
| Segment stats | ✔   `SegmentStats` / `IndexStats` | ◐ | ◐ | Lucene exposes segment metadata and diagnostic tools rather than the same typed report. |

---

## Per-query Resource Controls

| Feature | In LeanCorpus | In Lucene.NET | In Lucene (Java) | Notes |
|---|---|---|---|---|
| Per-query timeout | ✔   `SearchOptions.Timeout` | ✔ | ✔ | Lucene has `TimeLimitingCollector` |
| Per-query memory budget | ✔   `SearchOptions.MaxResultBytes` | ❌ | ❌ | Hard cap on intermediate-result bytes. |
| Per-query cancellation | ✔   `SearchOptions.CancellationToken` | ❌ | ◐ | Cooperative cancellation between segments; Java Lucene has `QueryTimeout`, not cancellation-token semantics. |
| Partial result flag | ✔   `TopDocs.IsPartial` | ❌ | ❌ | Signals incomplete results caused by timeout or budget. |
| Streaming segment-by-segment results | ✔   `searcher.SearchStreaming()` | ❌ | ❌ | Yields `ScoreDoc` results segment by segment for pipelines. |
| Asynchronous streaming search | ✔   `searcher.SearchAsync()` | ❌ | ❌ | `IAsyncEnumerable<ScoreDoc>` with timeout, memory-budget, and cancellation support. |
| Per-segment collector wrapping | ✔   `TopNCollectorWrapper` | ❌ | ❌ | Not in Lucene |

---

## Utilities / Tools

| Feature | In LeanCorpus | In Lucene.NET | In Lucene (Java) | Notes |
|---|---|---|---|---|
| CLI index tool | ✔   `leancorpus-cli` | ✔ | ◐ | Lucene.NET provides `lucene-cli`; Java Lucene provides lower-level command-line tools and Luke. |
| CLI `check` command | ✔   `leancorpus-cli check` | ◐ | ◐ | Comparable index-checking tools exist, but not this command contract. |
| CLI `inspect` command and workbench | ✔   `leancorpus-cli inspect` / `browse` | ◐ | ◐ | Luke provides comparable inspection, but not this structured command contract or terminal browser. |
| CLI `compat` command | ✔   `leancorpus-cli compat` | ❌ | ❌ | LeanCorpus-specific compatibility verdict. |
| CLI `migrate` command | ✔   `leancorpus-cli migrate` | ❌ | ❌ | LeanCorpus-specific staged codec migration. |
| CLI `backup` / `restore` commands | ✔   `leancorpus-cli backup` / `restore` | ❌ | ❌ | LeanCorpus-specific manifest-backed backup and restore. |
| JSON output from CLI | ✔   `--json` flag | ❌ | ❌ | Structured JSON output from every CLI command. |
| Desktop index browser (Luke) | ❌ | ✔ | ✔ | No GUI equivalent planned |
| Native AOT compatibility | ✔   AOT-safe core and AOT smoke suite | ❌ | ❌ | Trim-safe core with no dynamic code; Lucene.NET is not AOT-compatible. |
| Source-generated JSON metadata | ✔   `System.Text.Json` source generation throughout | ❌ | ❌ | Reflection-free LeanCorpus serialisation metadata. |
| Source-generated document mapping | ✔   `LeanCorpus.SourceGen` | ❌ | ❌ | Compile-time attribute-based field-descriptor generation. |
| Dependency injection and options binding | ✔   `LeanCorpus.DI` / `LeanCorpus.Options` | ❌ | ❌ | Named indexes with lease-based access, and validated `Microsoft.Extensions.Options` configuration that works with Native AOT. |

---

## LeanCorpus-only capabilities

These capabilities have no direct equivalent in either Lucene baseline. Lucene
may expose lower-level building blocks from which an application could
construct comparable behaviour.

| Area | Capabilities |
|---|---|
| .NET application model | Native AOT; `AddDocumentAsync` and streamed `AddDocumentsAsync` ingestion; `SearchAsync` result streams; source-generated `LeanDocumentMap<T>` mapping and `LeanQueryable<T>` LINQ queries; `JsonDocumentMapper`; source-generated `LeanCorpusJsonContext` metadata. |
| Resource controls and indexing safety | Cancellation-token search; per-query memory budgets; `TopDocs.IsPartial`; `MaxQueuedDocs` and `MergeThrottleSegments` backpressure; `IndexSchema` validation; per-field `FieldCompressionPolicy`. |
| Operations and diagnostics | `IndexBackup` manifests and incremental chains; `IndexCompatibility` verdicts; `IndexFormatInspector`; staged `IndexCodecMigrator` migration; `Rowles.LeanCorpus` activities and meter; Store and commit diagnostics; `SlowQueryLog` and `SearchAnalytics`; CLI `--json` output. |
| Search and ranking extensions | BM25L, BM25+ and TF-IDF variants; histogram, percentile, cardinality and geo aggregations; `RankingProfile` and `QueryRuleSet`; `SearchSessionManager` cursor sessions. |

The tables are maintained claims, not a generated inventory. When a
user-visible capability changes, update this page and link to its guide where a
behavioural explanation is useful.
