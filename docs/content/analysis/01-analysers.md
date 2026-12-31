# Analysers

An analyser is the top-level pipeline: tokenise, normalise, filter, output terms.

```mermaid
flowchart LR
    I[Input text] --> C[Character filters]
    C --> T[Tokeniser]
    T --> N[Lowercase and normalisation]
    N --> S[Stop words and selection]
    S --> Y[Synonyms or shingles]
    Y --> M[Stemmer]
    M --> O[Indexed terms, positions, offsets, payloads]
```

The exact order is configured by the analyser. Changing it changes indexed terms and normally requires reindexing existing content.

## Built-in analysers

| Type | Pipeline | When |
|---|---|---|
| `StandardAnalyser` | Basic tokenise, lowercase, stop words | General-purpose text |
| `StemmedAnalyser` | `StandardAnalyser` + Porter2 (`EnglishStemmer`) | English text, broader recall |
| `LanguageAnalyser` | Tokenise, lowercase, stop words, optional stemmer | Language-specific with custom tokeniser/stemmer |
| `IcuAnalyser` | `IcuTokeniser`, lowercase, stop words, optional Thai | Unicode-heavy text |
| `WhitespaceAnalyser` | `WhitespaceTokeniser` only | Punctuation and case should stay |
| `KeywordAnalyser` | `KeywordTokeniser` only | Whole field as one token |
| `SimpleAnalyser` | Letter-only tokenise, lowercase | Ignore digits and punctuation |
| `Analyser` | Your tokeniser and filters | Custom pipeline |

Every built-in analyser also implements `ITermNormaliser`, for the typed part of
a wildcard or range. It returns one word with the letters that the index uses,
and never removes or stems it. `StandardAnalyser` lowercases a stop word, for
example, and its regular `Analyse` pipeline still removes it. A German
`LanguageAnalyser` turns `Häuser` into `hauser`, while `Analyse` returns the stem
`haus`.

A pipeline built with `Analyser` does the same with its own filters. Lower case,
accent folding, digits and elision are applied, and filters that only remove
words or endings are passed over. Any other filter, such as synonyms or
n-grams, makes it refuse. Implement `ITermNormaliser` on a custom filter, or on
a custom stemmer that changes letters, to take part.

## Three starting points

```csharp
using Rowles.LeanCorpus.Analysis;

var standard = new StandardAnalyser();
var stemmed  = new StemmedAnalyser();
var french   = AnalyserFactory.Create("fr");
```

## AnalyserFactory languages

`AnalyserFactory.Create(string)` accepts BCP 47 codes. Region and script subtags are stripped (`en-GB` becomes `en`).

Every pipeline tokenises, lowercases and removes the language's stop words, then applies the stemmer below.

<!-- analysis-languages:start -->
| Code | Tokeniser | Default stemmer | Default analysis identity |
|---|---|---|---|
| `en` | `Tokeniser` | `EnglishStemmer` (Snowball 3.2.0 Porter2) | `rowles-analysis/en/3.2.0` |
| `fr` | `Tokeniser` | `FrenchStemmer` (Snowball 3.2.0) | `rowles-analysis/fr/3.2.0` |
| `de` | `Tokeniser` | `GermanStemmer` (Snowball 3.2.0) | `rowles-analysis/de/3.2.0` |
| `es` | `Tokeniser` | `SpanishStemmer` (Snowball 3.2.0) | `rowles-analysis/es/3.2.0` |
| `it` | `Tokeniser` | `ItalianStemmer` (Snowball 3.2.0) | `rowles-analysis/it/3.2.0` |
| `pt` | `Tokeniser` | `PortugueseStemmer` (Snowball 3.2.0) | `rowles-analysis/pt/3.2.0` |
| `nl` | `Tokeniser` | `DutchStemmer` (Snowball 3.2.0) | `rowles-analysis/nl/3.2.0` |
| `ru` | `Tokeniser` | `RussianStemmer` (Snowball 3.2.0) | `rowles-analysis/ru/3.2.0` |
| `ar` | `Tokeniser` | `ArabicStemmer` (Snowball 3.2.0) | `rowles-analysis/ar/3.2.0` |
| `el` | `Tokeniser` | `GreekStemmer` (Snowball 3.2.0) | `rowles-analysis/el/3.2.0` |
| `cs` | `Tokeniser` | `CzechStemmer` (Snowball 3.2.0) | `rowles-analysis/cs/3.2.0` |
| `pl` | `Tokeniser` | `PolishStemmer` (Snowball 3.2.0) | `rowles-analysis/pl/3.2.0` |
| `hu` | `Tokeniser` | `HungarianStemmer` (Snowball 3.2.0) | `rowles-analysis/hu/3.2.0` |
| `ro` | `Tokeniser` | `RomanianStemmer` (Snowball 3.2.0) | `rowles-analysis/ro/3.2.0` |
| `sv` | `Tokeniser` | `SwedishStemmer` (Snowball 3.2.0) | `rowles-analysis/sv/3.2.0` |
| `da` | `Tokeniser` | `DanishStemmer` (Snowball 3.2.0) | `rowles-analysis/da/3.2.0` |
| `no` | `Tokeniser` | `NorwegianStemmer` (Snowball 3.2.0) | `rowles-analysis/no/3.2.0` |
| `fi` | `Tokeniser` | `FinnishStemmer` (Snowball 3.2.0) | `rowles-analysis/fi/3.2.0` |
| `sk` | `Tokeniser` | `SlovakStemmer` | `rowles-analysis/sk/0.2.0` |
| `zh` | `ChineseWordGraphTokeniser` | None | Requires a registered lexicon |
| `ja` | `JapaneseTokeniser` | None | `rowles-analysis/ja/0.3.0` |
| `ko` | `CJKBigramTokeniser` | None | `rowles-analysis/ko/0.4.0` |
| `th` | `IcuTokeniser` | None | `rowles-analysis/th/0.1.0` |
| `lo` | `IcuTokeniser` | None | `rowles-analysis/lo/0.1.0` |
| `my` | `IcuTokeniser` | None | `rowles-analysis/my/0.1.0` |
| `km` | `IcuTokeniser` | None | `rowles-analysis/km/0.1.0` |
<!-- analysis-languages:end -->

