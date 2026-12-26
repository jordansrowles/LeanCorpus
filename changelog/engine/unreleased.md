# LeanCorpus 4.4.0

### Works with

- **.NET Support:** .NET 10 and .NET 11
- **Index Support:** reads and writes indexes from 4.0 and later. Migrate a 3.1.1 index before writing to it.
- **Rowles.Text Support:** 2.1.2
- **Compression Package Support:** 2.0.0
- **Language Pack Support:** 1.0.0
- **LeanCorpus.SourceGen Support:** 1.2.0

### Changed

- `AddIndexes` refuses an index whose text was analysed in another way than this writer would, or before LeanCorpus recorded that (3.x and earlier), with an `AnalysisIdentityMismatchException`. Before, it mixed both in one field, so searches missed documents. Set `IndexWriterConfig.AcceptAnalysisIdentityChanges` to import it as it is. ([d175ed6d8](https://github.com/jordansrowles/LeanCorpus/commit/d175ed6d8))
- `UpdateDocuments(field, updates)` applies its updates one at a time. If one fails, those before it can be committed and the rest keep their old versions. Before, a failure stopped the writer and lost every uncommitted document. ([9b4c619bf](https://github.com/jordansrowles/LeanCorpus/commit/9b4c619bf))
- `IndexBackup.Restore` refuses to replace an index that a writer has open. Before, the writer went on in the directory that was moved away, and its commits were lost. ([d175ed6d8](https://github.com/jordansrowles/LeanCorpus/commit/d175ed6d8))
- Closing a writer stops a `ForceMerge`, `Compact` or `AddIndexes` that another thread is waiting for, which then throws `ObjectDisposedException`. Before, closing waited for it to finish. ([d175ed6d8](https://github.com/jordansrowles/LeanCorpus/commit/d175ed6d8))
- Deletes and updates refuse a term with half a surrogate pair, which cannot be stored. Before, they removed the documents that hold the replacement character instead. ([d175ed6d8](https://github.com/jordansrowles/LeanCorpus/commit/d175ed6d8))
- `WildcardAutomaton` refuses a pattern that needs more than 65,536 states. Wildcard searches still accept any pattern. ([5cc443144](https://github.com/jordansrowles/LeanCorpus/commit/5cc443144))
- LINQ queries give the answer that the same query gives in memory, or throw `NotSupportedException`. Before, unsupported operators such as `Distinct` were left out or lost the filter, and comparisons with another `StringComparison`, with `null` or through a changing cast gave wrong results. ([355f7f820](https://github.com/jordansrowles/LeanCorpus/commit/355f7f820))
- A LINQ query that is cancelled throws `OperationCanceledException`, and one that runs out of time throws `TimeoutException`. Before, both returned part of the results. ([355f7f820](https://github.com/jordansrowles/LeanCorpus/commit/355f7f820))
- LINQ queries return every match. Before, they stopped at 10,000 without `Take`. ([355f7f820](https://github.com/jordansrowles/LeanCorpus/commit/355f7f820))
- Generated mappings do not require a collection to have values unless the attribute says `Required = true`, so an empty one can be indexed and read. ([e111229c3](https://github.com/jordansrowles/LeanCorpus/commit/e111229c3))
- The source generator reports a decimal with a date encoding (LCGEN014), a file-local type, and a number field that uses the `_lat` or `_lon` name of a geo point. ([e111229c3](https://github.com/jordansrowles/LeanCorpus/commit/e111229c3))
- Ranges in a range facet count towards `MaxExactFacetBuckets`, as other buckets do. ([60774d84c](https://github.com/jordansrowles/LeanCorpus/commit/60774d84c))
- Sorting by a number that is only stored as text no longer reads commas as digits: `1,5` counted as 15. An index sort already ignored such text, so the two could disagree. ([60774d84c](https://github.com/jordansrowles/LeanCorpus/commit/60774d84c))
- `RrfQuery` has a `WindowSize`: how many of each child query's best documents count, 1,000 by default. ([e563b8c91](https://github.com/jordansrowles/LeanCorpus/commit/e563b8c91))
- In query text, a boost outside brackets multiplies the one inside: `(york^2)^3` has a boost of 6. Before, the outer one replaced it. ([71ad55261](https://github.com/jordansrowles/LeanCorpus/commit/71ad55261))

### Fixed

- An analyser or character filter that throws part way through a document no longer stops the writer, which lost every document since the last commit. Only that document is left out, or its whole block, and an update keeps the old version. This also covers a filter chain whose words cannot be indexed, such as `SynonymGraphFilter` with phrases and no `FlattenGraphFilter`, and tokens with wrong offsets. ([9b4c619bf](https://github.com/jordansrowles/LeanCorpus/commit/9b4c619bf))
- Fixed number range and set searches running at once on the same searcher giving wrong hits or errors, in every earlier release. ([058fe9c39](https://github.com/jordansrowles/LeanCorpus/commit/058fe9c39))
- Fixed number fields that hold NaN beside other numbers. Range searches missed some of the numbers, and a merge left them out for good. ([058fe9c39](https://github.com/jordansrowles/LeanCorpus/commit/058fe9c39))
- Fixed a commit on another thread being able to publish some children of a document block that failed. ([d175ed6d8](https://github.com/jordansrowles/LeanCorpus/commit/d175ed6d8))
- Fixed a writer opened without soft deletes removing documents that were soft deleted earlier and still within their retention. ([d175ed6d8](https://github.com/jordansrowles/LeanCorpus/commit/d175ed6d8))
- A merge checks its source files first, unless they are known to be intact, and stops when one is damaged. Before, it copied the damage into a new file with a valid checksum, where nothing could find it. ([d175ed6d8](https://github.com/jordansrowles/LeanCorpus/commit/d175ed6d8))
- A vector that is changed to hold NaN or infinity after its `VectorField` was made is refused when the document is added. ([d175ed6d8](https://github.com/jordansrowles/LeanCorpus/commit/d175ed6d8))
- Fixed very long terms stopping the process in prefix, wildcard and contained-text searches. ([5cc443144](https://github.com/jordansrowles/LeanCorpus/commit/5cc443144))
- Fixed short wildcard patterns with many question marks after a star, such as `*a????????????????????????`, using all memory. ([5cc443144](https://github.com/jordansrowles/LeanCorpus/commit/5cc443144))
- Fixed the term dictionary writer never finishing once a dictionary reaches 1 GB. ([5cc443144](https://github.com/jordansrowles/LeanCorpus/commit/5cc443144))
- Damaged postings that declare more documents than they hold are refused before memory is reserved for them, and `PackedIntCodec.Unpack` refuses input that is too short instead of reading past it. ([5cc443144](https://github.com/jordansrowles/LeanCorpus/commit/5cc443144))
- Opening an index notices when a file that a segment was written with is missing, such as its doc values, and uses an older commit if there is one. Before, sorting, facets and collapsing gave wrong results. ([d175ed6d8](https://github.com/jordansrowles/LeanCorpus/commit/d175ed6d8))
- Files that change between being written and being committed are checked before they are trusted. ([d175ed6d8](https://github.com/jordansrowles/LeanCorpus/commit/d175ed6d8))
- Fixed preparing a durable commit saving the statistics of the wrong commit to disk. ([d175ed6d8](https://github.com/jordansrowles/LeanCorpus/commit/d175ed6d8))
- Fixed a merge being lost when the metrics collector throws, a rolled-back import keeping its vector dimensions, and a segment being merged twice when a merge policy lists it twice. ([d175ed6d8](https://github.com/jordansrowles/LeanCorpus/commit/d175ed6d8))
- Fixed closing an index from finishing while an operation that was already running still used a searcher. ([d175ed6d8](https://github.com/jordansrowles/LeanCorpus/commit/d175ed6d8))
- Fixed very long words stopping the process in the Porter, light English and KStem stemmers, and `PathTreeTokeniser` failing on paths with more than 64 parts. The same fixes are in `Rowles.Text`. ([cf66c224b](https://github.com/jordansrowles/LeanCorpus/commit/cf66c224b))
- Fixed LINQ queries with `!=`, `!`, `<` and `>` on fractions, a value on the left, `List<double>.Contains`, wildcard characters in text, several `Skip` and `Take` calls, a second `OrderBy`, missing numbers in an order, and `First`, `Last`, `Single` and `Count` with a predicate. ([355f7f820](https://github.com/jordansrowles/LeanCorpus/commit/355f7f820))
- LINQ queries load binary fields, order by whole numbers, and search dates. For a `DateTimeOffset`, set `NumericEncoding` on the field descriptor. The source generator does so. ([355f7f820](https://github.com/jordansrowles/LeanCorpus/commit/355f7f820), [e111229c3](https://github.com/jordansrowles/LeanCorpus/commit/e111229c3))
- Geo points are stored in the same way in every culture. Before, a culture with decimal commas stored points that could not be read back. Generated mappings now read those too. ([e111229c3](https://github.com/jordansrowles/LeanCorpus/commit/e111229c3))
- Generated mappings refuse a `ulong` above `long.MaxValue`, which was stored as a negative number, and can read back `DateTimeOffset.MaxValue` stored as ticks. ([e111229c3](https://github.com/jordansrowles/LeanCorpus/commit/e111229c3))
- Fixed generated code that did not compile for field names with quotes, similar property names, arrays with several dimensions, and required members that are not mapped. Generated schemas check vector dimensions, and an unrelated edit no longer runs the generator again. ([e111229c3](https://github.com/jordansrowles/LeanCorpus/commit/e111229c3))
- Facets count every value when segments or documents hold a field in different string DocValues. Before, some values were left out, or the search was refused. ([60774d84c](https://github.com/jordansrowles/LeanCorpus/commit/60774d84c))
- Sorting by an indexed sort finds the right first documents when a field with several numbers includes NaN. Existing segments are recognised, and need no rewrite. ([60774d84c](https://github.com/jordansrowles/LeanCorpus/commit/60774d84c))
- The first estimate of a cardinality sketch could be zero at low precision. ([60774d84c](https://github.com/jordansrowles/LeanCorpus/commit/60774d84c))
- `MultiReader` marks a hit count that was cut short as partial, and gives equal facet values one bucket. ([60774d84c](https://github.com/jordansrowles/LeanCorpus/commit/60774d84c))
- `RrfQuery` gives the same order for every page size, and `TotalHits` counts every match. Before, only as many documents as were asked for counted in each child query. ([e563b8c91](https://github.com/jordansrowles/LeanCorpus/commit/e563b8c91))
- `RrfQuery.Combine` refuses a constant of zero or less, works with very large ones, and marks its result as partial when one of its lists is. ([e563b8c91](https://github.com/jordansrowles/LeanCorpus/commit/e563b8c91))
- `MultiReader` ranks the child queries of `RrfQuery` over all its indexes. Before, ranks started again in each index. ([e563b8c91](https://github.com/jordansrowles/LeanCorpus/commit/e563b8c91))
- `MoreLikeThisQuery` in a `MultiReader` uses the terms of the source document in every index and leaves out only that document. ([e563b8c91](https://github.com/jordansrowles/LeanCorpus/commit/e563b8c91))
- Cosine similarity counts small parts of long vectors next to a large one, and the vector graph finds very small similarities. Before, a search could choose the wrong document. ([f7ce604e4](https://github.com/jordansrowles/LeanCorpus/commit/f7ce604e4))
- An index merges after `NormaliseVectors` was changed. Before, every merge of its vector fields failed. ([f7ce604e4](https://github.com/jordansrowles/LeanCorpus/commit/f7ce604e4))
- Int8 vector files from older versions are refused when their scale cannot give usable values. ([f7ce604e4](https://github.com/jordansrowles/LeanCorpus/commit/f7ce604e4))
- A filter in a vector search takes much less memory. Before, it kept and sorted a score for every matching document. ([f7ce604e4](https://github.com/jordansrowles/LeanCorpus/commit/f7ce604e4))
- `Within` and `Contains` shape searches notice small gaps. Before, a point could cover a tiny rectangle, and a line with a small gap in its cover counted as covered. ([48df81587](https://github.com/jordansrowles/LeanCorpus/commit/48df81587))
- A shape over the whole world contains a circle around the whole world. ([48df81587](https://github.com/jordansrowles/LeanCorpus/commit/48df81587))
- `GeoDistanceQuery` uses the point itself when a number field has the `_lat` or `_lon` name of its coordinates. Before, it could search at a place that was never stored. ([48df81587](https://github.com/jordansrowles/LeanCorpus/commit/48df81587))
- Polygons with very many corners or holes are checked in seconds. Before, the time grew with the square of their number. ([48df81587](https://github.com/jordansrowles/LeanCorpus/commit/48df81587))
- Cached results are kept apart for patterns with `(?i)` under different cultures. Before, a Turkish search could get the result of an English one. ([71ad55261](https://github.com/jordansrowles/LeanCorpus/commit/71ad55261))
- The `Terms` of `TermsQuery`, `TermInSetQuery` and `SynonymQuery` cannot be changed through a cast, and `SegmentReader.GetFuzzyMatches` returns a copy. Before, such a change gave later searches wrong results. ([71ad55261](https://github.com/jordansrowles/LeanCorpus/commit/71ad55261))
- `FunctionScoreQuery` prepares its value source with `DoubleValuesSource.Rewrite`, as `FunctionQuery` does. It is prepared once for each searcher. ([71ad55261](https://github.com/jordansrowles/LeanCorpus/commit/71ad55261))
- `Int64RangeQuery` and `Int64PointInSetQuery` compare boosts exactly, and a boost very close to 1 counts in every query. ([71ad55261](https://github.com/jordansrowles/LeanCorpus/commit/71ad55261))
- `TermVectorHighlighter` and `PostingsHighlighter` mark only words of the value they are given, when a field has several. Before, they could mark the wrong words. ([48f3b06bf](https://github.com/jordansrowles/LeanCorpus/commit/48f3b06bf))
- `KStemmer` gives the same stems in an analyser as on its own. Before, an index kept words such as `children`, `feet` and `organization` as they were. Index fields that use it again to find their stems. The same fix is in `Rowles.Text`. ([48f3b06bf](https://github.com/jordansrowles/LeanCorpus/commit/48f3b06bf))
- Offsets point to whole characters when a character filter replaces an emoji or another character of two halves, and replaced text always has a place in the source. ([48f3b06bf](https://github.com/jordansrowles/LeanCorpus/commit/48f3b06bf))
- `HyphenatedWordsFilter` keeps the number of positions that a token covers. ([48f3b06bf](https://github.com/jordansrowles/LeanCorpus/commit/48f3b06bf))
