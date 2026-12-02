# Rowles.LeanCorpus.Korean

Korean lexicon data for [LeanCorpus](https://www.nuget.org/packages/LeanCorpus) and
[Rowles.Text](https://www.nuget.org/packages/Rowles.Text) analysis (`ko`).

The package contains mecab-ko-dic 2.1.1-20180720 (816,283 entries, the version Lucene's Nori analyser uses), compiled into a lattice codec with its decompositions. It holds data only and references neither library, so it works
with whichever one the application uses.

## Use

Register the data once, before creating analysers:

```csharp
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Korean;

AnalyserFactory.UseLexicon(KoreanLexiconPack.LanguageCode, KoreanLexiconPack.Open, KoreanLexiconPack.Identity);
var analyser = AnalyserFactory.Create("ko");
```

`ko` then uses `KoreanTokeniser`: morphological segmentation with compounds and inflected forms decomposed into their morphemes (Nori's `discard` mode).

Registering a lexicon changes the language's analysis identity, which now ends with the
lexicon's identity (`KoreanLexiconPack.Identity`). An index written with the previous analysis refuses the change
until it is reindexed or the change is accepted with
`IndexWriterConfig.AcceptAnalysisIdentityChanges`.

The data is embedded in the assembly and read in place, without a copy.

## Licence

The package code is licensed under Apache-2.0 (`LICENCE`). The data is Apache-2.0 (`licences/mecab-ko-dic-COPYING.txt`; authors in `licences/mecab-ko-dic-AUTHORS.txt`).
