# LeanCorpus.SourceGen 1.2.0

### Works with

- **LeanCorpus Engine Support:** 4.0.0 or later. Searching dates with LINQ needs 4.4.0.
- **.NET Support:** .NET 10 and .NET 11

### Changed

- A collection does not need to have values unless the attribute says `Required = true`, so an empty one can be indexed and read. ([e111229c3](https://github.com/jordansrowles/LeanCorpus/commit/e111229c3))
- The generator reports a decimal with a date encoding (LCGEN014), a file-local type, and a number field that uses the `_lat` or `_lon` name of a geo point. ([e111229c3](https://github.com/jordansrowles/LeanCorpus/commit/e111229c3))
- An unrelated edit no longer runs the generator again. ([e111229c3](https://github.com/jordansrowles/LeanCorpus/commit/e111229c3))

### Fixed

- Fixed generated code that did not compile for field names with quotes, similar property names, arrays with several dimensions, and required members that are not mapped. ([e111229c3](https://github.com/jordansrowles/LeanCorpus/commit/e111229c3))
- Generated mappings refuse a `ulong` above `long.MaxValue`. Before, it was stored as a negative number. ([e111229c3](https://github.com/jordansrowles/LeanCorpus/commit/e111229c3))
- Generated schemas check the number of dimensions of a vector. ([e111229c3](https://github.com/jordansrowles/LeanCorpus/commit/e111229c3))
- Field descriptors say how a `DateTimeOffset` is stored, so that LINQ queries can search dates. ([e111229c3](https://github.com/jordansrowles/LeanCorpus/commit/e111229c3))
- Generated mappings read geo points that were stored in a culture with decimal commas. ([e111229c3](https://github.com/jordansrowles/LeanCorpus/commit/e111229c3))
