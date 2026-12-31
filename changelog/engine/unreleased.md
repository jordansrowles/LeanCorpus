# LeanCorpus 4.5.0

### Works with

- **.NET Support:** .NET 10 and .NET 11
- **Index Support:** reads and writes indexes from 4.0 and later. Migrate a 3.1.1 index before writing to it.
- **Rowles.Text Support:** 2.2.0
- **Compression Package Support:** 2.0.0
- **Language Pack Support:** 1.0.0
- **LeanCorpus.SourceGen Support:** 1.2.0

### Added

- `TextFoldingFilter` makes words with and without accents the same: `cafe` finds `café`, and `ΛΟΓΟΣ` finds `λόγος`. It has presets for general use and for German, Spanish, Swedish and Finnish, and Danish and Norwegian. `TextFolding.Fold` does the same for any text. The result is the same on every system, and no built-in analyser changes. ([ed217acbe](https://github.com/jordansrowles/LeanCorpus/commit/ed217acbe120dde32250132f528f5cddf77bb0f5))
- Greek analyser: `AnalyserFactory.Create("el")`, with `GreekStemmer` (Snowball 3.2.0) and Greek stop words. It folds the text first, so accents, capitals, the final `ς` and older spelling do not matter: `λόγος`, `ΛΟΓΟΣ` and `λόγου` find each other. Some forms, such as `βιβλίο` and `βιβλία`, still get different stems. An index with Greek text from another analyser has to be built again. ([7919e1246](https://github.com/jordansrowles/LeanCorpus/commit/7919e1246d5674f2ce3ca514476c4c3d55907726))
- Analysers for Czech (`cs`), Polish (`pl`), Hungarian (`hu`), Romanian (`ro`), Swedish (`sv`), Danish (`da`), Norwegian (`no`, `nb`, `nn`) and Finnish (`fi`), each with its Snowball 3.2.0 stemmer and stop words. The first four also fold accents, so `mesto` finds `město`. The Nordic languages keep `å`, `ä` and `ø` as letters of their own. An index with such text from another analyser has to be built again. ([8d39765c0](https://github.com/jordansrowles/LeanCorpus/commit/8d39765c006661ab42bd485f5c4f8e33515c04f5))
- `SlowQueryLog` and `SearchAnalytics` have an `IncludeQueryText` setting that records what was searched for, such as `+body:run`. It is off by default, because searches can hold personal data. Without it they record the type of the query, as before, but no longer the text that a `BlockJoinQuery` or a query class of your own returns from `ToString`. ([007769e7d](https://github.com/jordansrowles/LeanCorpus/commit/007769e7dfd65dfed790381820beec3008b27482))
- `TermVectorHighlighter` takes an analyser for texts without term vector offsets. ([5a9f41941](https://github.com/jordansrowles/LeanCorpus/commit/5a9f419412be1a04e7558da370ad0edcb8bb9dc1))
- `AnalyserFactory.Register` gives an analyser of your own a name and an identity, so `AnalyserFactory.Create` accepts it like a language. A name or identity that is already in use is refused, so an index cannot mix two analysers. ([9bae883b1](https://github.com/jordansrowles/LeanCorpus/commit/9bae883b16ad93c6248cca85b7951de24342e603))

### Changed

- `Highlighter` and `HybridHighlighter` use the analyser that you pass them. Before, they ignored it. A snippet then takes longer, and other words are marked (see Fixed). Pass no analyser to keep the old result. ([5a9f41941](https://github.com/jordansrowles/LeanCorpus/commit/5a9f419412be1a04e7558da370ad0edcb8bb9dc1))
- The default Korean analyser (`ko`) has a new version, `0.4.0`, because it splits text differently (see Fixed). The writer refuses to add documents to an index with `ko` fields from an earlier version. Rebuild that index, or set `AcceptAnalysisIdentityChanges` to keep its terms. The `LeanCorpus.Korean` pack is not affected. ([35817f894](https://github.com/jordansrowles/LeanCorpus/commit/35817f894a7f4f53d47902aada5c7c148b046831))
- `SearchStreaming`, `SearchAsync` and `Search` with `SearchOptions` check their arguments and the query when they are called. Before, a mistake only showed when the first result was read. ([82b8892a8](https://github.com/jordansrowles/LeanCorpus/commit/82b8892a86d6110c1b8c459ce4642b31b255fa05))
- `Create("ja")` and `new JapaneseTokeniser()` without a dictionary say which package to install. ([7919e1246](https://github.com/jordansrowles/LeanCorpus/commit/7919e1246d5674f2ce3ca514476c4c3d55907726))

### Deprecated

- `AccentFoldingFilter` is obsolete, and is removed in 5.0. `new TextFoldingFilter(TextFolding.AccentsOnly)` gives the same terms, so an index stays usable. `TextFolding.General` is better for a new index: it keeps the marks of Hindi, Thai and Japanese, where the old filter made different words equal. ([ed217acbe](https://github.com/jordansrowles/LeanCorpus/commit/ed217acbe120dde32250132f528f5cddf77bb0f5))

### Fixed

- `Highlighter`, given the analyser of the field, marks the words that match on a field with a stemmer. A search for `running` marks `running` and `run`, and `Haus` marks `Häuser`. Before, only words that looked exactly like the stem were marked. Chinese, Japanese and Thai text without spaces works too. ([5a9f41941](https://github.com/jordansrowles/LeanCorpus/commit/5a9f419412be1a04e7558da370ad0edcb8bb9dc1))
- `TermVectorHighlighter` marks nothing when the term vector offsets show that no word matches. Before, it then looked for the search term in the text itself, and could mark words that the search does not find. ([5a9f41941](https://github.com/jordansrowles/LeanCorpus/commit/5a9f419412be1a04e7558da370ad0edcb8bb9dc1))
- `AnalysingQueryParser` accepts wildcards and text ranges on fields with any built-in analyser. Before, only `StandardAnalyser` and `KeywordAnalyser` worked, and every language analyser gave an error. The typed text gets the letters of the index, so `Universit*`, `Corazón*` and `Häus*` find what they should. A field with a stemmer still holds stems only, so `universities*` finds nothing there. `QueryParser` uses the text as typed, as before. ([7fd9fb65f](https://github.com/jordansrowles/LeanCorpus/commit/7fd9fb65f91fbf4ccc76a067f4978d8486285167))
- `SearchStreaming`, and `Search` with `StreamResults`, prepare vector, fuzzy, prefix and wildcard queries once per search. Before, that work was repeated for every segment when results were read from different async methods, or when two streams were read in turns. The results were right, only slower. ([82b8892a8](https://github.com/jordansrowles/LeanCorpus/commit/82b8892a86d6110c1b8c459ce4642b31b255fa05))
- Errors for a wrong ranking weight, a missing similarity or a missing codec catalogue name the setting that is wrong. ([e9bba863e](https://github.com/jordansrowles/LeanCorpus/commit/e9bba863e3fcec2c034645b02eb35a8454f6bce7))
- `IndexInspector` no longer counts documents as live when they were deleted in a later commit. Its overview, field counts and `IsLive` were wrong for such an index. Searches were not affected. ([18687ac6e](https://github.com/jordansrowles/LeanCorpus/commit/18687ac6ee2159b0b489e72878995cf28a9afdd2))
- A migration plan marks a custom codec format as unsupported when it has no migration writer of its own. Before, the plan could say it would work because the format belongs to a family with a coordinator, and the migration then failed. ([18687ac6e](https://github.com/jordansrowles/LeanCorpus/commit/18687ac6ee2159b0b489e72878995cf28a9afdd2))
- A deep index check closes every file when a custom codec family has two files of the same format. Before, one could stay open. ([18687ac6e](https://github.com/jordansrowles/LeanCorpus/commit/18687ac6ee2159b0b489e72878995cf28a9afdd2))
- `TieredMergePolicy` works out the size of a very large segment correctly. Before, the sum overflowed from about 100 GB with 100 million documents, so the segment counted as a tiny one and was rewritten together with small ones. Searches were not affected. ([4f2b1e057](https://github.com/jordansrowles/LeanCorpus/commit/4f2b1e05711fdc9c9fd98efbcec8925762f2488b))
- A `Within` search for shapes no longer accepts a shape that partly lies outside a circle on the globe. It could happen when an edge of the shape turned back towards the centre exactly at a point that the search samples. ([2125e62e7](https://github.com/jordansrowles/LeanCorpus/commit/2125e62e7756cda773ddcd56b256f011919772e6))
- `CJKBigramTokeniser` and the default Korean analyser split Chinese characters that directly follow another word, as in `대한민국大韓民國` or `iPhone手機`. Before, they became part of that word, and a search for them found nothing. An index that uses `CJKBigramTokeniser` in an analyser of its own gives no warning: rebuild it if it has such text. ([35817f894](https://github.com/jordansrowles/LeanCorpus/commit/35817f894a7f4f53d47902aada5c7c148b046831))
- Migration from before 1.4 works for an index with a segment that has no text fields. Before, that segment lost one of its files, and the migration failed its own check. The original index was not changed. ([c210eb808](https://github.com/jordansrowles/LeanCorpus/commit/c210eb808c16901096042b66205ea70276cfac94))
- `IndexCodecMigrator.Migrate` and the `migrate` command report a failure when there is nothing to migrate but the index cannot be read: a damaged file, a file from a newer version, or a missing commit. Before, they reported success. ([c210eb808](https://github.com/jordansrowles/LeanCorpus/commit/c210eb808c16901096042b66205ea70276cfac94))
- A deep index check also reads the file that marks the parents of document blocks. Before, damage in that file could stay unnoticed in an index from before 4.3, until a parent or child query failed. ([c210eb808](https://github.com/jordansrowles/LeanCorpus/commit/c210eb808c16901096042b66205ea70276cfac94))
- `IndexFormatInspector` tells a damaged or older compound file from one of a newer version. Before, it called each of them newer. ([c210eb808](https://github.com/jordansrowles/LeanCorpus/commit/c210eb808c16901096042b66205ea70276cfac94))
- A phrase of one word finds exact values. Before, `code:"AB12"` found nothing on a `StringField`, because such a field has no positions. ((LINK))
