# Rowles.Text: unreleased (3.0.0)

## Added

- `AnalyserFactory.UseLexiconOnDemand` registers a language's lexicon and loads its data when the language is first used. ([9314622be](https://github.com/jordansrowles/LeanCorpus/commit/9314622be2ff937a1087c73228cc381e56b62546))

## Changed

- **Breaking:** Chinese factory analysis and default identity lookup require a registered lexicon. Use `AnalyserFactory.UseLexicon`, or `CreateWithLexicon` without registration. Existing lexicon pipeline identities are unchanged; replacing the retired implicit Chinese pipeline requires reindexing or explicit acceptance of the new identity.
- **Breaking:** `MediaWikiTokeniser` accepts `UrlEmailTokeniser` directly for its optional body-text tokeniser.

## Removed

- **Breaking:** Removed `Uax29UrlEmailTokeniser`; use `UrlEmailTokeniser`.
- **Breaking:** Removed `ChineseLexicon`, including `Default`, `IsFallback`, implicit dictionary-file discovery and the built-in fallback. Register or explicitly supply a `LanguageLexicon` instead. No language pack dependency is added.
- **Breaking:** Removed `AccentFoldingFilter`, deprecated in 2.2.0. `new TextFoldingFilter(TextFolding.AccentsOnly)` gives the same terms. ([2eeab2149](https://github.com/jordansrowles/LeanCorpus/commit/2eeab21493382e3036a0bbc48cd08366fa266b5d))
