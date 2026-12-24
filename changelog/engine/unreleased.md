# LeanCorpus 4.3.0

### Added

- Added `FileCheckMode`, `FileCheckMegabytesPerSecond`, `DamagedFilePolicy` and `FileDamaged` to `IndexSearcherConfig`, which control when file contents are checked and what happens when one is damaged. The first three also have global defaults. See ADR066. ([ef6914ba9](https://github.com/jordansrowles/LeanCorpus/commit/ef6914ba9))
- Added a global default for `MaxExactFacetBuckets`. ([44af1c492](https://github.com/jordansrowles/LeanCorpus/commit/44af1c492))

### Changed

- Opening an index to search no longer reads all of it. The structure of every file is checked at once, and the contents of files over 64 KB in the background. Damage found that way is reported, and searches continue. Set `FileCheckMode` to `OnOpen` for the old behaviour, which falls back to an older commit. Opening a writer still checks everything. ([ef6914ba9](https://github.com/jordansrowles/LeanCorpus/commit/ef6914ba9))
- A deep index check now also reads norms, numeric range and spatial files, and counts the terms in the term dictionary, so a wrongly written file is found even when its checksum is valid. It uses the new codes `LLIDX056` to `LLIDX058`. Index migration checks its output this way. ([b0ce86183](https://github.com/jordansrowles/LeanCorpus/commit/b0ce86183))
- A deep index check now also compares each shape record's stored bounds, dimension and centroid with its shapes. Spatial searches and aggregations use these values without reading the shapes. ([8bc77ff73](https://github.com/jordansrowles/LeanCorpus/commit/8bc77ff73))

### Fixed

- Fixed range and set queries finding only the last value of a repeated `NumericField` or `Int64Field`, in every earlier release. A document with `price` 5 and `price` 50, or a JSON array of numbers mapped by `JsonDocumentMapper`, the Server or the Orchard provider, was not found by a range covering only 5. Every value is now a range point and a document is returned once. Existing segments gain the earlier values when merged, from their doc values; fields indexed with `storeDocValues: false` must be indexed again. LeanCorpus 4.2 and earlier read such an index as before, using the last value only. See ADR065. ([30f2e5948](https://github.com/jordansrowles/LeanCorpus/commit/30f2e5948))
- Fixed a document that indexes a `NumericField` or `Int64Field` with `storeDocValues: false` reading as `0` when other documents in the same segment store doc values for that field, in 2.2.0 to 4.2.2. A `FunctionScoreQuery` on that field multiplied the document's score by zero, and other single-value doc values reads saw `0` instead of no value. Such documents now read as missing. Segments written earlier keep the wrong value until the documents are indexed again. ([282df2610](https://github.com/jordansrowles/LeanCorpus/commit/282df2610))
- Fixed `MoreLikeThisQuery` ignoring its parameters when compared, so with the result cache on, the same document and fields searched with different parameters returned the first search's cached results. `GeoDistanceQuery`, `GeoBoundingBoxQuery`, `XYDistanceQuery` and `XYBoundingBoxQuery` now also compare boost. ([ebb3a9715](https://github.com/jordansrowles/LeanCorpus/commit/ebb3a9715))
- Fixed background merges being thrown away when a document in one of their segments was deleted or updated while they ran. With steady deletes no merge ever finished, so segments piled up while the same data was rewritten again and again. The merge is now kept and the deletes move to its output. ([99f5ed278](https://github.com/jordansrowles/LeanCorpus/commit/99f5ed278))
- Fixed `ForceMerge(1)` and `Compact()` leaving deleted documents in an index that is already one segment, so their space was never reclaimed. They now rewrite that segment when it removes at least one document. ([515d77ea4](https://github.com/jordansrowles/LeanCorpus/commit/515d77ea4))
- Fixed segments in which every document is deleted never being removed by merges, `ForceMerge` or `Compact`. ([515d77ea4](https://github.com/jordansrowles/LeanCorpus/commit/515d77ea4))
- Fixed a background merge that could not write its output, for example because the disk was full, stopping the writer for good. The merge is now dropped and tried again after a later commit. Missing or damaged files still stop the writer. ([515d77ea4](https://github.com/jordansrowles/LeanCorpus/commit/515d77ea4))
- Fixed `IndexWriterConfig.Similarity` having no effect. An index opened with writer and searcher settings now scores with the writer's similarity unless the searcher sets its own, so scores change for anyone who set it only on the writer. ([11245956a](https://github.com/jordansrowles/LeanCorpus/commit/11245956a))
- Fixed `SlowQueryLog.IncludeExplain` having no effect. When it is on, entries for `TermQuery` and `VectorQuery` now explain the best hit's score. ([11245956a](https://github.com/jordansrowles/LeanCorpus/commit/11245956a))
- Fixed `IndexCheckOptions.IncludeOrphans` having no effect. Files the index does not need are now reported as `LLIDX055`, as information only. ([11245956a](https://github.com/jordansrowles/LeanCorpus/commit/11245956a))
- Fixed `LengthFilter`, `KeepWordFilter` and `TypeTokenFilter` closing the gap a removed token leaves, so a phrase could match across it. Reindex fields that use these filters. See ADR043. ([2c0209709](https://github.com/jordansrowles/LeanCorpus/commit/2c0209709))
- Fixed `ClassicFilter` damaging a possessive that contains periods but is not an acronym. `example.com's` now becomes `example.com`. ([2c0209709](https://github.com/jordansrowles/LeanCorpus/commit/2c0209709))
- Fixed suggestions and `SpellIndex` counting deleted documents, and returning equally ranked terms in no fixed order. Ties are now ordered by term. ([a5797f2d7](https://github.com/jordansrowles/LeanCorpus/commit/a5797f2d7))
- Fixed the result cache being able to return another query's results when two queries of a less common type had the same hash code. ([1dec7ca0a](https://github.com/jordansrowles/LeanCorpus/commit/1dec7ca0a))
- Fixed searches with `EnableBlockMaxWand` on missing the best results, in every earlier release. The setting is off by default. It compared documents with the score limit of the wrong postings block, and did not allow for rounded lengths, field boosts or the negative scores of language models. No reindex is needed. ([fb0ee9c9a](https://github.com/jordansrowles/LeanCorpus/commit/fb0ee9c9a))
- Fixed a custom `StandardAnalyser` losing its stop words when `AnalyserInternCacheSize` was changed. The setting itself has no effect and is now documented as such. ([ce1b5c618](https://github.com/jordansrowles/LeanCorpus/commit/ce1b5c618))
- Fixed `SearcherManager` and index handles reading every index file twice when opening, and twice again on each refresh that finds new content. They now read them once, and the reported commit generation always matches the searcher. ([dd8568042](https://github.com/jordansrowles/LeanCorpus/commit/dd8568042))
- Fixed `IndexBackup.Backup` copying a damaged index file into a backup that then passed validation. It now refuses and names the file. ([ef6914ba9](https://github.com/jordansrowles/LeanCorpus/commit/ef6914ba9))
- Fixed `IndexSizeReport` counting statistics, deletion, vector and lock files as extra segments, so `SegmentCount` was at least double. ([d382a8e0f](https://github.com/jordansrowles/LeanCorpus/commit/d382a8e0f))
- Fixed damaged postings being accepted when their document numbers overflowed twice within one block. They are now refused with `InvalidDataException`. ([4cd39f5a3](https://github.com/jordansrowles/LeanCorpus/commit/4cd39f5a3))
- Fixed damage to a segment's `.seg` file, or to the version number of a codec file, going unnoticed when the changed value was still valid. Commits now record a checksum of each `.seg` file, and segments record the version of each of their files. Existing indexes open as before, and 4.2 can still read new ones. ([9d54466ec](https://github.com/jordansrowles/LeanCorpus/commit/9d54466ec))
- Fixed `TDigestPercentiles` being inaccurate for small groups: the median of 10, 100 and 1,000 was 302.5 and is now 100. Percentiles of larger groups can change slightly. ([66bddd736](https://github.com/jordansrowles/LeanCorpus/commit/66bddd736))
- Fixed `IndexCodecMigrator.Migrate` doing nothing, but reporting success, on an index that had been migrated before. With a deletion policy that keeps older commits it could throw instead. ([284de44bd](https://github.com/jordansrowles/LeanCorpus/commit/284de44bd))
- Fixed an interrupted migration not resuming when `Migrate` is run again with default options, or when a temporary file was left behind. ([284de44bd](https://github.com/jordansrowles/LeanCorpus/commit/284de44bd))
- Fixed `IndexValidator` reporting a leftover temporary file as an error. It is a warning, because the index does not use it. ([284de44bd](https://github.com/jordansrowles/LeanCorpus/commit/284de44bd))
- Fixed merging with `StorePayloads` on. When a word occurred more than once in a document, or only some of the merged segments held payloads for it, the merge failed or wrote positions that could not be read. An index already merged this way has to be rebuilt from its source documents. ([7de51aac6](https://github.com/jordansrowles/LeanCorpus/commit/7de51aac6))
- Fixed merging a segment that stored positions for a field with one that did not. Positions for the field's words could no longer be read afterwards. ([7de51aac6](https://github.com/jordansrowles/LeanCorpus/commit/7de51aac6))
- Fixed `PostingsEnum.GetPayload` returning nothing for words in more than 65,536 documents. Migrating an index dropped those payloads. ([7de51aac6](https://github.com/jordansrowles/LeanCorpus/commit/7de51aac6))
- Fixed damaged stored fields being reported with whatever exception the compression library threw. They are now reported with `InvalidDataException`, as other damage is. Compression that is not available, such as Brotli in a browser, is still reported as unavailable. ([6cc3713cc](https://github.com/jordansrowles/LeanCorpus/commit/6cc3713cc))
- Fixed a damaged stored document that lists a field twice being read with the first copy's values missing. It is now refused. ([6cc3713cc](https://github.com/jordansrowles/LeanCorpus/commit/6cc3713cc))
- Fixed a vector file with an impossible document count failing with an overflow instead of `InvalidDataException`. ([e8c56f4cd](https://github.com/jordansrowles/LeanCorpus/commit/e8c56f4cd))
- Fixed a damaged sorted DocValues file with an impossible term number failing with an overflow instead of being reported as damaged. ([52418b945](https://github.com/jordansrowles/LeanCorpus/commit/52418b945))
- Fixed a damaged term dictionary being able to use up all memory or end the process. A node that leads back to itself is now refused with `InvalidDataException`. ([b0ce86183](https://github.com/jordansrowles/LeanCorpus/commit/b0ce86183))
- Fixed a deep index check stopping with an exception on some damaged postings instead of reporting them. ([b0ce86183](https://github.com/jordansrowles/LeanCorpus/commit/b0ce86183))

### Removed

### Deprecated

- Deprecated `PostingsSkipInterval`, which has no effect: skip points are always 128 documents apart. It will be removed in 5.0.0. ([11245956a](https://github.com/jordansrowles/LeanCorpus/commit/11245956a))
- Deprecated `AnalyserInternCacheSize`, which has no effect: the analyser creates no strings to cache. It will be removed in 5.0.0. ([c810244ec](https://github.com/jordansrowles/LeanCorpus/commit/c810244ec))

### Security
