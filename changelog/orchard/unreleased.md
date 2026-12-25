# LeanCorpus.OrchardCore.Search 1.0.0-preview.3

## Works with

- **LeanCorpus Engine Support:** 4.4.0 only
- **Orchard Core Support:** 3.0.1
- **.NET Support:** .NET 10 and .NET 11

## Fixed

- Rebuilding or resetting an index keeps the old one until the new one opens. Before, the old index was deleted first, so a failure left the site without one. ([742e8d92b](https://github.com/jordansrowles/LeanCorpus/commit/742e8d92b))
- A leftover temporary commit file no longer counts as an index. ([742e8d92b](https://github.com/jordansrowles/LeanCorpus/commit/742e8d92b))
