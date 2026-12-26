# LeanCorpus.DI 1.0.0-preview.2

### Works with

- **LeanCorpus Engine Support:** 4.4.0 or later
- **.NET Support:** .NET 10 and .NET 11

### Fixed

- `ILeanCorpusIndexFactory.CloseAsync` refuses new work before it returns, also for an index that is still opening. Before, work could still get in for a moment. ([40ecf807e](https://github.com/jordansrowles/LeanCorpus/commit/40ecf807e))
- A relative index path stays in the directory that was current when the index was registered. Before, a later change of the current directory moved it. ([40ecf807e](https://github.com/jordansrowles/LeanCorpus/commit/40ecf807e))
- Two paths that lead to one directory through symbolic links share one open index. Before, they counted as two, and the second could not get the writer lock. ([40ecf807e](https://github.com/jordansrowles/LeanCorpus/commit/40ecf807e))
