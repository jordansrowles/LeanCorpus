# Slow query log

`SlowQueryLog` writes one JSON line per query that exceeds a latency threshold.

## Setup

```csharp
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Search.Searcher;

using var slowLog = SlowQueryLog.ToFile(
    thresholdMs: 50.0,
    filePath: "./slow-queries.jsonl");

var config = new IndexSearcherConfig { SlowQueryLog = slowLog };
using var searcher = new IndexSearcher(dir, config);
```

Or write to any `TextWriter`:

```csharp
var writer = new StringWriter();
var log = new SlowQueryLog(thresholdMs: 25.0, writer);
```

## Entry format

Each line: `Timestamp` (UTC), `QueryType`, `Query`, `ElapsedMs`, `TotalHits`. The file is JSON Lines.

`Query` holds only the full type name of the query, because what people search for can be personal data. Set `IncludeQueryText = true` to record the text:

```csharp
using var log = new SlowQueryLog(thresholdMs: 25.0, writer) { IncludeQueryText = true };
// "Query":"+body:run -title:\u0022red apple\u0022~2"
```

The text is cut at 4,096 characters. It is for people to read, and cannot always be parsed again. A vector is written with its number of dimensions only. Anyone who can read the file can then read the searches, so protect it as you would the index.

Set `IncludeExplain = true` to add `Explanation`, which shows how the best hit was scored:

```csharp
using var log = new SlowQueryLog(thresholdMs: 25.0, writer) { IncludeExplain = true };
```

Only `TermQuery` and `VectorQuery` can be explained. Entries for other queries, and for queries without hits, have no `Explanation`. It is worked out on the searching thread after the query is timed, and for a vector query costs about as much as the query itself. The explanation of a `TermQuery` names the term, also without `IncludeQueryText`.

## See also

- <xref:Rowles.LeanCorpus.Diagnostics.SlowQueryLog>
