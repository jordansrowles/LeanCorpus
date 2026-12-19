# LeanCorpus 4.2.1

LeanCorpus 4.2.1 fixes slow queries on indexes that outgrow the default segment reader cache limit. The index format is unchanged.

### Added

- `SegmentReaderCacheMetricsSnapshot.MappedFileBytes` reports the postings, stored fields, term vectors, DocValues, BKD and shape files that cached readers have mapped. ([e060099b0](https://github.com/jordansrowles/LeanCorpus/commit/e060099b04bc799d3a34d8d3098887d97dcb737d))

### Changed

- `RetainedBytes` and its component figures in `SegmentReaderCacheMetricsSnapshot` now count what readers hold in memory, so they are lower than in 4.2.0 for the same index. In a browser, mapped files still count. ([e060099b0](https://github.com/jordansrowles/LeanCorpus/commit/e060099b04bc799d3a34d8d3098887d97dcb737d))

### Fixed

- Fixed queries closing and reopening segment readers every time once an index outgrew `IndexSearcherConfig.MaxCachedSegmentReaderBytes` (256 MiB by default), in 4.0.0 to 4.2.0. The limit counted whole memory-mapped files, and term dictionaries twice. On a 693 MB index, common-term queries fall from 13.9 ms and 5.1 MB allocated to 3.8 ms and 8 KB. On 4.0.0 to 4.2.0, raise the limit to avoid the fault. ([e060099b0](https://github.com/jordansrowles/LeanCorpus/commit/e060099b04bc799d3a34d8d3098887d97dcb737d))

### Removed

### Deprecated

### Security
