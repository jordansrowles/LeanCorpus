# Search analytics

`SearchAnalytics` is an in-memory ring buffer of recent search events.

```csharp
using Rowles.LeanCorpus.Diagnostics;

var analytics = new SearchAnalytics(capacity: 1000);
var config = new IndexSearcherConfig { SearchAnalytics = analytics };
```

## Read events

```csharp
var recent = analytics.GetRecentEvents(count: 50);
foreach (var e in recent)
    Console.WriteLine($"{e.Timestamp:O} {e.QueryType} {e.ElapsedMs}ms hits={e.TotalHits} cache={e.CacheHit}");
```

`GetRecentEvents` returns the latest entries, oldest first, and `DrainEvents` returns everything in the buffer. Both consume what they return; events read once are not returned again.

## Export

```csharp
using var writer = new StreamWriter("./events.json");
analytics.ExportJson(writer);
```

Writes a JSON array; drains the buffer.

## Event fields

`Timestamp`, `QueryType`, `Query`, `ElapsedMs`, `TotalHits`, `CacheHit`.

`Query` holds only the full type name of the query, because what people search for can be personal data. To record the text, such as `+body:run`, turn it on:

```csharp
var analytics = new SearchAnalytics(capacity: 1000) { IncludeQueryText = true };
```

The [slow query log](02-slow-query-log.md) has the same setting, and writes the same text.

## See also

- <xref:Rowles.LeanCorpus.Diagnostics.SearchAnalytics>
