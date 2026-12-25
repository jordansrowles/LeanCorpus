# Field collapsing

Field collapsing returns only the best document per unique value of a field. One result per category, author, or product.

```csharp
using Rowles.LeanCorpus.Search.Scoring;

var collapse = new CollapseField("category", CollapseMode.TopScore);
var hits = searcher.SearchWithCollapse(
    new TermQuery("body", "laptop"), topN: 10, collapse);
```

The collapse field must be a `StringField` declared with `FieldUsage.Sort`, which builds its
`SortedDocValues`. Collapsing on a field written without that usage throws `FieldUsageException`:

```csharp
var schema = new IndexSchema();
schema.Add(new FieldMapping("category", FieldType.String) { Usage = FieldUsage.Sort });
var config = new IndexWriterConfig { Schema = schema };
```

`TextField` builds no sorted doc values. To collapse on analysed text, also index the value as a
separate keyword field (for example `category-key` as a `StringField`) and declare that field. See
[declaring field usage](../index-management/07-docvalues.md#declaring-field-usage); a usage added to a
field that already holds documents applies to new documents only, so reindex the older ones.

## Collapse modes

| Mode | Behaviour |
|---|---|
| `TopScore` (default) | Highest-scoring document per group |
| `MinScore` | Lowest-scoring document per group |

Collects matching documents during the search pass with a side-collector, reads the collapse field value per match, and keeps the best-scoring document per unique value. The final top-N is drawn from the survivors, still ordered by score, then by document. Documents without a value form one group of their own.

## Collapsing vs faceting

Faceting counts documents per value. Collapsing picks one document per value. Combine both by running a facet request separately.

## See also

- <xref:Rowles.LeanCorpus.Search.Scoring.CollapseField>
- <xref:Rowles.LeanCorpus.Search.Searcher.IndexSearcher.SearchWithCollapse(Rowles.LeanCorpus.Search.Query,System.Int32,Rowles.LeanCorpus.Search.Scoring.CollapseField)>
