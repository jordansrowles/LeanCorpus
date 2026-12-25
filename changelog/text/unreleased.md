# Rowles.Text 2.1.2

### Fixed

- Fixed very long words stopping the process with a stack overflow in `PorterStemmerFilter`, `LightEnglishStemmer`, `KStemmer` and `KStemLexicon`. ([cf66c224b](https://github.com/jordansrowles/LeanCorpus/commit/cf66c224b))
- Fixed `PathTreeTokeniser` failing on a path with more than 64 parts. ([cf66c224b](https://github.com/jordansrowles/LeanCorpus/commit/cf66c224b))
