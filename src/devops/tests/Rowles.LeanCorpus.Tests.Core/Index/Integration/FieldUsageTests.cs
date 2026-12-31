using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using System.Text.Json.Nodes;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Index.Segment;
using Rowles.LeanCorpus.Search.Aggregations;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Field usages decide which sort and facet structures the writer builds, are recorded per segment and per
/// commit, and are enforced by the searcher.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class FieldUsageTests : IDisposable
{
    private readonly string _root = RepositoryTemporaryStorage.NewPath("tests", "field-usage-");

    public void Dispose() => TestDirectoryFixture.TryDeleteDirectory(_root);

    #region Structures

    [Fact(DisplayName = "Field usage: undeclared fields build no sort or facet structures")]
    public void UndeclaredFields_BuildNoSortOrFacetStructures()
    {
        string path = Write(nameof(UndeclaredFields_BuildNoSortOrFacetStructures), schema: null);

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var reader = Assert.Single(searcher.GetSegmentReaders());
        Assert.False(reader.HasSortedDocValues("tag"));
        Assert.False(reader.HasSortedSetDocValues("tag"));
        Assert.False(reader.HasBinaryDocValues("tag"));
        Assert.False(reader.HasNumericDocValues("price"));
        Assert.False(reader.HasSortedNumericDocValues("price"));
        Assert.False(reader.HasBinaryDocValues("note"));
        Assert.Equal(FieldUsage.None, reader.Info.FieldUsages!["tag"]);
        Assert.Equal(FieldUsage.None, reader.Info.FieldUsages["price"]);
        Assert.Equal(FieldUsage.None, reader.Info.FieldUsages["note"]);

        // Matching and range queries do not need any usage.
        Assert.Equal(1, searcher.Search(new TermQuery("tag", "red"), 10).TotalHits);
        Assert.Equal(2, searcher.Search(new RangeQuery("price", 1, 2), 10).TotalHits);
    }

    [Fact(DisplayName = "Field usage: a segment does not record fields that only other segments hold")]
    public void Segments_RecordOnlyTheirOwnFields()
    {
        string path = Path.Combine(_root, nameof(Segments_RecordOnlyTheirOwnFields));
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = FieldUsageSchemas.SortAndFacet, MergePolicy = NoMergePolicy.Instance }))
        {
            var priced = new LeanDocument();
            priced.Add(new StringField("id", "1"));
            priced.Add(new NumericField("price", 5));
            writer.AddDocument(priced);
            writer.Commit();
            var plain = new LeanDocument();
            plain.Add(new StringField("id", "2"));
            writer.AddDocument(plain);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        Assert.Equal([true, false], searcher.GetSegmentReaders().Select(static reader => reader.Info.FieldUsages!.ContainsKey("price")));
        Assert.Equal([0, 1], searcher.Search(new MatchAllDocsQuery(), 10, SortField.Numeric("price", descending: true)).ScoreDocs.Select(static hit => hit.DocId));
    }

    [Fact(DisplayName = "Field usage: each usage builds only its own structure")]
    public void EachUsage_BuildsOnlyItsOwnStructure()
    {
        var schema = new IndexSchema();
        schema.Add(new FieldMapping("tag", FieldType.String) { Usage = FieldUsage.Sort });
        schema.Add(new FieldMapping("colour", FieldType.String) { Usage = FieldUsage.Facet });
        schema.Add(new FieldMapping("price", FieldType.Numeric) { Usage = FieldUsage.Facet });
        string path = Write(nameof(EachUsage_BuildsOnlyItsOwnStructure), schema);

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var reader = Assert.Single(searcher.GetSegmentReaders());
        Assert.True(reader.HasSortedDocValues("tag"));
        Assert.False(reader.HasSortedSetDocValues("tag"));
        Assert.False(reader.HasSortedDocValues("colour"));
        Assert.True(reader.HasSortedSetDocValues("colour"));
        Assert.True(reader.HasNumericDocValues("price"));
        Assert.Equal(FieldUsage.Sort, reader.Info.FieldUsages!["tag"]);
        Assert.Equal(FieldUsage.Facet, reader.Info.FieldUsages["colour"]);
    }

    [Fact(DisplayName = "Field usage: an index sort field is sortable without a declaration")]
    public void IndexSortField_IsSortableWithoutDeclaration()
    {
        string path = Write(nameof(IndexSortField_IsSortableWithoutDeclaration), schema: null,
            indexSort: new IndexSort(SortField.Numeric("price")));

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var reader = Assert.Single(searcher.GetSegmentReaders());
        Assert.Equal(FieldUsage.Sort, reader.Info.FieldUsages!["price"]);
        TopDocs sorted = searcher.Search(new MatchAllDocsQuery(), 10, SortField.Numeric("price", descending: true));
        Assert.Equal(["2", "3", "1"], StoredIds(searcher, sorted));
    }

    #endregion

    #region Enforcement

    [Fact(DisplayName = "Field usage: an index sort field keeps the schema's default usage")]
    public void IndexSortField_KeepsTheDefaultUsage()
    {
        string path = Write(nameof(IndexSortField_KeepsTheDefaultUsage), new IndexSchema { DefaultUsage = FieldUsage.Facet },
            indexSort: new IndexSort(new SortField(SortFieldType.String, "tag")));

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var reader = Assert.Single(searcher.GetSegmentReaders());
        Assert.Equal(FieldUsage.Sort | FieldUsage.Facet, reader.Info.FieldUsages!["tag"]);
        Assert.True(reader.HasSortedDocValues("tag"));
        Assert.True(reader.HasSortedSetDocValues("tag"));
    }

    [Fact(DisplayName = "Field usage: sort, facet, collapse and aggregate refuse undeclared fields")]
    public void UndeclaredFields_AreRefusedByEveryConsumer()
    {
        string path = Write(nameof(UndeclaredFields_AreRefusedByEveryConsumer), schema: null);
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var all = new MatchAllDocsQuery();

        var sort = Assert.Throws<FieldUsageException>(() => searcher.Search(all, 10, SortField.String("tag")));
        Assert.Equal("tag", sort.Field);
        Assert.Equal(FieldUsage.Sort, sort.RequiredUsage);
        Assert.Equal(FieldUsage.None, sort.WrittenUsage);
        Assert.Contains("IndexWriterConfig.Schema", sort.Message, StringComparison.Ordinal);

        var facet = Assert.Throws<FieldUsageException>(() => searcher.SearchWithFacets(all, 10, "tag"));
        Assert.Equal(FieldUsage.Facet, facet.RequiredUsage);
        Assert.Throws<FieldUsageException>(() => searcher.SearchWithCollapse(all, 10, new CollapseField("tag")));
        Assert.Throws<FieldUsageException>(() => searcher.SearchWithAggregations(all, 10,
            new AggregationRequest("prices", "price")));
    }

    [Fact(DisplayName = "Field usage: a field absent from every segment is not refused")]
    public void AbsentField_IsNotRefused()
    {
        string path = Write(nameof(AbsentField_IsNotRefused), schema: null);
        using var searcher = new IndexSearcher(new MMapDirectory(path));

        TopDocs sorted = searcher.Search(new MatchAllDocsQuery(), 10, SortField.String("missing"));
        Assert.Equal(3, sorted.TotalHits);
        var (_, facets) = searcher.SearchWithFacets(new MatchAllDocsQuery(), 10, "missing");
        Assert.All(facets, facet => Assert.Empty(facet.Buckets));
    }

    [Fact(DisplayName = "Field usage: declared fields sort, facet, collapse and aggregate")]
    public void DeclaredFields_ServeEveryConsumer()
    {
        var schema = new IndexSchema();
        schema.Add(new FieldMapping("tag", FieldType.String) { Usage = FieldUsage.Sort | FieldUsage.Facet });
        schema.Add(new FieldMapping("price", FieldType.Numeric) { Usage = FieldUsage.Sort });
        string path = Write(nameof(DeclaredFields_ServeEveryConsumer), schema);
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var all = new MatchAllDocsQuery();

        Assert.Equal(["1", "3", "2"], StoredIds(searcher, searcher.Search(all, 10, SortField.String("tag"))));
        var (_, facets) = searcher.SearchWithFacets(all, 10, "tag");
        Assert.Equal(3, Assert.Single(facets).Buckets.Count);
        Assert.Equal(3, searcher.SearchWithCollapse(all, 10, new CollapseField("tag")).ScoreDocs.Length);
        var (_, aggregations) = searcher.SearchWithAggregations(all, 10, new AggregationRequest("prices", "price"));
        Assert.Equal(3, Assert.Single(aggregations).Count);
    }

    #endregion

    #region Persistence

    [Fact(DisplayName = "Field usage: a writer reopened without a schema keeps the committed usages")]
    public void ReopenedWriter_KeepsCommittedUsages()
    {
        var schema = new IndexSchema();
        schema.Add(new FieldMapping("tag", FieldType.String) { Usage = FieldUsage.Sort });
        string path = Write(nameof(ReopenedWriter_KeepsCommittedUsages), schema);

        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig()))
        {
            writer.AddDocument(Document("4", "amber", 4));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(2, searcher.GetSegmentReaders().Count);
        Assert.All(searcher.GetSegmentReaders(),
            reader => Assert.Equal(FieldUsage.Sort, reader.Info.FieldUsages!["tag"]));
        Assert.Equal(["4", "1", "3", "2"],
            StoredIds(searcher, searcher.Search(new MatchAllDocsQuery(), 10, SortField.String("tag"))));
    }

    [Fact(DisplayName = "Field usage: a merge keeps only the usages every input segment had")]
    public void Merge_KeepsTheIntersectionOfInputUsages()
    {
        var sortable = new IndexSchema();
        sortable.Add(new FieldMapping("tag", FieldType.String) { Usage = FieldUsage.Sort | FieldUsage.Facet });
        string path = Write(nameof(Merge_KeepsTheIntersectionOfInputUsages), sortable);

        var facetOnly = new IndexSchema();
        facetOnly.Add(new FieldMapping("tag", FieldType.String) { Usage = FieldUsage.Facet });
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig { Schema = facetOnly }))
        {
            writer.AddDocument(Document("4", "amber", 4));
            writer.Commit();
            writer.ForceMerge(1);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var reader = Assert.Single(searcher.GetSegmentReaders());
        Assert.Equal(FieldUsage.Facet, reader.Info.FieldUsages!["tag"]);
        var (_, facets) = searcher.SearchWithFacets(new MatchAllDocsQuery(), 10, "tag");
        Assert.Equal(4, Assert.Single(facets).Buckets.Count);
        Assert.Throws<FieldUsageException>(() =>
            searcher.Search(new MatchAllDocsQuery(), 10, SortField.String("tag")));
    }

    [Fact(DisplayName = "Field usage: a merge keeps aggregations on numbers declared for sorting in one segment and facets in another")]
    public void Merge_KeepsBothUsagesOfANumber()
    {
        string path = NewDirectory(nameof(Merge_KeepsBothUsagesOfANumber));
        foreach (var (usage, id) in new[] { (FieldUsage.Sort, 1), (FieldUsage.Facet, 2) })
        {
            var schema = new IndexSchema();
            schema.Add(new FieldMapping("price", FieldType.Numeric) { Usage = usage });
            using var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig { Schema = schema });
            writer.AddDocument(Document($"{id}", "blue", id));
            writer.Commit();
            if (id == 2)
            {
                writer.ForceMerge(1);
                writer.Commit();
            }
        }

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Single(searcher.GetSegmentReaders());
        var (readers, docBases, total) = Segments(searcher);
        TopDocs hits = searcher.Search(new MatchAllDocsQuery(), 10);
        AggregationResult prices = Assert.Single(NumericAggregator.Aggregate(hits.ScoreDocs.AsSpan(), [new AggregationRequest("prices", "price")], readers, docBases, total));
        Assert.Equal((2, 3d), (prices.Count, prices.Sum));
        Assert.Equal(["2", "1"], StoredIds(searcher, searcher.Search(new MatchAllDocsQuery(), 10, SortField.Numeric("price", descending: true))));
    }

    [Fact(DisplayName = "Field usage: merging an imported segment without usage records keeps the limits of the others")]
    public void Merge_WithAnOlderSegment_KeepsTheLimits()
    {
        string source = Write("import-older-source", SortTagFacetColour());
        OldIndexFormat.RemoveFileRecords(source);
        string segment = Directory.GetFiles(source, "*.seg").Single();
        var json = JsonNode.Parse(File.ReadAllText(segment))!.AsObject();
        Assert.True(json.Remove(json.Select(static pair => pair.Key).Single(static key => key.Equals("FieldUsages", StringComparison.OrdinalIgnoreCase))));
        File.WriteAllText(segment, json.ToJsonString());

        string target = NewDirectory("import-older-target");
        var none = new IndexSchema();
        none.Add(new FieldMapping("tag", FieldType.String) { Usage = FieldUsage.None });
        using (var writer = new IndexWriter(new MMapDirectory(target), new IndexWriterConfig { Schema = none }))
        {
            writer.AddIndexes(new MMapDirectory(source));
            writer.AddDocument(Document("4", "zinc", 4));
            writer.Commit();
            writer.ForceMerge(1);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(new MMapDirectory(target));
        Assert.Single(searcher.GetSegmentReaders());
        Assert.Throws<FieldUsageException>(() => searcher.Search(new MatchAllDocsQuery(), 10, SortField.String("tag")));
    }

    #endregion

    #region Schema

    [Fact(DisplayName = "Field usage: a stored copy alone does not satisfy a required indexed field")]
    public void StoredCopyAlone_DoesNotSatisfyARequiredIndexedField()
    {
        var schema = new IndexSchema();
        schema.Add(new FieldMapping("id", FieldType.String) { IsRequired = true, IsStored = true });
        schema.Add(new FieldMapping("label", FieldType.String) { IsRequired = true, IsStored = true, IsIndexed = false });
        var document = new LeanDocument();
        document.Add(new StoredField("id", "123"));
        document.Add(new StoredField("label", "tea"));
        Assert.Contains("'id'", Assert.Throws<SchemaValidationException>(() => schema.Validate(document)).Message, StringComparison.Ordinal);

        document.Add(new StringField("id", "123"));
        schema.Validate(document);
    }

    [Fact(DisplayName = "Field usage: a stored display copy is accepted under a stored mapping")]
    public void StoredDisplayCopy_IsAcceptedUnderStoredMapping()
    {
        var schema = new IndexSchema { StrictMode = true };
        schema.Add(new FieldMapping("id", FieldType.String) { IsStored = true });
        schema.Add(new FieldMapping("title", FieldType.Text) { IsStored = true });
        string dir = Path.Combine(_root, nameof(StoredDisplayCopy_IsAcceptedUnderStoredMapping));
        Directory.CreateDirectory(dir);

        using var writer = new IndexWriter(new MMapDirectory(dir), new IndexWriterConfig { Schema = schema });
        var document = new LeanDocument();
        document.Add(new StringField("id", "1"));
        document.Add(new TextField("title", "Alpha", stored: false));
        document.Add(new StoredField("title", "Alpha (display)"));
        writer.AddDocument(document);
        writer.Commit();
    }

    [Fact(DisplayName = "Field usage: unknown usage bits are rejected")]
    public void UnknownUsageBits_AreRejected()
        => Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FieldMapping("tag", FieldType.String) { Usage = (FieldUsage)8 });

    #endregion

    #region Import

    [Fact(DisplayName = "Field usage: appending after an import in the same writer builds the imported usages")]
    public void Import_ThenAppendInSameWriter_BuildsImportedUsages()
    {
        string source = Write("import-same-source", SortTagFacetColour());
        string target = NewDirectory("import-same-target");

        using (var writer = new IndexWriter(new MMapDirectory(target), new IndexWriterConfig()))
        {
            writer.AddIndexes(new MMapDirectory(source));
            writer.AddDocument(Document("4", "amber", 4));
            writer.Commit();
        }

        AssertSortsAndFacets(target, segments: 2);

        using (var writer = new IndexWriter(new MMapDirectory(target), new IndexWriterConfig()))
        {
            writer.ForceMerge(1);
            writer.Commit();
        }

        AssertSortsAndFacets(target, segments: 1);
    }

    [Fact(DisplayName = "Field usage: a writer reopened without a schema after an import builds the imported usages")]
    public void Import_ThenReopenWithoutSchema_BuildsImportedUsages()
    {
        string source = Write("import-reopen-source", SortTagFacetColour());
        string target = NewDirectory("import-reopen-target");

        using (var writer = new IndexWriter(new MMapDirectory(target), new IndexWriterConfig()))
        {
            writer.AddIndexes(new MMapDirectory(source));
            writer.Commit();
        }

        using (var writer = new IndexWriter(new MMapDirectory(target), new IndexWriterConfig()))
        {
            writer.AddDocument(Document("4", "amber", 4));
            writer.Commit();
        }

        AssertSortsAndFacets(target, segments: 2);
    }

    [Fact(DisplayName = "Field usage: the destination schema takes precedence over imported usages")]
    public void Import_DestinationSchema_TakesPrecedence()
    {
        string source = Write("import-precedence-source", SortTagFacetColour());
        string target = NewDirectory("import-precedence-target");
        var explicitNone = new IndexSchema();
        explicitNone.Add(new FieldMapping("tag", FieldType.String) { Usage = FieldUsage.None });

        using (var writer = new IndexWriter(new MMapDirectory(target), new IndexWriterConfig { Schema = explicitNone }))
        {
            writer.AddIndexes(new MMapDirectory(source));
            writer.AddDocument(Document("4", "amber", 4));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(new MMapDirectory(target));
        Assert.Contains(searcher.GetSegmentReaders(), reader => reader.Info.FieldUsages!["tag"] == FieldUsage.None);
        Assert.Contains(searcher.GetSegmentReaders(), reader => reader.Info.FieldUsages!["colour"] == FieldUsage.Facet
            && reader.Info.DocCount == 1);
        Assert.Throws<FieldUsageException>(() =>
            searcher.Search(new MatchAllDocsQuery(), 10, SortField.String("tag")));
    }

    #endregion

    #region Post-hoc aggregation

    [Theory(DisplayName = "Field usage: post-hoc aggregation refuses an undeclared multi-valued field")]
    [InlineData(false)]
    [InlineData(true)]
    public void PostHocAggregation_RefusesUndeclaredMultiValuedField(bool int64)
    {
        string path = WriteMultiValued($"posthoc-refuse-{int64}", int64, declared: false);
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var (readers, docBases, total) = Segments(searcher);
        TopDocs hits = searcher.Search(new MatchAllDocsQuery(), 10);
        int[] docIds = hits.ScoreDocs.Select(static hit => hit.DocId).ToArray();
        AggregationRequest[] requests = [new AggregationRequest("prices", "price")];

        var fromIds = Assert.Throws<FieldUsageException>(() =>
            NumericAggregator.Aggregate(docIds.AsSpan(), requests, readers, docBases, total));
        Assert.Equal("price", fromIds.Field);
        Assert.Throws<FieldUsageException>(() =>
            NumericAggregator.Aggregate(hits.ScoreDocs.AsSpan(), requests, readers, docBases, total));
    }

    [Theory(DisplayName = "Field usage: post-hoc aggregation keeps every value of a declared field")]
    [InlineData(false)]
    [InlineData(true)]
    public void PostHocAggregation_KeepsEveryValueOfDeclaredField(bool int64)
    {
        string path = WriteMultiValued($"posthoc-declared-{int64}", int64, declared: true);
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var (readers, docBases, total) = Segments(searcher);
        TopDocs hits = searcher.Search(new MatchAllDocsQuery(), 10);
        int[] docIds = hits.ScoreDocs.Select(static hit => hit.DocId).ToArray();
        AggregationRequest[] requests = [new AggregationRequest("prices", "price")];

        var fromIds = Assert.Single(NumericAggregator.Aggregate(docIds.AsSpan(), requests, readers, docBases, total));
        var fromHits = Assert.Single(NumericAggregator.Aggregate(hits.ScoreDocs.AsSpan(), requests, readers, docBases, total));
        var (_, streaming) = searcher.SearchWithAggregations(new MatchAllDocsQuery(), 10, requests[0]);
        var streamed = Assert.Single(streaming);

        Assert.Equal(2, fromIds.Count);
        Assert.Equal(30d, fromIds.Sum);
        Assert.Equal(fromIds.Count, fromHits.Count);
        Assert.Equal(fromIds.Sum, fromHits.Sum);
        Assert.Equal(streamed.Count, fromIds.Count);
        Assert.Equal(streamed.Sum, fromIds.Sum);
    }

    [Fact(DisplayName = "Field usage: post-hoc aggregation refuses a field undeclared in any segment")]
    public void PostHocAggregation_RefusesMixedSegments()
    {
        var declared = new IndexSchema();
        declared.Add(new FieldMapping("price", FieldType.Numeric) { Usage = FieldUsage.Sort });
        string path = Write("posthoc-mixed", declared);
        var explicitNone = new IndexSchema();
        explicitNone.Add(new FieldMapping("price", FieldType.Numeric) { Usage = FieldUsage.None });
        using (var writer = new IndexWriter(new MMapDirectory(path), new IndexWriterConfig { Schema = explicitNone }))
        {
            writer.AddDocument(Document("4", "amber", 4));
            writer.Commit();
        }

        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var (readers, docBases, total) = Segments(searcher);
        Assert.Equal(2, readers.Count);
        int[] docIds = Enumerable.Range(0, total).ToArray();
        Assert.Throws<FieldUsageException>(() => NumericAggregator.Aggregate(docIds.AsSpan(),
            [new AggregationRequest("prices", "price")], readers, docBases, total));
    }

    [Fact(DisplayName = "Field usage: post-hoc aggregation of an absent field is not refused")]
    public void PostHocAggregation_AbsentField_IsNotRefused()
    {
        string path = Write("posthoc-absent", schema: null);
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        var (readers, docBases, total) = Segments(searcher);
        int[] docIds = Enumerable.Range(0, total).ToArray();

        var result = Assert.Single(NumericAggregator.Aggregate(docIds.AsSpan(),
            [new AggregationRequest("missing", "missing")], readers, docBases, total));
        Assert.Equal(0, result.Count);
    }

    #endregion

    #region Metadata validation

    [Fact(DisplayName = "Field usage: segment metadata missing an indexed field's usage is rejected")]
    public void SegmentMetadata_MissingIndexedUsage_IsRejected()
    {
        string segment = WriteAndEditSegment("metadata-missing", usages => usages.Remove("tag"));
        Assert.Throws<InvalidDataException>(() => SegmentInfo.ReadFrom(segment));
    }

    [Fact(DisplayName = "Field usage: segment metadata with an empty field name or unknown usage bits is rejected")]
    public void SegmentMetadata_InvalidNameOrBits_IsRejected()
    {
        string emptyName = WriteAndEditSegment("metadata-empty-name", usages => usages[""] = 0);
        Assert.Throws<InvalidDataException>(() => SegmentInfo.ReadFrom(emptyName));

        string unknownBits = WriteAndEditSegment("metadata-unknown-bits", usages => usages["tag"] = 8);
        Assert.Throws<InvalidDataException>(() => SegmentInfo.ReadFrom(unknownBits));
    }

    [Fact(DisplayName = "Field usage: legacy segments without usages and stored-only entries are accepted")]
    public void SegmentMetadata_LegacyAndStoredOnlyEntries_AreAccepted()
    {
        string current = Write("metadata-stored-only", schema: null);
        var info = SegmentInfo.ReadFrom(Directory.GetFiles(current, "*.seg").Single());
        Assert.DoesNotContain("note", info.FieldNames);
        Assert.Equal(FieldUsage.None, info.FieldUsages!["note"]);

        string legacy = WriteAndEditSegment("metadata-legacy", usages => usages.Clear(), removeMap: true);
        Assert.Null(SegmentInfo.ReadFrom(legacy).FieldUsages);
        using var searcher = new IndexSearcher(new MMapDirectory(Path.GetDirectoryName(legacy)!));
        Assert.Equal(3, searcher.Search(new MatchAllDocsQuery(), 10, SortField.String("tag")).TotalHits);
    }

    #endregion

    #region Helpers

    private string Write(string name, IndexSchema? schema, IndexSort? indexSort = null)
    {
        string dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        var config = new IndexWriterConfig { IndexSort = indexSort };
        if (schema is not null)
            config.Schema = schema;
        using var writer = new IndexWriter(new MMapDirectory(dir), config);
        writer.AddDocument(Document("1", "blue", 1));
        writer.AddDocument(Document("2", "red", 3));
        writer.AddDocument(Document("3", "green", 2));
        writer.Commit();
        return dir;
    }

    private static LeanDocument Document(string id, string tag, double price)
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", id));
        document.Add(new StringField("tag", tag, stored: false));
        document.Add(new StringField("colour", tag, stored: false));
        document.Add(new NumericField("price", price, stored: false));
        document.Add(new StoredField("note", $"note-{id}"));
        return document;
    }

    private string NewDirectory(string name)
    {
        string dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static IndexSchema SortTagFacetColour()
    {
        var schema = new IndexSchema();
        schema.Add(new FieldMapping("tag", FieldType.String) { Usage = FieldUsage.Sort });
        schema.Add(new FieldMapping("colour", FieldType.String) { Usage = FieldUsage.Facet });
        return schema;
    }

    private static void AssertSortsAndFacets(string path, int segments)
    {
        using var searcher = new IndexSearcher(new MMapDirectory(path));
        Assert.Equal(segments, searcher.GetSegmentReaders().Count);
        Assert.All(searcher.GetSegmentReaders(), reader =>
        {
            Assert.Equal(FieldUsage.Sort, reader.Info.FieldUsages!["tag"]);
            Assert.Equal(FieldUsage.Facet, reader.Info.FieldUsages["colour"]);
        });
        Assert.Equal(["4", "1", "3", "2"],
            StoredIds(searcher, searcher.Search(new MatchAllDocsQuery(), 10, SortField.String("tag"))));
        var (_, facets) = searcher.SearchWithFacets(new MatchAllDocsQuery(), 10, "colour");
        Assert.Equal(4, Assert.Single(facets).Buckets.Count);
    }

    private string WriteMultiValued(string name, bool int64, bool declared)
    {
        string dir = NewDirectory(name);
        var config = new IndexWriterConfig();
        if (declared)
        {
            var schema = new IndexSchema();
            schema.Add(new FieldMapping("price", int64 ? FieldType.Int64 : FieldType.Numeric) { Usage = FieldUsage.Facet });
            config.Schema = schema;
        }

        using var writer = new IndexWriter(new MMapDirectory(dir), config);
        var document = new LeanDocument();
        document.Add(new StringField("id", "1"));
        if (int64)
        {
            document.Add(new Int64Field("price", 10));
            document.Add(new Int64Field("price", 20));
        }
        else
        {
            document.Add(new NumericField("price", 10, stored: false));
            document.Add(new NumericField("price", 20, stored: false));
        }

        writer.AddDocument(document);
        writer.Commit();
        return dir;
    }

    private static (IReadOnlyList<SegmentReader> Readers, int[] DocBases, int Total) Segments(IndexSearcher searcher)
    {
        var readers = searcher.GetSegmentReaders();
        int[] docBases = readers.Select(static reader => reader.DocBase).ToArray();
        return (readers, docBases, docBases[^1] + readers[^1].MaxDoc);
    }

    private string WriteAndEditSegment(string name, Action<JsonObject> edit, bool removeMap = false)
    {
        string path = Write(name, schema: null);
        OldIndexFormat.RemoveFileRecords(path);
        string segment = Directory.GetFiles(path, "*.seg").Single();
        var json = JsonNode.Parse(File.ReadAllText(segment))!.AsObject();
        string key = json.Select(static pair => pair.Key)
            .Single(static key => key.Equals("FieldUsages", StringComparison.OrdinalIgnoreCase));
        if (removeMap)
            json.Remove(key);
        else
            edit(json[key]!.AsObject());
        File.WriteAllText(segment, json.ToJsonString());
        return segment;
    }

    private static string[] StoredIds(IndexSearcher searcher, TopDocs results)
        => results.ScoreDocs.Select(hit => searcher.GetStoredFields(hit.DocId)["id"][0]).ToArray();

    #endregion
}
