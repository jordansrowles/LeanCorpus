# Rowles.Text 2.1.2

### Works with

- **.NET Support:** .NET 10 and .NET 11
- **LeanCorpus Engine Support:** 4.4.0 has the same analysis code. The package itself does not need LeanCorpus.
- **Language Pack Support:** 1.0.0

### Fixed

- Fixed very long words stopping the process with a stack overflow in `PorterStemmerFilter`, `LightEnglishStemmer`, `KStemmer` and `KStemLexicon`. ([cf66c224b](https://github.com/jordansrowles/LeanCorpus/commit/cf66c224b))
- Fixed `PathTreeTokeniser` failing on a path with more than 64 parts. ([cf66c224b](https://github.com/jordansrowles/LeanCorpus/commit/cf66c224b))
