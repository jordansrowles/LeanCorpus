# Rowles.Text 2.1.1

### Fixed

- Fixed `LengthFilter`, `KeepWordFilter` and `TypeTokenFilter` closing the gap a removed token leaves, so a phrase could match across it. Reindex fields that use these filters. See ADR043. ([2c0209709](https://github.com/jordansrowles/LeanCorpus/commit/2c0209709))
- Fixed `ClassicFilter` damaging a possessive that contains periods but is not an acronym. `example.com's` now becomes `example.com`. ([2c0209709](https://github.com/jordansrowles/LeanCorpus/commit/2c0209709))
