# Rowles.Text 2.2.0

### Works with

- **.NET Support:** .NET 10 and .NET 11
- **LeanCorpus Engine Support:** 4.5.0 has the same analysis code. The package itself does not need LeanCorpus.
- **Language Pack Support:** 1.0.0

### Added

- `TextFoldingFilter` makes words with and without accents the same: `cafe` finds `café`, and `ΛΟΓΟΣ` finds `λόγος`. It has presets for general use and for German, Spanish, Swedish and Finnish, and Danish and Norwegian. `TextFolding.Fold` does the same for any text. The result is the same on every system, and no built-in analyser changes. ([ed217acbe](https://github.com/jordansrowles/LeanCorpus/commit/ed217acbe120dde32250132f528f5cddf77bb0f5))
- Greek analyser: `AnalyserFactory.Create("el")`, with `GreekStemmer` (Snowball 3.2.0) and Greek stop words. It folds the text first, so accents, capitals, the final `ς` and older spelling do not matter: `λόγος`, `ΛΟΓΟΣ` and `λόγου` find each other. Some forms, such as `βιβλίο` and `βιβλία`, still get different stems. Index Greek text again if you used another analyser. ([7919e1246](https://github.com/jordansrowles/LeanCorpus/commit/7919e1246d5674f2ce3ca514476c4c3d55907726))
- Analysers for Czech (`cs`), Polish (`pl`), Hungarian (`hu`), Romanian (`ro`), Swedish (`sv`), Danish (`da`), Norwegian (`no`, `nb`, `nn`) and Finnish (`fi`), each with its Snowball 3.2.0 stemmer and stop words. The first four also fold accents, so `mesto` finds `město`. The Nordic languages keep `å`, `ä` and `ø` as letters of their own. Index such text again if you used another analyser. ([8d39765c0](https://github.com/jordansrowles/LeanCorpus/commit/8d39765c006661ab42bd485f5c4f8e33515c04f5))
- Every built-in analyser can prepare the typed part of a wildcard or range (`ITermNormaliser`). It gives one word the letters of the index without stemming it, so `Häuser` becomes `hauser` in German. A pipeline built with `Analyser` does this with its own filters, and custom filters and stemmers can take part. No analyser version changes. ([7fd9fb65f](https://github.com/jordansrowles/LeanCorpus/commit/7fd9fb65f91fbf4ccc76a067f4978d8486285167))
- `AnalyserFactory.Register` gives an analyser of your own a name and an identity, so `AnalyserFactory.Create` accepts it like a language. A name or identity that is already in use is refused, so an index cannot mix two analysers. ([9bae883b1](https://github.com/jordansrowles/LeanCorpus/commit/9bae883b16ad93c6248cca85b7951de24342e603))

### Changed

- The default Korean analyser (`ko`) has a new version, `0.4.0`, because it splits text differently (see Fixed). Index Korean text again. The `LeanCorpus.Korean` pack is not affected. ([35817f894](https://github.com/jordansrowles/LeanCorpus/commit/35817f894a7f4f53d47902aada5c7c148b046831))
- `Create("ja")` and `new JapaneseTokeniser()` without a dictionary say which package to install. ([7919e1246](https://github.com/jordansrowles/LeanCorpus/commit/7919e1246d5674f2ce3ca514476c4c3d55907726))
- Stemming is much faster, with the same stems, so an index stays usable. The `en`, `de`, `fr`, `es` and `ru` analysers take 38% to 55% less time per word on Wikipedia abstracts. A thread that stems more than 256 words keeps the stems of recent words, in 256 KB for each language it uses. ([06a00aea0](https://github.com/jordansrowles/LeanCorpus/commit/06a00aea016179478b5e74b1420412a983fe2337))

### Deprecated

- `AccentFoldingFilter` is obsolete, and is removed in 3.0. `new TextFoldingFilter(TextFolding.AccentsOnly)` gives the same terms, so an index stays usable. `TextFolding.General` is better for a new index: it keeps the marks of Hindi, Thai and Japanese, where the old filter made different words equal. ([ed217acbe](https://github.com/jordansrowles/LeanCorpus/commit/ed217acbe120dde32250132f528f5cddf77bb0f5))

### Fixed

- `CJKBigramTokeniser` and the default Korean analyser split Chinese characters that directly follow another word, as in `대한민국大韓民國` or `iPhone手機`. Before, they became part of that word, and a search for them found nothing. ([35817f894](https://github.com/jordansrowles/LeanCorpus/commit/35817f894a7f4f53d47902aada5c7c148b046831))
