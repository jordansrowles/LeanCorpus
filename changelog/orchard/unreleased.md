# LeanCorpus.OrchardCore.Search 1.0.0-preview.3

## Works with

- **LeanCorpus Engine Support:** 4.4.0 only
- **Orchard Core Support:** 3.0.1
- **.NET Support:** .NET 10 and .NET 11

## Fixed

- Rebuilding or resetting an index keeps the old one until the new one opens. Before, the old index was deleted first, so a failure left the site without one. ([742e8d92b](https://github.com/jordansrowles/LeanCorpus/commit/742e8d92b))
- A leftover temporary commit file no longer counts as an index. ([742e8d92b](https://github.com/jordansrowles/LeanCorpus/commit/742e8d92b))
- A site search goes over its matches once. Before, it searched again for every 256 matches to count the content items, so a word that is in 25,600 of them took about 100 searches. ([4e9fc5eee](https://github.com/jordansrowles/LeanCorpus/commit/4e9fc5eee))
- A search no longer saves changed profile settings or closes the index. It uses the new settings, and the next indexing run saves them. ([4e9fc5eee](https://github.com/jordansrowles/LeanCorpus/commit/4e9fc5eee))
- When an index fails to close but releases its files, the next shell opens it again. When it does not release them, the error names the tenant and asks for a restart. Before, the tenant stayed without search until the application restarted. ([4e9fc5eee](https://github.com/jordansrowles/LeanCorpus/commit/4e9fc5eee))
- An open-ended range on a number, such as less than 0, also finds documents that hold the smallest or largest possible number. ([1a70d39f2](https://github.com/jordansrowles/LeanCorpus/commit/1a70d39f2))
