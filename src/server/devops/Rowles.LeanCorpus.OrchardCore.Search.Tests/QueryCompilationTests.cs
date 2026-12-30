using OrchardCore.Indexing;
using Microsoft.Extensions.Logging.Abstractions;
using OrchardQuery = global::OrchardCore.Queries.Query;
using OrchardQueryResults = global::OrchardCore.Queries.IQueryResults;
using Rowles.LeanCorpus.OrchardCore.Search.Indexing;
using Rowles.LeanCorpus.OrchardCore.Search.Models;
using Rowles.LeanCorpus.OrchardCore.Search.Queries;
using Rowles.LeanCorpus.OrchardCore.Search.Search;
using Rowles.LeanCorpus.OrchardCore.Search.Storage;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Queries;

namespace Rowles.LeanCorpus.OrchardCore.Search.Tests;

[Trait("Area", "Orchard")]
public sealed class QueryCompilationTests
{
    [Fact]
    public async Task StoredQueryPropagatesMalformedJsonBeforeOpeningAnIndex()
    {
        await using var fixture = new ProviderFixture();
        var source = new LeanCorpusQuerySource(fixture.Names, fixture.Paths, fixture.Handles, fixture.Schemas,
            _compiler, NullLogger<LeanCorpusQuerySource>.Instance);
        var query = new OrchardQuery { Source = source.Name, Schema = "{" };
        await Assert.ThrowsAnyAsync<System.Text.Json.JsonException>(() => source.ExecuteQueryAsync(query, new Dictionary<string, object>()));
        Assert.Empty(fixture.Handles.GetDiagnostics().RuntimeIds);
    }

    [Fact]
    public void SearchRejectsUnindexedTextAndVectorsWithoutEstablishedDimensions()
    {
        var schema = QuerySchema();
        schema.Fields["Title"] = schema.Fields["Title"] with { Indexed = false };
        schema.Fields["Embedding"] = schema.Fields["Embedding"] with { Dimensions = null };
        var metadata = new LeanCorpusIndexMetadata { SearchFields = ["Title"] };
        Assert.Throws<InvalidDataException>(() => new LeanCorpusSearchCompiler().Compile("garden", metadata, schema));
        Assert.Throws<InvalidDataException>(() => _compiler.Compile(
            """{"index":"Search","query":{"type":"vectorKnn","field":"Embedding","value":[1,0,0]}}""", schema));
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("{}")]
    [InlineData("""{"index":false}""")]
    [InlineData("""{"index":" "}""")]
    public async Task InvalidStoredQueryFailsBeforeOpeningAnyIndex(string schema)
    {
        await using var fixture = new ProviderFixture();
        var source = new LeanCorpusQuerySource(fixture.Names, fixture.Paths, fixture.Handles, fixture.Schemas,
            _compiler, NullLogger<LeanCorpusQuerySource>.Instance);
        var query = new OrchardQuery { Source = source.Name, Schema = schema };
        await Assert.ThrowsAsync<InvalidDataException>(() => source.ExecuteQueryAsync(query, new Dictionary<string, object>()));
        Assert.Empty(fixture.Handles.GetDiagnostics().RuntimeIds);
    }

    private readonly LeanCorpusDocumentMapper _mapper = new(Microsoft.Extensions.Logging.Abstractions.NullLogger<LeanCorpusDocumentMapper>.Instance);
    private readonly LeanCorpusQueryCompiler _compiler = new();

    private const string Exists = """{"type":"exists","field":"Title"}""";

    private LeanCorpusSchemaManifest QuerySchema()
    {
        var document = new DocumentIndex("sample");
        document.Set("Title", "green garden", DocumentIndexOptions.None);
        document.Set("Sequence", 17, DocumentIndexOptions.None);
        document.Entries.Add(new DocumentIndex.DocumentIndexEntry("Embedding", new[] { 1f, 0f, 0f },
            DocumentIndex.Types.Vector, DocumentIndexOptions.None) { Dimensions = 3 });
        document.Entries.Add(new DocumentIndex.DocumentIndexEntry("Location",
            new DocumentIndex.GeoPoint { Latitude = 51.5m, Longitude = -0.1m },
            DocumentIndex.Types.GeoPoint, DocumentIndexOptions.None));
        return _mapper.Map([document], new LeanCorpusSchemaManifest()).Manifest;
    }

