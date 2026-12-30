# Rowles.Text 2.2.0

### Works with

- **.NET Support:** .NET 10 and .NET 11
- **LeanCorpus Engine Support:** 4.5.0 has the same analysis code. The package itself does not need LeanCorpus.
- **Language Pack Support:** 1.0.0

### Added

- Every built-in analyser can prepare the typed part of a wildcard or range (`ITermNormaliser`). It gives one word the letters of the index without stemming it, so `Häuser` becomes `hauser` in German. A pipeline built with `Analyser` does this with its own filters, and custom filters and stemmers can take part. No analyser version changes. ([7fd9fb65f](https://github.com/jordansrowles/LeanCorpus/commit/7fd9fb65f91fbf4ccc76a067f4978d8486285167))

### Changed

- The default Korean analyser (`ko`) has a new version, `0.4.0`, because it splits text differently (see Fixed). Index Korean text again. The `LeanCorpus.Korean` pack is not affected. ([35817f894](https://github.com/jordansrowles/LeanCorpus/commit/35817f894a7f4f53d47902aada5c7c148b046831))

### Fixed

- `CJKBigramTokeniser` and the default Korean analyser split Chinese characters that directly follow another word, as in `대한민국大韓民國` or `iPhone手機`. Before, they became part of that word, and a search for them found nothing. ([35817f894](https://github.com/jordansrowles/LeanCorpus/commit/35817f894a7f4f53d47902aada5c7c148b046831))
