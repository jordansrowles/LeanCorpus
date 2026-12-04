# Rowles.LeanCorpus.Chinese

Chinese lexicon data for [LeanCorpus](https://www.nuget.org/packages/LeanCorpus) and
[Rowles.Text](https://www.nuget.org/packages/Rowles.Text) analysis (`zh`).

The package contains jieba's `dict.txt` at revision `67fa2e3` (349,046 words with frequencies). It holds data only and references neither library, so it works
with whichever one the application uses.

## Use

Register the data once, before creating analysers:

```csharp
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Chinese;

AnalyserFactory.UseLexicon(ChineseLexiconPack.LanguageCode, ChineseLexiconPack.Open, ChineseLexiconPack.Identity);
var analyser = AnalyserFactory.Create("zh");
```

`zh` then uses `ChineseWordGraphTokeniser`: the most probable path through the graph of dictionary words, as jieba does without its HMM for unknown words.

Registering a lexicon changes the language's analysis identity, which now ends with the
lexicon's identity (`ChineseLexiconPack.Identity`). An index written with the previous analysis refuses the change
until it is reindexed or the change is accepted with
`IndexWriterConfig.AcceptAnalysisIdentityChanges`.

The data is embedded in the assembly and read in place, without a copy.

## Licence

The package code is licensed under Apache-2.0 (`LICENCE`). The data is MIT, Copyright (c) 2013 Sun Junyi (`licences/jieba-LICENSE.txt`).
