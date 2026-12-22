# LeanCorpus 4.3.0

### Added

### Changed

### Fixed

- Fixed range and set queries finding only the last value of a repeated `NumericField` or `Int64Field`, in every earlier release. A document with `price` 5 and `price` 50, or a JSON array of numbers mapped by `JsonDocumentMapper`, the Server or the Orchard provider, was not found by a range covering only 5. Every value is now a range point and a document is returned once. Existing segments gain the earlier values when merged, from their doc values; fields indexed with `storeDocValues: false` must be indexed again. LeanCorpus 4.2 and earlier read such an index as before, using the last value only. See ADR065. ([30f2e5948](https://github.com/jordansrowles/LeanCorpus/commit/30f2e5948))
- Fixed a document that indexes a `NumericField` or `Int64Field` with `storeDocValues: false` reading as `0` when other documents in the same segment store doc values for that field, in 2.2.0 to 4.2.2. A `FunctionScoreQuery` on that field multiplied the document's score by zero, and other single-value doc values reads saw `0` instead of no value. Such documents now read as missing. Segments written earlier keep the wrong value until the documents are indexed again. ([282df2610](https://github.com/jordansrowles/LeanCorpus/commit/282df2610))
- Fixed `MoreLikeThisQuery` ignoring its parameters when compared, so with the result cache on, the same document and fields searched with different parameters returned the first search's cached results. `GeoDistanceQuery`, `GeoBoundingBoxQuery`, `XYDistanceQuery` and `XYBoundingBoxQuery` now also compare boost. ([ebb3a9715](https://github.com/jordansrowles/LeanCorpus/commit/ebb3a9715))
- Fixed background merges being thrown away when a document in one of their segments was deleted or updated while they ran. With steady deletes no merge ever finished, so segments piled up while the same data was rewritten again and again. The merge is now kept and the deletes move to its output. ([99f5ed278](https://github.com/jordansrowles/LeanCorpus/commit/99f5ed278))

### Removed

### Deprecated

### Security
