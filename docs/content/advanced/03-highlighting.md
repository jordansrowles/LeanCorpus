# Highlighting

Extract a snippet from stored text with matching terms wrapped in tags.

## Available highlighters

| Highlighter | Method | When |
|---|---|---|
| `Highlighter` | Looks for the query terms in the stored text, or analyses the text when you pass an analyser | General purpose; no term vectors needed |
| `PostingsHighlighter` | Uses term vector character offsets | Fast; needs term vectors with offsets |
| `TermVectorHighlighter` | Uses term vector offsets with phrase position constraints | Phrase-aware; needs term vectors with positions and offsets |
| `HybridHighlighter` | Cascading: tries `TermVectorHighlighter` first, falls back to `Highlighter` | Best of both; automatic selection |

All implement `IHighlighter`.

## Highlighter

```csharp
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Highlighting;

var hl = new Highlighter(preTag: "<mark>", postTag: "</mark>");

Query q = new TermQuery("body", "fox");
string snippet = hl.GetBestFragment(
    text: storedBody,
    query: q,
    maxSnippetLength: 200);
```

Without an analyser it compares text, ignoring case. For a prefix, wildcard or fuzzy query it marks every whole word that the query finds.

### Fields with a stemmer

On such a field the query holds a stem, such as `run`, and the text has `running`. Pass the analyser of the field, and the highlighter marks each word whose analysed form the query finds:

```csharp
IAnalyser analyser = AnalyserFactory.Create("en");
var hl = new Highlighter("<mark>", "</mark>", analyser);

Query q = new QueryParser("body", analyser).Parse("running");
string snippet = hl.GetBestFragment("She was running late for the run", q);
// She was <mark>running</mark> late for the <mark>run</mark>
```

Languages without spaces between words, such as Chinese and Thai, need the analyser too.

The whole text is analysed for every snippet, which takes longer: for 3,000 characters of English, roughly 0.4 ms instead of 0.05 ms on one computer. For long texts, term vectors with offsets are faster. One highlighter can be used by several threads: it copies the analyser when it needs to, and an analyser that cannot be copied is used by one thread at a time.

## HybridHighlighter (automatic)

```csharp
var hl = new HybridHighlighter(preTag: "<em>", postTag: "</em>");

// Pass term vectors when available; falls back to Highlighter otherwise
string snippet = hl.GetBestFragment(storedBody, query, termVectors, maxSnippetLength: 250);
```

## Term vector highlighting

```csharp
var hl = new TermVectorHighlighter(preTag: "<b>", postTag: "</b>");

// Works with term vectors that have position and offset data
string snippet = hl.GetBestFragment(storedBody, query, termVectors, maxSnippetLength: 200);
```

A document can have several values of one field, and their term vectors are stored together. Highlight one value at a time: the highlighter finds the words that belong to the text you pass.

Enable term vectors on the writer, and offsets on the field:

```csharp
var config = new IndexWriterConfig { StoreTermVectors = true };

document.Add(new TextField("body", text, stored: true, boost: 1,
    indexOptions: FieldIndexOptions.DocsAndFreqsAndPositionsAndOffsets));
```

Without offsets it does the same as `Highlighter`. Pass the analyser of the field as the third argument, here or to `HybridHighlighter`, so that stemmed words are marked then too.

A word of a phrase is marked only where the whole phrase matches, with the phrase's slop. A search for
`"red apple"` marks neither `apple red` nor a `red` elsewhere in the text. A term that the query also
contains on its own is marked everywhere.

## What "best fragment" means

The snippet is the highest-scoring window in the source text by query-term density, with at most `maxSnippetLength` characters of the text. The tags, and `...` where the text goes on, are added to that. Returns the start of the text when no terms match.

## Showing a snippet in a web page

A snippet holds the text as it was stored, and nothing in it is encoded. If others wrote the text, do not put the snippet in a page as it is. Use tags that cannot be part of the text, encode the whole snippet, and put in the markup after that:

```csharp
var hl = new Highlighter(preTag: "\uE000", postTag: "\uE001");
string snippet = hl.GetBestFragment(storedBody, query);
string html = WebUtility.HtmlEncode(snippet)
    .Replace("\uE000", "<mark>")
    .Replace("\uE001", "</mark>");
```

## See also

- <xref:Rowles.LeanCorpus.Search.Highlighting.Highlighter>
- <xref:Rowles.LeanCorpus.Search.Highlighting.HybridHighlighter>
- <xref:Rowles.LeanCorpus.Search.Highlighting.IHighlighter>
