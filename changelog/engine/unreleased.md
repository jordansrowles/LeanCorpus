# LeanCorpus 4.2.2

### Added

### Changed

- Changed the default `TieredMergePolicy` to merge by size tier, as its documentation describes. It counted every segment together, in 2.2.0 to 4.2.1, so it rewrote the whole index whenever ten segments existed: about 6 times the data indexed over 100 commits, now 2 times. A segment with deletes is now merged with one small partner rather than with every segment, and soft deletes that must still be kept no longer start a merge at every commit. Indexes now settle at up to about ten segments per size tier instead of one; call `ForceMerge` for fewer. ([23a3cafd7](https://github.com/jordansrowles/LeanCorpus/commit/23a3cafd7))
- A commit prepared with `PrepareCommit()` and never committed is no longer published. Disposing the writer rolls it back, and after a crash the next writer discards it, as the documentation describes. In 2.2.0 to 4.2.1, the next writer to open the index published it. ([23a3cafd7](https://github.com/jordansrowles/LeanCorpus/commit/23a3cafd7))

### Fixed

- Fixed `SearcherManager` reading and checksumming every file of the index on each refresh, once a second by default, even when nothing had changed, in 3.0.0 to 4.2.1. On a 597 MB index each check took about 213 ms. A refresh now lists the directory and checks the current commit file's size and time, and reads the index only when a newer commit appears or that file has changed. ([23a3cafd7](https://github.com/jordansrowles/LeanCorpus/commit/23a3cafd7))
- Fixed merges ignoring `IndexWriterConfig.CompressionPolicy`, `StoredFieldBlockSize` and `BKDMaxLeafSize`, in every earlier release. Background merges, `ForceMerge` and `AddIndexes` wrote merged segments with the defaults (Deflate, 16 documents per block, 512 points per leaf), so an index slowly reverted to them. Merged segments now use the writer's settings. Existing segments keep their settings until they are merged again. ([23a3cafd7](https://github.com/jordansrowles/LeanCorpus/commit/23a3cafd7))
- Fixed opening an `IndexWriter` validating the latest commit twice, reading every segment file of it twice, in 4.0.0 to 4.2.1. It now validates once. ([23a3cafd7](https://github.com/jordansrowles/LeanCorpus/commit/23a3cafd7))
- Fixed two vector fields whose names differ only by letter case, such as `Vec` and `vec`, sharing one file on Windows and macOS, in every earlier release. One field silently returned the other's results, or searches failed when the sizes differed. Such fields now get separate files, named in the segment metadata; other vector fields keep their file names. Segments written earlier open as before, but on Windows and macOS an index with such fields has already lost one field's vectors and needs rebuilding. LeanCorpus 4.2.1 and earlier cannot open a segment that 4.2.2 writes with such fields. ([23a3cafd7](https://github.com/jordansrowles/LeanCorpus/commit/23a3cafd7))
- Fixed a failed `Rollback()` leaving an index that would not open, in 2.2.0 to 4.2.1. When the pending commit marker could not be deleted, its segment files were deleted anyway, and the next writer published a commit that named them. On an index with an earlier commit, the index fell back to it. ([23a3cafd7](https://github.com/jordansrowles/LeanCorpus/commit/23a3cafd7))

### Removed

### Deprecated

### Security
