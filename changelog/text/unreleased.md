# Rowles.Text 2.1.2

### Works with

- **.NET Support:** .NET 10 and .NET 11
- **LeanCorpus Engine Support:** 4.4.0 has the same analysis code. The package itself does not need LeanCorpus.
- **Language Pack Support:** 1.0.0

### Fixed

- Fixed very long words stopping the process with a stack overflow in `PorterStemmerFilter`, `LightEnglishStemmer`, `KStemmer` and `KStemLexicon`. ([cf66c224b](https://github.com/jordansrowles/LeanCorpus/commit/cf66c224b))
- Fixed `StemmerAnalyser.Hunspell` failing on a word whose stem is two or more letters longer, such as the Italian `parlo` from `parlare`. Every stemmer now returns -1 when the output is too small, as `ISpanStemmer.Stem` promises. ([a1c9c9c2b](https://github.com/jordansrowles/LeanCorpus/commit/a1c9c9c2bbe355d59c44e20fdf5fde06d5989955))
- Fixed `PathTreeTokeniser` failing on a path with more than 64 parts. ([cf66c224b](https://github.com/jordansrowles/LeanCorpus/commit/cf66c224b))
- `KStemmer` gives the same stems in an analyser as on its own. Before, an index kept words such as `children`, `feet` and `organization` as they were. Index fields that use it again to find their stems. ([48f3b06bf](https://github.com/jordansrowles/LeanCorpus/commit/48f3b06bf))
- Offsets point to whole characters when a character filter replaces an emoji or another character of two halves, and replaced text always has a place in the source. ([48f3b06bf](https://github.com/jordansrowles/LeanCorpus/commit/48f3b06bf))
- `HyphenatedWordsFilter` keeps the number of positions that a token covers. ([48f3b06bf](https://github.com/jordansrowles/LeanCorpus/commit/48f3b06bf))
- `HtmlStripCharFilter` turns entities such as `&eacute;` and `&#233;` into their characters, keeps a `<` that starts no tag, and reads comments and quoted attribute values as one piece. Before, a text such as `a < b` lost everything after the `<`, and `caf&eacute;` became `caf`. Index text with such markup again. ([aa21d06bf](https://github.com/jordansrowles/LeanCorpus/commit/aa21d06bf))
- `MappingCharFilter` replaces the longest match, and does not map a replacement again. Before, the result depended on the order of the dictionary. ([aa21d06bf](https://github.com/jordansrowles/LeanCorpus/commit/aa21d06bf))
- `MetaphoneFilter` gives the right codes for words such as `ghost`, `night`, `school`, `science` and `white`. Index fields that use it again. ([aa21d06bf](https://github.com/jordansrowles/LeanCorpus/commit/aa21d06bf))
- `KeywordAnalyser`, `SimpleAnalyser` and `WhitespaceAnalyser` keep no text. Before, each could hold up to 4,096 long values, 256 MB, for as long as it lived. Their `internCacheSize` has no effect now. ([88ee210a0](https://github.com/jordansrowles/LeanCorpus/commit/88ee210a0))
- `MediaWikiTokeniser` keeps words such as `doesn't` whole, and leaves out the attributes of `<ref name="...">`. Bold, italic and external links end on their own line, bold inside italic keeps its type, and a category gives its name and not its sort key. Text with many openings and no end takes seconds, not minutes. Index fields that use it again. ([5842df495](https://github.com/jordansrowles/LeanCorpus/commit/5842df4956e941c57010a3e5fb66ab5754e0364e))
- `KStemmer` leaves words such as `news`, `focus` and `census` alone also with a word list of your own that does not have them. Before, `news` became `new`. ([133a9f223](https://github.com/jordansrowles/LeanCorpus/commit/133a9f22398d463d7b7ac49d841fa623e4bcc037))
