# LeanCorpus.Options 1.0.0-preview.2

### Added

- Added the `RepeatedValuePositionGap` writer setting. ([e898d5ef1](https://github.com/jordansrowles/LeanCorpus/commit/e898d5ef16e621f2b2ebec1aac052844c5a25be7))
- Added the `FileCheckMode`, `FileCheckMegabytesPerSecond` and `DamagedFilePolicy` searcher settings. ([ef6914ba9](https://github.com/jordansrowles/LeanCorpus/commit/ef6914ba9))
- Added the `Searcher:MaxExactFacetBuckets` and `Search:Timeout` settings. ([44af1c492](https://github.com/jordansrowles/LeanCorpus/commit/44af1c492))

### Removed

- **Breaking:** Removed the `PostingsSkipInterval` writer setting, which has no effect. ([11245956a](https://github.com/jordansrowles/LeanCorpus/commit/11245956a))
- **Breaking:** Removed the `AnalyserInternCacheSize` writer setting, which has no effect. ([c810244ec](https://github.com/jordansrowles/LeanCorpus/commit/c810244ec))
