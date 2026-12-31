# The query parser

`QueryParser` turns a string into a `Query`.

```csharp
var parser = new QueryParser(defaultField: "body", analyser: new StandardAnalyser());
Query q = parser.Parse("+quick brown -fox");
var hits = searcher.Search(q, 10);
```

The constructor above preserves compatibility limits for trusted input. For
user-supplied query text, pass `QueryParserOptions` so the parser bounds work
before it creates executable queries:

```csharp
var options = QueryParserOptions.Default with
{
    MaxInputChars = 16_384,
    MaxTokens = 2_048,
    MaxSyntaxDepth = 32,
    MaxQueryClauses = 1_024,
    MaxAnalysedTokens = 4_096,
    MaxAnalysedTokenChars = 262_144,
    MaxWildcardPatternChars = 256,
    MaxRegexpPatternChars = 512
};
var parser = new QueryParser("body", new StandardAnalyser(), options);

try
{
    Query query = parser.Parse(userInput);
}
catch (QueryParseException exception)
{
    // Return a bounded-query error to the caller.
}
```

`QueryParserOptions.Default` also bounds phrase token graphs by token count,
edge count, traversal steps, paths, compiled terms and generated clauses. Limit
violations throw `QueryParseException`; parser instances remain reusable after
a rejected input. The existing constructors do not apply the default options,
so applications that accept untrusted text should pass an options object.

Analysis shares `MaxAnalysedTokens` and `MaxAnalysedTokenChars` across ordinary
terms and quoted phrases. The defaults are 16,384 emitted tokens and 1,048,576
UTF-16 characters. The sink checks both limits before copying token text, so an
expanding analyser cannot buffer all its output before the compiler rejects it.
Use these limits alongside `MaxQueryClauses`; graph tokens can compile into fewer
clauses than the analyser emits.

`QueryParseException.Offset` is the zero-based UTF-16 code-unit offset in the
original query string. It includes field prefixes and phrase quotes, and errors
from analysis or complex-phrase parsing retain their position in that full
string.

## Grammar

| Construct | Meaning |
|---|---|
| `term` | Match default field |
| `field:term` | Match specific field |
| `"a phrase"` | Phrase query. One word in quotes is searched as that word |
| `"a phrase"~2` | Phrase with slop |
| `+term` | Required clause |
| `-term` | Excluded clause |
| `(a b)` | Grouping |
| `prefix*` | Prefix query |
| `wild?card` | Wildcard query |
| `fuzzy~1` | Fuzzy, with 0, 1 or 2 edits. The number is required |
| `term^2.5` | Boost |
| `(term^2)^3` | Nested boosts multiply, here to 6 |
| `[a TO z]` | Inclusive text range |
| `{a TO z}` | Exclusive text range |
| `/pattern/` | Regular expression |
| `a AND b`, `a OR b`, `a NOT b` | Explicit Boolean operators |

Empty input returns an empty `BooleanQuery` that matches nothing.

## Search overload

```csharp
var hits = searcher.Search("body", "+quick -fox", topN: 10);
```

The third arg accepts an analyser; pass `null` for the searcher default.

## Fields with different analysers

The parser's analyser is used for every field that has no other. Name the rest in `FieldAnalysers`, with the analysers
the index is written with. A `StringField` holds exact values, which nothing analyses, so give it a `KeywordAnalyser`:

```csharp
var parser = new QueryParser("body", new StandardAnalyser())
{
    FieldAnalysers = new Dictionary<string, IAnalyser>
    {
        ["title"] = AnalyserFactory.Create("en"),
        ["code"] = new KeywordAnalyser()
    }
};
Query query = parser.Parse("Universit* AND code:AB*");
```

A parser that is made with an analyser factory can be used by several threads at once. Each parse then takes its own copy
of these analysers, so they must implement `IThreadLocalAnalyser`, as the built-in ones do.

## Wildcards and ranges

The text of wildcards, prefixes and ranges gets the letters of the index from the analyser of its field, as words do. In
a field with a `StandardAnalyser`, `Universit*` becomes `universit*` and `[Unicorn TO Unix]` becomes `[unicorn TO unix]`.
Stop words are kept, so `THE*` becomes `the*`. Regular expressions are always used as typed.

The analyser does this through `ITermNormaliser`, which turns a text into one word. Without it, or when the text is not
one word, `QueryParser` uses the text as typed. `Wi-Fi*` is two words for a `StandardAnalyser`, so it stays `Wi-Fi*` and
finds nothing. `AnalysingQueryParser` throws a `QueryParseException` instead, which suits an application that wants to
tell its users why:

