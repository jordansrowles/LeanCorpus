# Spelling suggestions

`DidYouMeanSuggester` proposes indexed terms close to a misspelt query term. Suggestions are ranked by:

```text
document frequency / (1 + edit distance)
```

This favours common terms while still penalising larger edits.

## Suggest from a searcher

```csharp
using Rowles.LeanCorpus.Search.Suggestions;

var suggestions = DidYouMeanSuggester.Suggest(
    searcher,
    field: "title",
    queryTerm: "lukcy",
    maxEdits: 2,
    topN: 5);

foreach (var suggestion in suggestions)
{
    Console.WriteLine(
        $"{suggestion.Term} " +
        $"(distance={suggestion.EditDistance}, df={suggestion.DocFrequency})");
}
```

The first call builds and caches a `SpellIndex` for the searcher and field. The cache is tied weakly to the searcher lifetime.

## Reuse explicitly

Build once when an application controls refresh and suggestion lifecycle:

```csharp
var spell = SpellIndex.Build(searcher, "title");

var first = DidYouMeanSuggester.Suggest(
    spell, "lukcy", maxEdits: 2, topN: 5);
var second = DidYouMeanSuggester.Suggest(
    spell, "frmo", maxEdits: 2, topN: 5);

Console.WriteLine($"{spell.TermCount} indexed terms");
```

`SpellIndex.Build` aggregates and sorts the unique terms and document frequencies of all segments, so rebuild it only after a searcher refresh whose new terms matter to suggestions.

## Candidate algorithm

The index holds the sorted terms of the field. A lookup finds every term within `maxEdits`: it compares the query with the terms in order, shares the work for terms that start alike, and passes over all terms with a start that is already too different. It then ranks what it found by frequency and distance.

## Tuning

| Parameter | Guidance |
|---|---|
| `maxEdits` | Usually `1` or `2`. Larger values broaden candidates sharply and are not supported as a general fuzzy-language model. |
| `topN` | Return only enough alternatives for the interface. |
| Field | Use a field whose indexed terms match what users are expected to type. |

Document frequency makes suggestions corpus-specific. A rare correct brand name may rank below a common unrelated term at the same edit distance. Consider application allow-lists, exact-known-term checks, or business weighting before displaying a replacement.

## UI pattern

Do not silently replace the query by default. A safer flow is:

1. run the original query;
2. if results are weak or empty, request suggestions for analysed query terms;
3. display “Did you mean?” alternatives;
4. rerun only when the user chooses one, or clearly label an automatic fallback.

For multi-word input, analyse the query first and correct individual terms. Preserve quoted phrases and operators when reconstructing parser input.

## Language limitations

Levenshtein distance is most predictable for alphabetic terms. It does not model keyboard layout, phonetics, word segmentation, or language morphology.

CJK behaviour depends heavily on tokenisation. A spelling index built from individual ideographs or short n-grams can produce a large, low-signal candidate set. Test the chosen [tokeniser](../analysis/02-tokenisers.md) and consider a language-specific suggestion service when character edits are not a useful error model.
