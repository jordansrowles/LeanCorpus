# Rowles.Text 2.1.0 (unreleased)

## Added

- Optional data-only Chinese, Japanese, Korean and South-East Asian language packs, shared with LeanCorpus through explicit `AnalyserFactory.UseLexicon` registration. Pack pipelines declare identities containing the lexicon identity; existing pipelines and identities remain unchanged without registration.
- `LanguageLexicon` stream and file loading, `AnalyserFactory.CreateWithLexicon` for per-analyser lexicons, frequency-based Chinese segmentation, Korean lattice segmentation with discard decompounding, and dictionary segmentation for Thai, Lao, Burmese and Khmer.
- A deterministic MeCab compiler and lattice codec v2 with separate left and right context IDs, supporting the full application-supplied UniDic source, discarding empty surfaces as MeCab does, and retaining codec v1 reading.
- Factory language codes `th`, `lo`, `my` and `km`, with distinct identities for lexicon-free and dictionary-backed pipelines.

## Changed

- Japanese codec files are memory mapped, and embedded codecs are read directly from the assembly image.

## Fixed

- Reject MeCab matrices that exceed the codec section limit before allocation, reject invalid embedded-stream positions, and prevent embedded lexicon reads after disposal.

## Deprecated

- `ChineseLexicon.Default`: register a language pack or a custom lexicon instead. The legacy fallback remains available and reports its use through `IsFallback` and a trace warning.
