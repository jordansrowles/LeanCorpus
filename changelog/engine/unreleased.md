# LeanCorpus 4.5.0

### Works with

- **.NET Support:** .NET 10 and .NET 11
- **Index Support:** reads and writes indexes from 4.0 and later. Migrate a 3.1.1 index before writing to it.
- **Rowles.Text Support:** 2.1.2
- **Compression Package Support:** 2.0.0
- **Language Pack Support:** 1.0.0
- **LeanCorpus.SourceGen Support:** 1.2.0

### Changed

- `SearchStreaming`, `SearchAsync` and `Search` with `SearchOptions` check their arguments and the query when they are called. Before, a mistake only showed when the first result was read. ([82b8892a8](https://github.com/jordansrowles/LeanCorpus/commit/82b8892a86d6110c1b8c459ce4642b31b255fa05))

### Fixed

- `SearchStreaming`, and `Search` with `StreamResults`, prepare vector, fuzzy, prefix and wildcard queries once per search. Before, that work was repeated for every segment when results were read from different async methods, or when two streams were read in turns. The results were right, only slower. ([82b8892a8](https://github.com/jordansrowles/LeanCorpus/commit/82b8892a86d6110c1b8c459ce4642b31b255fa05))
- Errors for a wrong ranking weight, a missing similarity or a missing codec catalogue name the setting that is wrong. ([e9bba863e](https://github.com/jordansrowles/LeanCorpus/commit/e9bba863e3fcec2c034645b02eb35a8454f6bce7))
- `IndexInspector` no longer counts documents as live when they were deleted in a later commit. Its overview, field counts and `IsLive` were wrong for such an index. Searches were not affected. ([18687ac6e](https://github.com/jordansrowles/LeanCorpus/commit/18687ac6ee2159b0b489e72878995cf28a9afdd2))
- A migration plan marks a custom codec format as unsupported when it has no migration writer of its own. Before, the plan could say it would work because the format belongs to a family with a coordinator, and the migration then failed. ([18687ac6e](https://github.com/jordansrowles/LeanCorpus/commit/18687ac6ee2159b0b489e72878995cf28a9afdd2))
- A deep index check closes every file when a custom codec family has two files of the same format. Before, one could stay open. ([18687ac6e](https://github.com/jordansrowles/LeanCorpus/commit/18687ac6ee2159b0b489e72878995cf28a9afdd2))
- `TieredMergePolicy` works out the size of a very large segment correctly. Before, the sum overflowed from about 100 GB with 100 million documents, so the segment counted as a tiny one and was rewritten together with small ones. Searches were not affected. ([4f2b1e057](https://github.com/jordansrowles/LeanCorpus/commit/4f2b1e05711fdc9c9fd98efbcec8925762f2488b))
- A `Within` search for shapes no longer accepts a shape that partly lies outside a circle on the globe. It could happen when an edge of the shape turned back towards the centre exactly at a point that the search samples. ([2125e62e7](https://github.com/jordansrowles/LeanCorpus/commit/2125e62e7756cda773ddcd56b256f011919772e6))
