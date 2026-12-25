# Rowles.Text 2.1.1

### Fixed

- Fixed `LengthFilter`, `KeepWordFilter` and `TypeTokenFilter` closing the gap a removed token leaves, so a phrase could match across it. Reindex fields that use these filters. See ADR043. ([2c0209709](https://github.com/jordansrowles/LeanCorpus/commit/2c0209709))
- Fixed `ClassicFilter` damaging a possessive that contains periods but is not an acronym. `example.com's` now becomes `example.com`. ([2c0209709](https://github.com/jordansrowles/LeanCorpus/commit/2c0209709))
- Fixed `WordDelimiterFilter` giving the parts of a synonym, shingle or phonetic code offsets past the end of the word it replaces. They now get the offsets of the whole word. ([c0dd6a329](https://github.com/jordansrowles/LeanCorpus/commit/c0dd6a329f882f673fbf5572b1d57ef4fd26854c))
