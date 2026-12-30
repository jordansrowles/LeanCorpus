# Token filters

Token filters receive tokens after tokenisation and can normalise, remove, replace, or add alternatives. Their order changes indexed terms, positions, offsets, and therefore query behaviour.

## Build a pipeline

```csharp
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Analysis.Tokenisers;

var analyser = new Analyser(
    tokeniser: new Tokeniser(),
    new LowercaseFilter(),
    new TextFoldingFilter(),
    new StopWordFilter(StopWords.English),
    new PorterStemmerFilter());
```

The example normalises before checking stop words and stems only the surviving terms.

## Normalisation and rewriting

| Filter | Behaviour and configuration |
|---|---|
| `LowercaseFilter` | Lowercases token text. Place before case-sensitive dictionaries. |
| `TextFoldingFilter` | Turns letters into the plain letters that people type, so `cafe` finds `café`. See [Text folding](#text-folding). |
| `AccentFoldingFilter` | Obsolete, and removed in 5.0. Use `TextFoldingFilter`. It removes accents in every script and changes nothing else. |
| `DecimalDigitFilter` | Converts Unicode decimal digits to their ASCII equivalents. |
| `ClassicFilter` | Removes English possessives, and periods from uppercase acronyms such as `U.S.A.`. Other periods, as in `example.com`, stay. |
| `PatternReplaceFilter` | Applies a regular expression replacement to each token. Accepts a pattern and replacement, or a compiled `Regex`. |
| `ReverseStringFilter` | Reverses Unicode scalars, not grapheme clusters, for suffix-oriented indexing. Query analysis must mirror it. |
| `TruncateTokenFilter` | Limits token text to `maxLength` Unicode scalars and preserves incoming UTF-16 source offsets. Truncation can create collisions. |
| `HyphenatedWordsFilter` | Recombines words split across hyphenated line endings. Configure the separator and use `Finish` by completing the analyser normally. |
| `WordDelimiterFilter` | Splits punctuation, case, and letter-digit transitions. Controls include generated word and number parts, concatenation, original preservation, case splitting, numeric splitting, and possessive stemming. |

### Text folding

`TextFoldingFilter` makes words with and without accents the same. Put it after `LowercaseFilter`, and use the same folding for indexing and searching.

```csharp
var analyser = new Analyser(new Tokeniser(), new LowercaseFilter(), new TextFoldingFilter(TextFolding.German));

string folded = TextFolding.General.Fold("Café in Łódź"); // Cafe in Lodz
```

| Folding | What it does |
|---|---|
| `TextFolding.General` | The default, for most languages. Removes accents from Latin, Greek and Cyrillic letters, and vowel marks from Arabic and Hebrew. Writes `ß`, `æ`, `ø`, `ł` and `đ` as plain letters, `ς` as `σ`, `ﬁ` as `fi`, and full-width letters as normal ones. |
| `TextFolding.German` | Also writes `ae`, `oe` and `ue` as `a`, `o` and `u`. `Müller`, `Mueller` and `Muller` are then the same word. |
| `TextFolding.Spanish` | Keeps `ñ`. |
| `TextFolding.SwedishAndFinnish` | Keeps `å`, `ä` and `ö`. |
| `TextFolding.DanishAndNorwegian` | Keeps `æ`, `ø` and `å`. |
| `TextFolding.AccentsOnly` | Gives the terms of `AccentFoldingFilter`, for an index that was built with it. |

`TextFolding.General.Keep("çğş")` makes a folding that leaves more letters as they are. The marks of Hindi, Thai, Japanese and other scripts always stay, except with `AccentsOnly`, because without them it is another word.

`new TextFoldingFilter(folding, keepOriginal: true)` also keeps the word as it was, at the same position. Use it for indexing only.

With a stemmer, the order matters. A stemmer looks for the endings of its language, and in many languages some have accents. Folding first makes both spellings match, but the stemmer then recognises fewer endings. Folding last keeps the stems right, but a search typed without accents can miss.

Each built-in folding has a version, such as `rowles-folding/general/1.0.0`, in `Identity`. The version changes when its result changes, and the fields that use it must then be indexed again. An analyser that you build yourself has no version of its own: use `AnalysisIdentity.Assign` to have the index check it.

Example compound-word configuration:

```csharp
var delimiter = new WordDelimiterFilter
{
    GenerateWordParts = true,
    GenerateNumberParts = true,
    CatenateWords = true,
    SplitOnCaseChange = true,
    SplitOnNumerics = true,
    PreserveOriginal = true,
};
```

For `WiFi4Schools_test`, this can emit component terms and same-position alternatives. Inspect phrase behaviour when enabling several output forms.

## Selection and limits

| Filter | Behaviour and configuration |
|---|---|
| `StopWordFilter` | Removes the default or supplied stop-word set. |
| `LengthFilter` | Keeps tokens between `minLength` and `maxLength` Unicode scalars. |
| `KeepWordFilter` | Keeps only tokens in the supplied set. |
| `TypeTokenFilter` | Keeps or rejects configured token types through `keepMatching`. |
| `UniqueTokenFilter` | Removes duplicate token text from one analysed stream. |
| `LimitTokenCountFilter` | Emits at most `maxTokenCount` tokens. Prefer the writer token budget when the requirement is a document-wide safety policy. |

A removed token leaves a gap, so a phrase does not match across it. Before 4.3, `LengthFilter`, `KeepWordFilter` and `TypeTokenFilter` closed the gap; reindex to correct the positions of fields that use them.

## Stemming and protected terms

| Filter | Behaviour and configuration |
|---|---|
| `PorterStemmerFilter` | Applies Porter stemming. Can share a `KeywordMarkerFilter`. |
| `StemTokenFilter` | Wraps another `ISpanStemmer`. Can share a keyword marker. |
| `HunspellStemFilter` | Uses a `HunspellDictionary`; `injectAlternates` controls whether alternatives are emitted. |
| `KeywordMarkerFilter` | Names terms that stemmers leave unchanged. Pass it to the stemmer: on its own in a chain it does nothing. |

```csharp
var protectedTerms = new KeywordMarkerFilter(
    ["leancorpus", "dotnet"]);

var analyser = new Analyser(
    new Tokeniser(),
    new LowercaseFilter(),
    protectedTerms,
    new PorterStemmerFilter(protectedTerms));
```

See [Hunspell](07-hunspell.md) for dictionary loading and limitations.

## Synonyms, shingles, and token graphs

| Filter | Behaviour and configuration |
|---|---|
| `SynonymGraphFilter` | Expands source phrases into alternate token-graph edges. |
| `FlattenGraphFilter` | Converts graph edges to unit-length positions for postings. Required before indexing a graph-producing pipeline. |
| `ShingleFilter` | Emits connected token n-gram graph edges. Configure minimum and maximum size, unigram output, and separator. |
| `CommonGramsFilter` | Emits bigrams for adjacent unit-position common words using a supplied word set and separator; preserves incoming graph lengths and does not combine across gaps or same-position alternatives. |

```csharp
var synonyms = new SynonymMap();
synonyms.Add("nyc", ["new", "york"]);

var analyser = new Analyser(
    new Tokeniser(),
    new LowercaseFilter(),
    new SynonymGraphFilter(synonyms),
    new FlattenGraphFilter());
```

Expansion increases postings and can change phrase positions. Keep synonym maps bounded and version them with the indexed corpus. Graph-producing filters require `FlattenGraphFilter` at index time; quoted queries retain graph paths and are bounded to prevent unbounded expansion.

## Language and phonetic filters

| Filter | Behaviour and configuration |
|---|---|
| `ElisionFilter` | Removes configured leading articles, with optional case-insensitive matching. Useful for languages with apostrophe elision. |
| `MetaphoneFilter` | Emits a Metaphone encoding. `inject` controls whether the original is retained. |
| `PhoneticAlternatesFilter` | Emits Latin-name phonetic alternatives. Configure `inject` and `maxExpansions`. |

Phonetic expansion is a recall feature, not a replacement for language analysis. Put it on a dedicated field when exact spelling and phonetic matches need different boosts.

## Diagnostics

`CachingTokenFilter` captures materialised `Token` values while forwarding the stream unchanged:

```csharp
var capture = new CachingTokenFilter();
var analyser = new Analyser(
    new Tokeniser(),
    new LowercaseFilter(),
    capture);

capture.Reset();
analyser.Analyse("One TWO", sink);

foreach (var token in capture.Tokens)
    Console.WriteLine($"{token.Text} at {token.StartOffset}");
```

Captured text allocates strings and `Clone()` intentionally returns the same capture instance. Use it for inspection, not as an unnoticed production hot-path filter.

## Character filters

Character filters transform the complete input before tokenisation:

| Filter | Use |
|---|---|
| `HtmlStripCharFilter` | Replaces tags and comments by a space, and entities such as `&eacute;` by their characters. A `<` that starts no tag stays. |
| `MappingCharFilter` | Replaces strings, all in one pass. The longest match counts, and a replacement is not mapped again. |
| `PatternReplaceCharFilter` | Applies a regular expression replacement |

Attach them through `IndexWriterConfig.CharFilters`. Each `ICharFilter.Filter` returns a `CharFilterResult` containing transformed text and a map from transformed UTF-16 offsets back to the input. LeanCorpus composes these maps across configured filters and indexes token offsets against the original field value.

When applying character filters directly, carry the result through the chain and analyse it so the map is applied to emitted tokens:

```csharp
var filtered = new CharFilterResult(source)
    .Apply(new HtmlStripCharFilter())
    .Apply(new PatternReplaceCharFilter(@"\d+", ""));

filtered.Analyse(analyser, sink);
```

Filters that preserve length use identity offset coordinates. Inserted and removed text keeps later token offsets anchored to their original UTF-16 source ranges.

## Ordering checklist

- Apply character filtering before tokenisation.
- Normalise case and accents before lookup filters.
- Mark protected keywords before stemming.
- Expand synonyms after the normalisation expected by the synonym map.
- Flatten graphs before a consumer that requires linear positions.
- Put destructive limits after any expansions they are meant to bound.
- Use equivalent index-time and query-time analysis.