Chinese requires an explicit lexicon and uses dictionary word-graph segmentation, Japanese uses
dictionary-backed Viterbi segmentation, and Korean keeps Hangul word runs
intact. Thai, Lao, Burmese and Khmer keep each run of their script as one token
and remove no stop words. For Arabic, upstream hamza normalisation is recommended.

### Greek

The `el` analyser also [folds the text](03-token-filters.md#text-folding) before it removes stop words and stems, so
accents, capitals, the final `ς` and older spelling do not matter: `λόγος`, `λογος`, `ΛΟΓΟΣ` and `λόγου` all find each
other, and so do `ἄνθρωπος` and `άνθρωποι`.

```csharp
var config = new IndexWriterConfig { DefaultAnalyser = AnalyserFactory.Create("el") };
```

The stems are those of Snowball 3.2.0, which has gaps:

- Some forms of a word get different stems and do not find each other, such as `βιβλίο` and `βιβλία`
  (snowballstem/snowball#344).
- Snowball leaves nothing of a few short words, such as `ίδιο` and `ιστός`. The analyser keeps those as they are, so each
  one finds only itself.

`el` and the languages below are new in 4.5. An index that used another analyser for such text refuses the new one until you index the text again, or set
`AcceptAnalysisIdentityChanges` to keep the old terms.

### Czech, Polish, Hungarian and Romanian

These analysers [fold](03-token-filters.md#text-folding) each stem, so a word can be found when it is typed without
accents: `mesto` finds `město`, and `lodz` finds `Łódź`. The stemmer sees the accents first, because it needs them to know
many endings. A word whose ending has the accent can therefore be missed: `domow` does not find `domów`. In Snowball's
word lists, plain typing finds 67% of the accented words in Polish, 75% in Hungarian, 77% in Czech and 82% in Romanian.

Romanian text may have `ș` and `ț` with a comma or with the older cedilla. Both are the same word.

### Swedish, Danish, Norwegian and Finnish

These are not folded, because `å`, `ä`, `ö`, `æ` and `ø` are letters of their own: `bocker` does not find `böcker`. For
other rules, build a pipeline with `TextFolding.SwedishAndFinnish` or `TextFolding.DanishAndNorwegian`.

`no`, `nb` and `nn` are one analyser. The stemmer is made for Bokmål, and the stop words cover Nynorsk too.

### Language packs

Lexicon data for these languages ships in optional packages that hold data only and reference
neither LeanCorpus nor Rowles.Text, so one package works with either:

| Package | Languages | Data | Licence |
|---|---|---|---|
| `LeanCorpus.Chinese` | `zh` | jieba `dict.txt`, 349,046 words with frequencies | MIT |
| `LeanCorpus.Japanese` | `ja` | NAIST-jdic 0.6.3b-20111013, compiled | BSD-3-Clause |
| `LeanCorpus.Korean` | `ko` | mecab-ko-dic 2.1.1-20180720, compiled | Apache-2.0 |
| `LeanCorpus.SouthEastAsian` | `th`, `lo`, `my`, `km` | ICU 79.1 break-iterator word lists | Unicode v3 (Lao also BSD-2-Clause, Burmese BSD-3-Clause) |

Each pack is versioned on its own; see the language pack release notes under
[Changelog](../changelog/index.md).

Register a pack once, before creating analysers:

```csharp
AnalyserFactory.UseLexicon(ChineseLexiconPack.LanguageCode, ChineseLexiconPack.Open, ChineseLexiconPack.Identity);

var analyser = AnalyserFactory.Create("zh"); // now uses ChineseWordGraphTokeniser over jieba
```

From then on `Create(code)` builds the language's lexicon pipeline: the lexicon's tokeniser,
lower-casing and the language's stop words, without stemming. The registration lasts for the
process and can be made once per language; registering the same identity again does nothing.
Without a registration nothing changes: every existing pipeline keeps its tokens and identity.

`UseLexicon` loads the data at once, so a damaged file fails at registration. To offer many languages and load only
those that are used, call `AnalyserFactory.UseLexiconOnDemand(lexicon)`. The data then loads with the language's first
analyser. With dependency injection, use
[`AddLeanCorpusLexicon`](../getting-started/06-hosting.md#language-packs).

Japanese needs a pack or a dictionary of your own. The engine package has no Japanese dictionary, so without one
`Create("ja")` throws `FileNotFoundException`, unless `lexicons/japanese.jlc` is next to your application.

Use `LanguageLexicon` for your own data, or to build an analyser without registering:

```csharp
// A UniDic copy compiled with MeCabDictionaryCompiler (see Tokenisers):
var unidic = LanguageLexicon.FromFile("ja", "/data/unidic-cwj-3.1.0.jlc");
var analyser = AnalyserFactory.CreateWithLexicon("ja", unidic);
```

`zh` takes a jieba-format dictionary, `ja` and `ko` a `.jlc` codec, and `th`, `lo`, `my` and `km`
a word list. Pack data is read in place from the assembly image, and codec files are memory
mapped. Pack identities are runtime properties, so upgrading a pack DLL cannot leave an
identity constant embedded in the application. Registration loads outside the registry lock;
unrelated languages can still create analysers while a dictionary loads.

`LanguageLexicon` retains mapped Japanese and Korean files until it and its analysers become
collectible and the storage is finalised. Registered lexicons remain for the process lifetime.
For deterministic release, own a disposable `JapaneseDictionary` or `KoreanDictionary` and its
tokeniser instead. Streams without an unmanaged address, including mapped view streams, are
copied and closed after loading. First-load failures are cached; create a fresh `LanguageLexicon`
after correcting the source or recovering from an I/O error.

With a lexicon, the analysis identity is the lexicon pipeline's identity followed by the
lexicon's, for example `rowles-analysis/zh-lexicon/0.1.0+jieba/67fa2e3+sha256:7197c3211ddd9896`
(`AnalyserFactory.GetAnalysisId(code, lexicon)`, or `GetDefaultAnalysisId(code)` once
registered). An index written under another identity refuses the change until it is reindexed or
the change is accepted (see [Index enforcement](#index-enforcement)).

From LeanCorpus 5.0 and Rowles.Text 3.0, Chinese requires an explicit lexicon.
`Create("zh")`, its stemmer overload and `GetDefaultAnalysisId("zh")` throw
`InvalidOperationException` until a lexicon is registered. `CreateWithLexicon` works without
process-wide registration. The deprecated `ChineseLexicon` class, its 41-word fallback and
implicit `lexicons/chinese-dict.txt` discovery have been removed. Registering a dictionary
changes the old `rowles-analysis/zh/0.3.0` identity to the lexicon pipeline identity above;
reindex existing Chinese fields or explicitly accept that change.

### Changing or disabling the stemmer

`AnalyserFactory.Create(string, ISpanStemmer?)` keeps the language's tokeniser and stop words and
replaces the stemmer. Pass `null` for no stemming:

```csharp
var exact   = AnalyserFactory.Create("de", stemmer: null);        // German stop words, no stemming
var custom  = AnalyserFactory.Create("de", new MyGermanStemmer()); // your stemmer
```

A custom stemmer must implement `IShareableSpanStemmer` (safe to share) or
`IThreadLocalSpanStemmer` (cloned per owner). Any other stemmer makes analysis throw
`InvalidOperationException`, as with `LanguageAnalyser`.

### Registering your own analyser

`AnalyserFactory.Register` gives an analyser of your own a name, so `Create` accepts it like a
language. That helps when the name comes from configuration:

```csharp
AnalyserFactory.Register("products", "myapp/products/1", () => new Analyser(
    new Tokeniser(), new LowercaseFilter(), new TextFoldingFilter(TextFolding.General)));

var products = AnalyserFactory.Create("products");
```

The second argument is the [identity](#analysis-identities-and-reindexing) of its output. Change it
whenever the output can change, and an index with the old terms refuses the new analyser. Register
once, before you open an index. The registration lasts for the life of the process, and
`AnalyserFactory.RegisteredAnalysers` lists the names.

Mistakes that could mix two analyses in one index are refused:

| Registration | Result |
| --- | --- |
| The same name and identity again | Nothing happens, and the first function stays |
| The same name with another identity | `InvalidOperationException` |
| An identity that another name has | `InvalidOperationException` |
| A name that stands for a built-in language, or `standard` or `keyword` | `ArgumentException` |
| An identity that starts with `rowles-analysis/` | `ArgumentException` |
| The function returns an analyser that declares another identity | `Create` throws `InvalidOperationException` |

Case does not matter in a name. A language is recognised by the part before the first hyphen, so
`en-products` is English and `my-products` is Burmese. Write `products-en` instead. A later version
can add a language, and a name that then stands for it is refused, so do not use a plain language
code if you can avoid it.

### Analysis identities and reindexing

`AnalyserFactory.GetDefaultAnalysisId(code)` returns an identity such as `rowles-analysis/de/3.2.0`
for the `Create(code)` pipeline. It changes exactly when that pipeline's output can change.
Snowball languages carry the Snowball version of their algorithm, with `+rN` for later
LeanCorpus-only changes; other languages carry a LeanCorpus `0.x.y` version.
`StandardAnalyser` (default stop words) and `StemmedAnalyser` (no keyword marker) also carry
identities, `rowles-analysis/standard/...` and `rowles-analysis/stemmed-en/...`.

An analyser reports its identity through `IAnalysisIdentityProvider`, which `AnalysisIdentity.Of`
reads. A pipeline you configure yourself (a custom stemmer, custom stop words, a keyword marker,
or a hand-built `Analyser`) has no identity unless you give it one:

```csharp
var products = AnalysisIdentity.Assign(myAnalyser, "myapp/en-products/1"); // bump when output changes
```

### Index enforcement

An index records the identity of every analysed field in each commit, and `IndexWriter` refuses a
field whose identity would change, with `AnalysisIdentityMismatchException`. A recorded field is
checked when the writer opens; a new field before its first analysis. An analyser without an
identity is recorded as `unidentified`, and so is every field while writer-level character
filters are configured. Changing between two unidentified analysers is not detected, so identify
custom pipelines with `AnalysisIdentity.Assign` or `AnalyserFactory.Register`.

An index written before 4.0 has no recorded identities, and its analysis matches none of the 4.0
identities, because 4.0 also keeps position gaps where stop words are removed. The writer
therefore refuses to analyse any field into such an index. Reindex from source, or set
`IndexWriterConfig.AcceptAnalysisIdentityChanges` to record the current identities and keep the
existing terms. That setting also accepts a deliberate change on a 4.0 index; existing terms are
not reanalysed either way.

Query analysis happens outside the index. Check a query analyser against the recorded identity
with `IndexAnalysisIdentities.EnsureCompatible(directory, field, analyser)`, or read them all with
`IndexAnalysisIdentities.Read(directory)`.

### Identity changes since 4.0

| Language | Identity | Engine releases | Rowles.Text | What changed |
| --- | --- | --- | --- | --- |
| `ko` | `0.4.0` | 4.5 | 2.2.0 | Chinese characters directly after a word are split into pairs. Before, they became part of that word, so `대한민국大韓民國` was one token and a search for `大韓` missed it |

The writer refuses to add documents to an index whose `ko` fields were analysed with `0.3.0`.
Rebuild that index to find such text, or set `IndexWriterConfig.AcceptAnalysisIdentityChanges` to
keep the existing terms. Searching the index as it is still works. The pipeline with the
`LeanCorpus.Korean` pack has not changed.

An index records no identity for `CJKBigramTokeniser` in an analyser of your own. Rebuild it if its
text has Chinese characters directly after letters, kana or digits.

### Identities before 4.0

Releases before 4.0 reported no identities, and no 4.0 identity describes their output. The
nine Snowball languages of 4.0 had no identity before it. The LeanCorpus-versioned languages number
their earlier output eras, so the 4.0 versions are not `0.1.0`:

| Language | Identity | Engine releases | Rowles.Text | What defines it |
| --- | --- | --- | --- | --- |
| `zh`, `ja`, `ko` | `0.3.0` | 4.0 | 2.0.0 | Stop-word position gaps, whole-token lower-casing, combining marks and supplementary-plane letters, digits and punctuation |
| `zh`, `ja`, `ko` | `0.2.0` | 2.3.0 to 3.1.1 | 1.0.0 | `zh` lexicon tokeniser, `ja` Viterbi segmentation, `ko` no longer bigrams Hangul |
| `zh`, `ja`, `ko` | `0.1.2` | 2.2.0 | | Non-ASCII capitals lower-cased again |
| `zh`, `ja`, `ko` | `0.1.1` | 2.0.0 to 2.1.1 | | Lower-casing only from the first A to Z |
| `zh`, `ja`, `ko` | `0.1.0` | 1.1.1 to 1.4.2 | | CJK bigrams, whole-token invariant lower-casing |
| `sk` | `0.2.0` | 4.0 | 2.0.0 | The 4.0 pipeline changes above, and the stemmer rework: hard final consonants, long vowels, inserted `ie`, adjective degree, infinitives, irregular nouns, `-omat` nouns, no foreign-word `-i` rewrite, syllabic `ĺ`, and no crash on suffix-only tokens |
| `sk` | `0.1.0` | 2.2.0 to 3.1.1 | 1.0.0 | Added in 2.2.0 |

The earlier eras were traced from the source history. They are listed to explain the 4.0
numbers; an index built by those releases records no identity, so 4.0 treats it as unknown.

LeanCorpus 4.0 replaced the earlier Snowball-style suffix tables with the official algorithms, so
fields analysed by an earlier release with `en`, `fr`, `de`, `es`, `it`, `pt`, `nl`, `ru` or `ar`
(and `StemmedAnalyser`) need reindexing. The German stop-word list also gained `ans`, `aufs`,
`ins` and `vom`. Slovak (`sk`) fields need reindexing too: the 4.0 Slovak stemmer writes every
stem with a hard final consonant and joins more forms of one word, so `mesto` and `meste`, `kosť`
and `kosti`, `štát` and `štátu`, or `nový` and `najnovší`, now share a term.

### Tokenisation changes when selecting a pack

The existing Chinese, Japanese and Korean regression texts illustrate the changes when selecting a pack.
The Chinese legacy column describes the retired 4.x/Text 2.x pipeline:

| Language | Legacy pipeline | Pack pipeline |
| --- | --- | --- |
| Chinese | Many single-character tokens, such as `敏`, `捷`, `狐`, `狸` | Dictionary words such as `敏捷` and `狐狸` |
| Japanese | 15 tokens on the existing sample | The same 15 tokens with NAIST-jdic on that sample; other inputs can differ |
| Korean | 12 whitespace-separated Hangul runs | 19 morphemes; endings may remain until part-of-speech filtering is added |

The Thai, Lao, Burmese and Khmer samples split into 7, 8, 7 and 6 tokens respectively with the
ICU word lists. The algorithms use those lists; they do not implement ICU's complete break
iterator. Korean part-of-speech filters, user dictionaries and further decompounding modes are
tracked in [#143](https://github.com/jordansrowles/LeanCorpus/issues/143).

Explicit per-analyser selection uses `AnalyserFactory.CreateWithLexicon(code, lexicon)`. It does
not register a process-wide default. Existing `IcuTokeniser` instances keep their configured
behaviour and do not consult the lexicon registry.


## Per-field override

Set the default on `IndexWriterConfig.DefaultAnalyser`. Override per-field by attaching an `IAnalyser` to a `FieldMapping` inside an `IndexSchema`.

## Inspect tokens

```csharp
foreach (var token in standard.Analyse("The Quick Brown Foxes".AsSpan()))
    Console.WriteLine(token.Text);
// quick, brown, foxes
```

## See also

- [Analysis overview](index.md)
- [Tokenisers](02-tokenisers.md)
- [Stemmers](04-stemmers.md)
- <xref:Rowles.LeanCorpus.Analysis.Analysers.AnalyserFactory>
