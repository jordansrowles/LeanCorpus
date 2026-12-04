# Rowles.Text 2.1.0 (unreleased)

Rowles.Text 2.1.0 adds optional Chinese, Japanese, Korean and South-East Asian language packs, per-analyser lexicons, and dictionary segmentation for Thai, Lao, Burmese and Khmer. Existing pipelines and analysis identities are unchanged until a lexicon is registered.

### Package versions

- Rowles.Text: `2.0.0` to `2.1.0` ([51e4838ff](https://github.com/jordansrowles/LeanCorpus/commit/51e4838ff428ea65aea4f4808785f0e27935efcb))
- Rowles.LeanCorpus.Chinese, Rowles.LeanCorpus.Japanese, Rowles.LeanCorpus.Korean and Rowles.LeanCorpus.SouthEastAsian: new at `1.0.0`. They hold data only, reference neither Rowles.Text nor LeanCorpus, and work with either. ([51e4838ff](https://github.com/jordansrowles/LeanCorpus/commit/51e4838ff428ea65aea4f4808785f0e27935efcb))

## Added

- Optional data-only Chinese, Japanese, Korean and South-East Asian language packs, shared with LeanCorpus through explicit `AnalyserFactory.UseLexicon` registration and runtime identity properties that follow the loaded pack DLL. Pack pipelines declare identities containing the lexicon identity; existing pipelines and identities remain unchanged without registration. ([51e4838ff](https://github.com/jordansrowles/LeanCorpus/commit/51e4838ff428ea65aea4f4808785f0e27935efcb), [dee58d28d](https://github.com/jordansrowles/LeanCorpus/commit/dee58d28d9cb6306cacacc92384e25a3f88a89be))
- `LanguageLexicon` stream and file loading, `AnalyserFactory.CreateWithLexicon` for per-analyser lexicons, frequency-based Chinese segmentation, Korean lattice segmentation with discard decompounding, and dictionary segmentation for Thai, Lao, Burmese and Khmer. ([51e4838ff](https://github.com/jordansrowles/LeanCorpus/commit/51e4838ff428ea65aea4f4808785f0e27935efcb))
- A deterministic MeCab compiler and lattice codec v2 with separate left and right context IDs, supporting the full application-supplied UniDic source, discarding empty surfaces as MeCab does, and retaining codec v1 reading. Matrix sizes are checked before allocation; loading rejects invalid stream positions, malformed decomposition records and empty text lexicons. ([51e4838ff](https://github.com/jordansrowles/LeanCorpus/commit/51e4838ff428ea65aea4f4808785f0e27935efcb), [4a3ae55b8](https://github.com/jordansrowles/LeanCorpus/commit/4a3ae55b866aa3b4365e0aca7a60c08cb86ddf01), [dee58d28d](https://github.com/jordansrowles/LeanCorpus/commit/dee58d28d9cb6306cacacc92384e25a3f88a89be))
- Factory language codes `th`, `lo`, `my` and `km`, with distinct identities for lexicon-free and dictionary-backed pipelines. ([51e4838ff](https://github.com/jordansrowles/LeanCorpus/commit/51e4838ff428ea65aea4f4808785f0e27935efcb))

## Changed

- Japanese codec files are memory mapped, embedded codecs are read directly from the assembly image, and mapped view streams use a copied buffer. Registration loads dictionaries without blocking unrelated languages; lexicon lifetime and cached load failures are documented. ([51e4838ff](https://github.com/jordansrowles/LeanCorpus/commit/51e4838ff428ea65aea4f4808785f0e27935efcb), [dee58d28d](https://github.com/jordansrowles/LeanCorpus/commit/dee58d28d9cb6306cacacc92384e25a3f88a89be))

## Deprecated

- `ChineseLexicon.Default`: register a language pack or a custom lexicon instead. The legacy fallback remains available and reports its use through `IsFallback` and a trace warning. ([51e4838ff](https://github.com/jordansrowles/LeanCorpus/commit/51e4838ff428ea65aea4f4808785f0e27935efcb))