    [Theory]
    [Trait("Category", "Regression")]
    [InlineData("Sequence", "lt", "minimum")]
    [InlineData("Sequence", "gt", "maximum")]
    [InlineData("Rating", "lt", "minimum")]
    [InlineData("Rating", "gt", "maximum")]
    public async Task OpenEndedRangesIncludeTheUnboundedExtreme(string field, string bound, string expected)
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        var minimum = new DocumentIndex("minimum");
        minimum.Entries.Add(new DocumentIndex.DocumentIndexEntry("Sequence", long.MinValue, DocumentIndex.Types.Integer, DocumentIndexOptions.None));
        minimum.Set("Rating", double.MinValue, DocumentIndexOptions.None);
        var maximum = new DocumentIndex("maximum");
        maximum.Entries.Add(new DocumentIndex.DocumentIndexEntry("Sequence", long.MaxValue, DocumentIndex.Types.Integer, DocumentIndexOptions.None));
        maximum.Set("Rating", double.MaxValue, DocumentIndexOptions.None);
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [minimum, maximum]));

        var schema = await fixture.Schemas.ReadAsync(fixture.Paths.Resolve(fixture.Profile.IndexFullName).SchemaPath,
            TestContext.Current.CancellationToken);
        string json = $$$"""{"index":"Search","query":{"type":"range","field":"{{{field}}}","{{{bound}}}":0}}""";
        var compiled = _compiler.Compile(json, schema).Compiled;
        Assert.Equal([expected], await fixture.SearchCompiledAsync(compiled, 10));
    }

    [Fact]
    public async Task TypedTermsAndOpenEndedRangesMatchOnlyTheExpectedDocuments()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        static DocumentIndex Item(string id, int number, string category)
        {
            var item = new DocumentIndex(id);
            item.Set("Sequence", number, DocumentIndexOptions.None);
            item.Set("Rating", number + 0.25d, DocumentIndexOptions.None);
            item.Set("Published", new DateTimeOffset(2026, 1, number, 0, 0, 0, TimeSpan.Zero), DocumentIndexOptions.None);
            item.Set("Category", category, DocumentIndexOptions.Keyword);
            item.Set("Active", number == 1, DocumentIndexOptions.None);
            return item;
        }

        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile,
            [Item("first", 1, "alpha"), Item("second", 2, "beta")]));
        var schema = await fixture.Schemas.ReadAsync(fixture.Paths.Resolve(fixture.Profile.IndexFullName).SchemaPath,
            TestContext.Current.CancellationToken);
        async Task Check(string clause, string expected)
        {
            string json = """{"index":"Search","query":""" + clause + "}";
            var compiled = _compiler.Compile(json, schema).Compiled;
            Assert.Equal([expected], await fixture.SearchCompiledAsync(compiled, 10));
        }

        await Check("""{"type":"term","field":"Sequence","value":2}""", "second");
        await Check("""{"type":"term","field":"Rating","value":1.25}""", "first");
        await Check("""{"type":"term","field":"Published","value":"2026-01-02T02:00:00+02:00"}""", "second");
        await Check("""{"type":"term","field":"Active","value":false}""", "second");
        await Check("""{"type":"term","field":"Active","value":true}""", "first");
        await Check("""{"type":"range","field":"Sequence","lt":2}""", "first");
        await Check("""{"type":"range","field":"Sequence","gt":1}""", "second");
        await Check("""{"type":"range","field":"Rating","lte":1.25}""", "first");
        await Check("""{"type":"range","field":"Rating","gt":1.25}""", "second");
        await Check("""{"type":"range","field":"Published","lt":"2026-01-02T00:00:00Z"}""", "first");
        await Check("""{"type":"range","field":"Published","gte":"2026-01-02T00:00:00Z"}""", "second");
        await Check("""{"type":"range","field":"Category","gte":"alpha","lt":"beta"}""", "first");
        await Check("""{"type":"range","field":"Active","gt":false}""", "first");
    }

    [Fact]
    public void NativeQueriesRejectOverlongIndexNamesAndUnindexedFields()
    {
        var schema = QuerySchema();
        string Request(int length) => "{\"index\":\"" + new string('x', length) + "\",\"query\":" + Exists + "}";
        Assert.Equal(256, _compiler.Compile(Request(256), schema).Request.Index.Length);
        Assert.Throws<InvalidDataException>(() => _compiler.Compile(Request(257), schema));
        schema.Fields["Title"] = schema.Fields["Title"] with { Indexed = false };
        var failure = Assert.Throws<InvalidDataException>(() => _compiler.Compile(Request(256), schema));
        Assert.Contains("not indexed", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void GenericSearchBoundsDistinctTokensAndRejectsUnsuitableFields()
    {
        var compiler = new LeanCorpusSearchCompiler();
        var schema = QuerySchema();
        var metadata = new LeanCorpusIndexMetadata();
        Assert.Null(compiler.Compile("green", metadata, new LeanCorpusSchemaManifest()));
        Assert.Null(compiler.Compile("   ", metadata, schema));
        Assert.Throws<ArgumentException>(() => compiler.Compile(new string('x', 4097), metadata, schema));
        string terms = string.Join(' ', Enumerable.Range(0, 64).Select(i => $"word{i}"));
        var all = Assert.IsType<BooleanQuery>(compiler.Compile(terms + " word0", metadata, schema));
        Assert.Equal(64, all.Clauses.Count);
        Assert.Throws<ArgumentException>(() => compiler.Compile(terms + " extra", metadata, schema));
        metadata.SearchFields = ["Missing"];
        Assert.Throws<InvalidDataException>(() => compiler.Compile("green", metadata, schema));
        metadata.SearchFields = ["Sequence"];
        Assert.Throws<InvalidDataException>(() => compiler.Compile("green", metadata, schema));
        metadata.SearchFields = ["Title"];
        metadata.DefaultAnalyser = "invalid";
        Assert.Throws<InvalidDataException>(() => compiler.Compile("green", metadata, schema));
        metadata.DefaultAnalyser = "keyword";
        Assert.Single(Assert.IsType<BooleanQuery>(compiler.Compile("green garden", metadata, schema)).Clauses);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{"index":1}""")]
    [InlineData("""{"index":" "}""")]
    public async Task StoredQueriesRequireAnIndexBeforeOpeningStorage(string json)
    {
        await using var fixture = new ProviderFixture();
        var source = new LeanCorpusQuerySource(fixture.Names, fixture.Paths, fixture.Handles, fixture.Schemas,
            _compiler, NullLogger<LeanCorpusQuerySource>.Instance);
        var query = new OrchardQuery { Source = "LeanCorpus", Schema = json };
        await Assert.ThrowsAsync<InvalidDataException>(() => source.ExecuteQueryAsync(query, new Dictionary<string, object>()));
        Assert.Empty(fixture.Handles.GetDiagnostics().RuntimeIds);
    }

    [Fact]
    public void NativeQueryLimitsAcceptTheBoundaryAndRejectTheNextValue()
    {
        var schema = QuerySchema();
        string Request(string clause) => $$"""{"index":"Search","query":{{clause}},"skip":1000000,"take":100}""";
        string Children(int count) => Request("""{"type":"or","queries":[""" + string.Join(',', Enumerable.Repeat(Exists, count)) + "]}");
        string json = Children(32).PadRight(16384);
        var result = _compiler.Compile(json, schema);
        Assert.Equal(1000000, result.Request.Skip);
        Assert.Equal(100, result.Request.Take);
        var boolean = Assert.IsType<BooleanQuery>(result.Compiled);
        Assert.Equal(32, boolean.Clauses.Count);
        Assert.All(boolean.Clauses, clause => Assert.Equal(Occur.Should, clause.Occur));
        Assert.Throws<InvalidDataException>(() => _compiler.Compile(json + " ", schema));
        Assert.Throws<InvalidDataException>(() => _compiler.Compile(Children(33), schema));

        string nested = Exists;
        for (int i = 0; i < 14; i++)
            nested = """{"type":"not","query":""" + nested + "}";
        var negated = Assert.IsType<BooleanQuery>(_compiler.Compile(Request(nested), schema).Compiled);
        Assert.Equal(Occur.MustNot, negated.Clauses[1].Occur);
        string tooDeep = Request("""{"type":"not","query":""" + nested + "}");
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => _compiler.Compile(tooDeep, schema));
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => _compiler.Compile("{", schema));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""{"index":"Search"}""")]
    [InlineData("""{"index":"Search","query":null}""")]
    [InlineData("""{"index":"","query":{"type":"exists","field":"Title"}}""")]
    [InlineData("""{"index":"Search","skip":-1,"query":{"type":"exists","field":"Title"}}""")]
    [InlineData("""{"index":"Search","skip":1000001,"query":{"type":"exists","field":"Title"}}""")]
    [InlineData("""{"index":"Search","take":101,"query":{"type":"exists","field":"Title"}}""")]
    [InlineData("""{"index":"Search","take":-1,"query":{"type":"exists","field":"Title"}}""")]
    [InlineData("""{"index":"Search","take":1.5,"query":{"type":"exists","field":"Title"}}""")]
    public void InvalidNativeRequestsAreRejected(string json)
    {
        var schema = QuerySchema();
        Assert.Throws<InvalidDataException>(() => _compiler.Compile(json, schema));
    }

    [Theory]
    [InlineData("""{"type":"term","field":"Embedding","value":"invalid"}""")]
    [InlineData("""{"type":"range","field":"Location","gt":3}""")]
    [InlineData("""{"type":"vectorKnn","field":"Embedding","value":[true,0,1]}""")]
    [InlineData("""{"type":"geoDistance","field":"Location","latitude":0,"longitude":0,"radiusMetres":1e500}""")]
    [InlineData("""{"type":"term","field":"Title","value":"two words"}""")]
    [InlineData("""{"type":"term","field":"Title","value":[]}""")]
    [InlineData("""{"type":"term","field":"Title"}""")]
    [InlineData("""{"type":"range","field":"Sequence"}""")]
    [InlineData("""{"type":"exists","field":"__lc_private"}""")]
    [InlineData("""{"type":"and","queries":[]}""")]
    [InlineData("""{"type":"or","queries":true}""")]
    [InlineData("""{"type":"not"}""")]
    [InlineData("""{"type":"vectorKnn","field":"Title","value":[1,0,0]}""")]
    [InlineData("""{"type":"vectorKnn","field":"Embedding","value":"bad"}""")]
    [InlineData("""{"type":"vectorKnn","field":"Embedding","value":[1,0,1e500]}""")]
    [InlineData("""{"type":"vectorKnn","field":"Embedding","value":[1,0,0],"topK":0}""")]
    [InlineData("""{"type":"vectorKnn","field":"Embedding","value":[1,0,0],"topK":101}""")]
    [InlineData("""{"type":"geoDistance","field":"Location","latitude":91,"longitude":0,"radiusMetres":10}""")]
    [InlineData("""{"type":"geoDistance","field":"Location","latitude":0,"longitude":-181,"radiusMetres":10}""")]
    [InlineData("""{"type":"geoDistance","field":"Location","latitude":0,"longitude":0,"radiusMetres":0}""")]
    [InlineData("""{"type":"geoDistance","field":"Location","latitude":0,"longitude":0}""")]
    [InlineData("""false""")]
    [InlineData("""{"type":1}""")]
    [InlineData("""{"type":"unknown"}""")]
    [InlineData("""{"type":"term","field":"Title","value":"!!!"}""")]
    [InlineData("""{"type":"exists"}""")]
    [InlineData("""{"type":"exists","field":" "}""")]
    [InlineData("""{"type":"match","field":"Title","value":"!!!"}""")]
    [InlineData("""{"type":"and"}""")]
    [InlineData("""{"type":"vectorKnn","field":"Embedding"}""")]
    [InlineData("""{"type":"vectorKnn","field":"Embedding","value":[1,0,0],"topK":"1"}""")]
    [InlineData("""{"type":"vectorKnn","field":"Embedding","value":[1,0,0],"topK":1.5}""")]
    [InlineData("""{"type":"geoDistance","field":"Location","latitude":-91,"longitude":0,"radiusMetres":1}""")]
    [InlineData("""{"type":"geoDistance","field":"Location","latitude":0,"longitude":181,"radiusMetres":1}""")]
    [InlineData("""{"type":"geoDistance","field":"Location","latitude":false,"longitude":0,"radiusMetres":1}""")]
    public void InvalidNativeClausesAreRejected(string clause)
    {
        var schema = QuerySchema();
        string json = """{"index":"Search","query":""" + clause + "}";
        Assert.Throws<InvalidDataException>(() => _compiler.Compile(json, schema));
    }

    [Fact]
    public void GenericSearchRequiresEveryTokenAndAllowsEachTokenAcrossFields()
    {
        var document = new DocumentIndex("one");
        document.Set("Title", "green", DocumentIndexOptions.None);
        document.Set("Body", "field guide", DocumentIndexOptions.None);
        LeanCorpusSchemaManifest schema = _mapper.Map([document], new LeanCorpusSchemaManifest()).Manifest;

        Query compiled = new LeanCorpusSearchCompiler().Compile("green guide",
            new LeanCorpusIndexMetadata { SearchFields = ["Title", "Body"] }, schema)!;
        var groups = Assert.IsType<BooleanQuery>(compiled);
        Assert.Equal(2, groups.Clauses.Count);
        Assert.All(groups.Clauses, clause => Assert.Equal(Occur.Must, clause.Occur));
        Assert.All(groups.Clauses, clause =>
        {
            var acrossFields = Assert.IsType<BooleanQuery>(clause.Query);
            Assert.All(acrossFields.Clauses, fieldClause => Assert.Equal(Occur.Should, fieldClause.Occur));
            Assert.Equal(1, acrossFields.MinimumNumberShouldMatch);
        });
        Assert.Equal(["Body:green Title:green", "Body:guide Title:guide"], groups.Clauses.Select(static clause =>
            string.Join(' ', ((BooleanQuery)clause.Query).Clauses.Select(static field => (TermQuery)field.Query)
                .Select(static term => $"{term.Field}:{term.Term}"))));
    }

    [Fact]
    public void NativeQueryCompilerAcceptsBoundedOperatorsAndRejectsUnknownOnes()
    {
        var document = new DocumentIndex("one");
        document.Set("Title", "green field", DocumentIndexOptions.None);
        document.Set("Category", "garden", DocumentIndexOptions.Keyword);
        document.Set("Sequence", 17, DocumentIndexOptions.None);
        document.Set("PublishedUtc", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), DocumentIndexOptions.None);
        LeanCorpusSchemaManifest schema = _mapper.Map([document], new LeanCorpusSchemaManifest()).Manifest;

        var compiled = _compiler.Compile("""
            {"index":"Search","query":{"type":"and","queries":[
              {"type":"term","field":"Category","value":"garden"},
              {"type":"range","field":"Sequence","gte":10,"lte":20},
              {"type":"exists","field":"Title"},
              {"type":"isNull","field":"Title"}
            ]},"skip":2,"take":7}
            """, schema);

        Assert.Equal("Search", compiled.Request.Index);
        Assert.Equal(2, compiled.Request.Skip);
        Assert.Equal(7, compiled.Request.Take);
        var boolean = Assert.IsType<BooleanQuery>(compiled.Compiled);
        Assert.All(boolean.Clauses, static clause => Assert.Equal(Occur.Must, clause.Occur));
        Assert.Equal([typeof(TermQuery), typeof(Int64RangeQuery), typeof(BooleanQuery), typeof(TermQuery)],
            boolean.Clauses.Select(static clause => clause.Query.GetType()));

        Assert.Throws<InvalidDataException>(() => _compiler.Compile(
            "{\"index\":\"Search\",\"query\":{\"type\":\"wildcard\",\"field\":\"Title\",\"value\":\"g*\"}}", schema));
        Assert.Throws<InvalidDataException>(() => _compiler.Compile(
            "{\"index\":\"Search\",\"query\":{\"type\":\"range\",\"field\":\"Title\",\"gte\":\"a\"}}", schema));
    }

    [Fact]
    public void NativeQueryCompilerValidatesVectorDimensionsAndFieldExistence()
    {
        var document = new DocumentIndex("one");
        document.Entries.Add(new DocumentIndex.DocumentIndexEntry("Embedding", new[] { 1f, 0f, 0f },
            DocumentIndex.Types.Vector, DocumentIndexOptions.None) { Dimensions = 3 });
        LeanCorpusSchemaManifest schema = _mapper.Map([document], new LeanCorpusSchemaManifest()).Manifest;

        var vector = _compiler.Compile("""
            {"index":"Search","query":{"type":"vectorKnn","field":"Embedding","value":[0.9,0.1,0.0],"topK":3}}
            """, schema);
        Assert.IsType<VectorQuery>(vector.Compiled);
        var unknown = Assert.Throws<InvalidDataException>(() => _compiler.Compile(
            "{\"index\":\"Search\",\"query\":{\"type\":\"vectorKnn\",\"field\":\"Unknown\",\"value\":[1,0,0],\"topK\":3}}", schema));
        Assert.Contains("Unknown", unknown.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => _compiler.Compile(
            "{\"index\":\"Search\",\"query\":{\"type\":\"vectorKnn\",\"field\":\"Embedding\",\"value\":[1,0],\"topK\":3}}", schema));
        Assert.Throws<InvalidDataException>(() => _compiler.Compile(
            "{\"index\":\"Search\",\"query\":{\"type\":\"term\",\"field\":\"Unknown\",\"value\":\"x\"}}", schema));
    }

    [Fact]
    public async Task NativeGeoAndVectorQueriesUseRealLeanCorpusFields()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));

        var near = new DocumentIndex("geo-near");
        near.Set("Title", "near location", DocumentIndexOptions.None);
        near.Set("Sequence", 42, DocumentIndexOptions.None);
        near.Set("Rating", 4.75d, DocumentIndexOptions.None);
        near.Set("PublishedUtc", new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero), DocumentIndexOptions.None);
        near.Entries.Add(new DocumentIndex.DocumentIndexEntry("Location",
            new DocumentIndex.GeoPoint { Latitude = 51.5m, Longitude = -0.1m },
            DocumentIndex.Types.GeoPoint, DocumentIndexOptions.None));

        var far = new DocumentIndex("geo-far");
        far.Set("Title", "far location", DocumentIndexOptions.None);
        far.Set("Sequence", 5, DocumentIndexOptions.None);
        far.Set("Rating", 2.5d, DocumentIndexOptions.None);
        far.Set("PublishedUtc", new DateTimeOffset(2026, 1, 3, 3, 4, 5, TimeSpan.Zero), DocumentIndexOptions.None);
        far.Entries.Add(new DocumentIndex.DocumentIndexEntry("Location",
            new DocumentIndex.GeoPoint { Latitude = 40.7m, Longitude = -74m },
            DocumentIndex.Types.GeoPoint, DocumentIndexOptions.None));

        var closest = new DocumentIndex("vector-nearest");
        closest.Entries.Add(new DocumentIndex.DocumentIndexEntry("Embedding", new[] { 0.95f, 0.05f, 0f },
            DocumentIndex.Types.Vector, DocumentIndexOptions.None) { Dimensions = 3 });
        var distant = new DocumentIndex("vector-distant");
        distant.Entries.Add(new DocumentIndex.DocumentIndexEntry("Embedding", new[] { 0f, 1f, 0f },
            DocumentIndex.Types.Vector, DocumentIndexOptions.None) { Dimensions = 3 });

        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [near, far, closest, distant]));
        LeanCorpusSchemaManifest schema = await fixture.Schemas.ReadAsync(
            fixture.Paths.Resolve(fixture.Profile.IndexFullName).SchemaPath, TestContext.Current.CancellationToken);

        var geo = _compiler.Compile("""
            {"index":"Search","query":{"type":"geoDistance","field":"Location","latitude":51.5,"longitude":-0.1,"radiusMetres":1000}}
            """, schema);
        Assert.Equal(new[] { "geo-near" }, await fixture.SearchCompiledAsync(geo.Compiled, 10));

        var vector = _compiler.Compile("""
            {"index":"Search","query":{"type":"vectorKnn","field":"Embedding","value":[1,0,0],"topK":2}}
            """, schema);
        string[] vectorResults = await fixture.SearchCompiledAsync(vector.Compiled, 2);
        Assert.Equal("vector-nearest", vectorResults[0]);

        var integerRange = _compiler.Compile("""
            {"index":"Search","query":{"type":"range","field":"Sequence","gte":10,"lte":50}}
            """, schema);
        Assert.Equal(new[] { "geo-near" }, await fixture.SearchCompiledAsync(integerRange.Compiled, 10));

        var numberRange = _compiler.Compile("""
            {"index":"Search","query":{"type":"range","field":"Rating","gte":4,"lte":5}}
            """, schema);
        Assert.Equal(new[] { "geo-near" }, await fixture.SearchCompiledAsync(numberRange.Compiled, 10));

        var dateRange = _compiler.Compile("""
            {"index":"Search","query":{"type":"range","field":"PublishedUtc","gte":"2026-01-02T03:04:05Z","lte":"2026-01-02T03:04:05Z"}}
            """, schema);
        Assert.Equal(new[] { "geo-near" }, await fixture.SearchCompiledAsync(dateRange.Compiled, 10));
    }

    [Fact]
    public async Task MultiValueKeywordAndNullFieldsRemainQueryable()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));

        var article = new DocumentIndex("field-semantics");
        article.Entries.Add(new DocumentIndex.DocumentIndexEntry("Tags", new[] { "green", "garden" },
            DocumentIndex.Types.Text, DocumentIndexOptions.Keyword | DocumentIndexOptions.Store));
        article.Entries.Add(new DocumentIndex.DocumentIndexEntry("Optional", null,
            DocumentIndex.Types.Text, DocumentIndexOptions.Store));
        var filled = new DocumentIndex("filled");
        filled.Set("Tags", "meadow", DocumentIndexOptions.Keyword | DocumentIndexOptions.Store);
        filled.Set("Optional", "present", DocumentIndexOptions.Store);
        var without = new DocumentIndex("without");
        without.Set("Tags", "moor", DocumentIndexOptions.Keyword | DocumentIndexOptions.Store);
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [article, filled, without]));

        LeanCorpusSchemaManifest schema = await fixture.Schemas.ReadAsync(
            fixture.Paths.Resolve(fixture.Profile.IndexFullName).SchemaPath, TestContext.Current.CancellationToken);
        Assert.True(schema.Fields["Tags"].MultiValued);
        Assert.True(schema.Fields["Tags"].Keyword);

        var keyword = _compiler.Compile("""
            {"index":"Search","query":{"type":"term","field":"Tags","value":"garden"}}
            """, schema);
        var isNull = _compiler.Compile("""
            {"index":"Search","query":{"type":"isNull","field":"Optional"}}
            """, schema);
        var exists = _compiler.Compile("""
            {"index":"Search","query":{"type":"exists","field":"Optional"}}
            """, schema);

        Assert.Equal(new[] { "field-semantics" }, await fixture.SearchCompiledAsync(keyword.Compiled, 10));
        Assert.Equal(new[] { "field-semantics" }, await fixture.SearchCompiledAsync(isNull.Compiled, 10));
        Assert.Equal(["field-semantics", "filled"],
            (await fixture.SearchCompiledAsync(exists.Compiled, 10)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task NativeQuerySourceReturnsContentIdsAndStoredFields()
    {
        await using var fixture = new ProviderFixture();
        Assert.True(await fixture.Indexes.CreateAsync(fixture.Profile));
        var article = new DocumentIndex("query-source-item");
        article.Set("Title", "Stored query source result", DocumentIndexOptions.Store);
        article.Set("Category", "guides", DocumentIndexOptions.Keyword | DocumentIndexOptions.Store);
        Assert.True(await fixture.Documents.AddOrUpdateDocumentsAsync(fixture.Profile, [article]));

        var source = new LeanCorpusQuerySource(fixture.Names, fixture.Paths, GetHandles(fixture), fixture.Schemas,
            _compiler, NullLogger<LeanCorpusQuerySource>.Instance);
        var query = new OrchardQuery
        {
            Source = "LeanCorpus",
            Schema = """
                {"index":"Search","query":{"type":"term","field":"Category","value":"guides"}}
                """,
        };

        OrchardQueryResults results = await source.ExecuteQueryAsync(query, new Dictionary<string, object>());
        LeanCorpusQueryResultItem result = Assert.IsType<LeanCorpusQueryResultItem>(Assert.Single(results.Items));
        Assert.Equal("query-source-item", result.Id);
        Assert.Equal("Stored query source result", Assert.Single(result.Fields["Title"]));
        Assert.Equal("guides", Assert.Single(result.Fields["Category"]));

        query.Schema = """{"index":"Search","skip":1,"take":1,"query":{"type":"term","field":"Category","value":"guides"}}""";
        var next = await source.ExecuteQueryAsync(query, new Dictionary<string, object>());
        Assert.Empty(next.Items);

        query.Schema = """{"index":"Search","skip":1.5,"take":1.5,"query":{"type":"term","field":"Category","value":"guides"}}""";
        await Assert.ThrowsAsync<InvalidDataException>(() => source.ExecuteQueryAsync(query, new Dictionary<string, object>()));
    }

    private static LeanCorpusIndexHandleCache GetHandles(ProviderFixture fixture)
        => fixture.Handles;
}
