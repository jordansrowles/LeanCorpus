# Rowles.LeanCorpus.Japanese

Japanese lexicon data for [LeanCorpus](https://www.nuget.org/packages/LeanCorpus) and
[Rowles.Text](https://www.nuget.org/packages/Rowles.Text) analysis (`ja`).

The package contains NAIST-jdic 0.6.3b-20111013 (485,863 entries), compiled into a lattice codec. It holds data only and references neither library, so it works
with whichever one the application uses.

## Use

Register the data once, before creating analysers:

```csharp
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Japanese;

AnalyserFactory.UseLexicon(JapaneseLexiconPack.LanguageCode, JapaneseLexiconPack.Open, JapaneseLexiconPack.Identity);
var analyser = AnalyserFactory.Create("ja");
```

`ja` then uses `JapaneseTokeniser` over the codec. To use UniDic instead, compile a local copy once with `MeCabDictionaryCompiler` and register the file with `LanguageLexicon.FromFile("ja", path)`.

Registering a lexicon changes the language's analysis identity, which now ends with the
lexicon's identity (`JapaneseLexiconPack.Identity`). An index written with the previous analysis refuses the change
until it is reindexed or the change is accepted with
`IndexWriterConfig.AcceptAnalysisIdentityChanges`.

The data is embedded in the assembly and read in place, without a copy.

## Licence

The package code is licensed under Apache-2.0 (`LICENCE`). The data is BSD-3-Clause, Copyright (c) 2009 Nara Institute of Science and Technology (`licences/mecab-naist-jdic-COPYING.txt`).
