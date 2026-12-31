# LeanCorpus.SourceGen: unreleased

### Works with

- **LeanCorpus Engine Support:** 5.0.0 or later
- **.NET Support:** .NET 10 and .NET 11

### Added

- `[LeanString]` and `[LeanNumeric]` take a `Usage` that the source generator emits into `CreateSchema`; LCGEN015 reports a usage on a stored-only decimal. ([23a498971](https://github.com/jordansrowles/LeanCorpus/commit/23a498971cabde85e87eccd55b04cc0a0c475a2f))