```csharp
var parser = new AnalysingQueryParser("body", new StandardAnalyser());
Query query = parser.Parse("Wi-Fi*"); // throws
```

A parser of your own can override `AnalyseMultiTerm` and `AnalyseRangeBound`, which are told the field.

### Wildcards on a field with a stemmer

On a Spanish field `Corazón*` becomes `corazon*`. The index of such a field holds stems, not whole words. English stores both
`university` and `universities` as `universiti`:

| Search | Finds them | Why |
| --- | --- | --- |
| `Universit*` | Yes | The stem starts with it |
| `universities*` | No | It is longer than the stem |
| `*sities` | No | The ending is not in the index |

Stemmers also replace some endings. Spanish stores `conferencia` as `conferent`,
so `conferenc*` does not find it, and `conferen*` does. Arabic stemming removes
some beginnings as well.

For wildcards on whole words, index the same text a second time in a field
without a stemmer, and send wildcard searches there:

```csharp
var config = new IndexWriterConfig
{
    FieldAnalysers =
    {
        ["body"] = AnalyserFactory.Create("en"),
        ["body_words"] = new StandardAnalyser()
    }
};

document.Add(new TextField("body", text));
document.Add(new TextField("body_words", text));

Query query = new QueryParser("body_words", new StandardAnalyser()).Parse("Universities*");
```

Chinese, Japanese, Korean, Thai, Lao, Burmese and Khmer have no stemmer, but the
typed text must be one word for the analyser. A longer text that it splits is
used as typed.

## Complex phrases

`ComplexPhraseQueryParser` keeps ordinary quoted phrases on the graph-aware
phrase compiler. Flat, parenthesised `OR` groups are the only supported complex
phrase slots. For example:

```csharp
var parser = new ComplexPhraseQueryParser("body", new StandardAnalyser());
Query ordinary = parser.Parse("\"quick brown fox\"");
Query ordinaryWithSlop = parser.Parse("\"quick brown fox\"~2");
Query alternatives = parser.Parse("\"quick (fast OR swift) brown\"");
Query alternativesWithSlop = parser.Parse("\"quick (fast OR swift) brown\"~2");
```

Each alternative group must contain at least two simple, unescaped terms, and
each term must analyse to one linear token. `OR` is case-insensitive and has
grammar meaning only inside a flat parenthesised alternative group. The words
`AND`, `OR`, `NOT` and `TO` remain analyser text in an ordinary quoted phrase.
Phrases without alternatives retain token-graph-aware analysis.

`InOrder` defaults to `true` and controls whether slots in a multi-slot,
span-based complex phrase must match in query order. Setting it to `false`
exposes the existing unordered `SpanNearQuery` behaviour without changing
slop. It does not affect ordinary analysed phrases or broaden the accepted
grammar:

```csharp
var unorderedParser = new ComplexPhraseQueryParser("body", new StandardAnalyser())
{
    InOrder = false
};

Query unordered = unorderedParser.Parse("\"quick (fast OR swift) brown\"");
```

With slop `0`, `InOrder = true` matches `quick fast brown` but not
`brown fast quick`; `InOrder = false` permits either order. A single group such
as `"(fast OR swift)"` is one slot and returns `SpanOrQuery` directly, so it
has no relative ordering requirement.

Embedded query operators that cannot retain position-preserving semantics are
unsupported and throw `QueryParseException`:

```text
"foo* bar"
"foo~2 bar"
"/foo.*/ bar"
"foo^2 bar"
"foo^=2 bar"
"foo|bar baz"
"field:foo bar"
"[alpha TO omega]"
"{alpha TO omega}"
"+foo bar"
"-foo bar"
"quick (fast^2 OR swift) brown"
```

This is the LeanCorpus 4.0 parser contract: unsupported syntax is rejected
rather than simplified or translated to spans.

On the ordinary quoted-phrase path, in-token punctuation remains analyser
input:

```text
foo-bar
c++
a+b
foo/bar
```

Escaped operator characters on that path also remain analyser input:

```text
foo\^bar
foo\|bar
\+foo
\-foo
\/foo
foo\*bar
```

The configured analyser determines the resulting tokens. Escapes do not
broaden the flat alternative grammar; terms inside `(a OR b)` remain simple
and unescaped.

## See also

- <xref:Rowles.LeanCorpus.Search.Parsing.QueryParser>
