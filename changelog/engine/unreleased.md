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
