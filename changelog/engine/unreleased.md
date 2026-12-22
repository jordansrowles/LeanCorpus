# LeanCorpus 4.2.3

### Added

### Changed

### Fixed

- Fixed a document that indexes a `NumericField` or `Int64Field` with `storeDocValues: false` reading as `0` when other documents in the same segment store doc values for that field, in 2.2.0 to 4.2.2. A `FunctionScoreQuery` on that field multiplied the document's score by zero, and other single-value doc values reads saw `0` instead of no value. Such documents now read as missing. Segments written earlier keep the wrong value until the documents are indexed again. ([282df2610](https://github.com/jordansrowles/LeanCorpus/commit/282df2610))

### Removed

### Deprecated

### Security
