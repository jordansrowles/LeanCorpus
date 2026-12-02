# Rowles.LeanCorpus.SouthEastAsian

Thai, Lao, Burmese and Khmer lexicon data for [LeanCorpus](https://www.nuget.org/packages/LeanCorpus) and
[Rowles.Text](https://www.nuget.org/packages/Rowles.Text) analysis (`th, lo, my, km`).

The package contains the ICU 79.1 break-iterator word lists: Thai (26,392 words), Lao (30,550), Burmese (41,175) and Khmer (81,030). It holds data only and references neither library, so it works
with whichever one the application uses.

## Use

Register the data once, before creating analysers:

```csharp
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.SouthEastAsian;

foreach (var code in SouthEastAsianLexiconPack.LanguageCodes)
    AnalyserFactory.UseLexicon(code, () => SouthEastAsianLexiconPack.Open(code), SouthEastAsianLexiconPack.GetIdentity(code));
var analyser = AnalyserFactory.Create("th");
```

Each language then uses `ScriptDictionaryTokeniser`, which splits its script into the fewest dictionary words without breaking a grapheme cluster.

Registering a lexicon changes the language's analysis identity, which now ends with the
lexicon's identity (`SouthEastAsianLexiconPack.GetIdentity`). An index written with the previous analysis refuses the change
until it is reindexed or the change is accepted with
`IndexWriterConfig.AcceptAnalysisIdentityChanges`.

The data is embedded in the assembly and read in place, without a copy.

## Licence

The package code is licensed under Apache-2.0 (`LICENCE`). The data is Unicode License v3; the Lao list is also BSD-2-Clause and the Burmese list BSD-3-Clause (`licences/icu-LICENSE.txt`).
