using System.Globalization;
using System.Text.Json;
using OrchardCore.Indexing;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.OrchardCore.Search.Indexing;
using Rowles.LeanCorpus.OrchardCore.Search.Storage;

namespace Rowles.LeanCorpus.OrchardCore.Search.Tests;

[Trait("Area", "Orchard")]
public sealed class MappingAndStorageTests
{
    [Fact]
    public void IncompatiblePersistedFieldSettingsCannotBeSilentlyReplaced()
    {
        var mapper = new LeanCorpusDocumentMapper(Microsoft.Extensions.Logging.Abstractions.NullLogger<LeanCorpusDocumentMapper>.Instance);
        var source = new DocumentIndex("one");
        source.Set("Title", "garden", DocumentIndexOptions.None);
        var schema = mapper.Map([source], new LeanCorpusSchemaManifest()).Manifest;
        var title = schema.Fields["Title"];
        foreach (var incompatible in new[]
        {
            title with { Name = "Body" },
            title with { Representation = "keyword" },
            title with { Indexed = false },
            title with { Stored = !title.Stored },
            title with { Keyword = true },
            title with { Analyser = "keyword" },
            title with { NullPolicy = "unknown" },
        })
        {
            schema.Fields["Title"] = incompatible;
            var error = Assert.Throws<InvalidDataException>(() => mapper.Map([source], schema));
            Assert.Contains("Title", error.Message, StringComparison.Ordinal);
            Assert.Same(incompatible, schema.Fields["Title"]);
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"version":2,"fields":{}}""")]
    [InlineData("""{"version":1,"fields":null}""")]
    [InlineData("""{"version":1,"fields":{},"other":1}""")]
    [InlineData("""{"version":1,"fields":{}""")]
    public async Task InvalidSchemaIsRejectedWithoutRewritingTheManifest(string json)
    {
        await using var fixture = new ProviderFixture();
        var path = fixture.Paths.Resolve(fixture.Profile.IndexFullName).SchemaPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(path, json, token);
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Schemas.ReadAsync(path, token));
        Assert.Equal(json, await File.ReadAllTextAsync(path, token));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"version":2,"lastTaskId":1}""")]
    [InlineData("""{"version":1,"lastTaskId":-1}""")]
    [InlineData("""{"version":1,"lastTask":7}""")]
    public async Task InvalidCursorCannotBeMistakenForAnEmptyIndex(string json)
    {
        await using var fixture = new ProviderFixture();
        var path = fixture.Paths.Resolve(fixture.Profile.IndexFullName).StatePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var token = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(path, json, token);
        await Assert.ThrowsAsync<InvalidDataException>(() => LeanCorpusIndexingStateStore.ReadLastTaskIdAsync(path, token));
        Assert.Equal(json, await File.ReadAllTextAsync(path, token));
    }

    [Fact]
    public void SafeKeysDisambiguateNamesWithIdenticalReadablePrefixes()
    {
        var prefix = new string('x', 48);
        Assert.StartsWith(prefix + "-", LeanCorpusIndexPathResolver.SafeKey(prefix + "a"), StringComparison.Ordinal);
        Assert.NotEqual(LeanCorpusIndexPathResolver.SafeKey(prefix + "a"), LeanCorpusIndexPathResolver.SafeKey(prefix + "b"));
        Assert.StartsWith("index-", LeanCorpusIndexPathResolver.SafeKey("東京"), StringComparison.Ordinal);
        Assert.NotEqual(LeanCorpusIndexPathResolver.SafeKey("東京"), LeanCorpusIndexPathResolver.SafeKey("大阪"));
    }

    [Theory]
    [InlineData(-91, 0)]
    [InlineData(91, 0)]
    [InlineData(0, -181)]
    [InlineData(0, 181)]
    public void OutOfBoundsCoordinatesAreRejected(int latitude, int longitude)
    {
        var source = new DocumentIndex("geo");
        source.Entries.Add(new DocumentIndex.DocumentIndexEntry("Location",
            new DocumentIndex.GeoPoint { Latitude = latitude, Longitude = longitude },
            DocumentIndex.Types.GeoPoint, DocumentIndexOptions.None));
        var mapper = new LeanCorpusDocumentMapper(Microsoft.Extensions.Logging.Abstractions.NullLogger<LeanCorpusDocumentMapper>.Instance);
        Assert.Throws<InvalidDataException>(() => mapper.Map([source], new LeanCorpusSchemaManifest()));
    }

    [Theory]
    [InlineData(-90, -180)]
    [InlineData(90, 180)]
    public void CoordinatesOnTheEdgeAreAccepted(int latitude, int longitude)
    {
        var source = new DocumentIndex("geo");
        source.Entries.Add(new DocumentIndex.DocumentIndexEntry("Location",
            new DocumentIndex.GeoPoint { Latitude = latitude, Longitude = longitude },
            DocumentIndex.Types.GeoPoint, DocumentIndexOptions.None));
        var mapper = new LeanCorpusDocumentMapper(Microsoft.Extensions.Logging.Abstractions.NullLogger<LeanCorpusDocumentMapper>.Instance);
        var point = Assert.IsType<GeoPointField>(Assert.Single(mapper.Map([source], new LeanCorpusSchemaManifest()).Documents).GetField("Location"));
        Assert.Equal((latitude, longitude), (point.Latitude, point.Longitude));
    }

    [Theory]
    [InlineData(DocumentIndex.Types.Integer, DocumentIndexOptions.None)]
    [InlineData(DocumentIndex.Types.Text, DocumentIndexOptions.Keyword)]
    [InlineData(DocumentIndex.Types.Text, DocumentIndexOptions.Store)]
    public void RepeatedFieldsMustAgreeOnTypeStorageAndAnalysis(DocumentIndex.Types type, DocumentIndexOptions options)
    {
        var mapper = new LeanCorpusDocumentMapper(Microsoft.Extensions.Logging.Abstractions.NullLogger<LeanCorpusDocumentMapper>.Instance);
        var source = new DocumentIndex("article");
        source.Set("Shared", "first", DocumentIndexOptions.None);
        source.Entries.Add(new DocumentIndex.DocumentIndexEntry("Shared", type == DocumentIndex.Types.Integer ? 2 : "second", type, options));
        var schema = new LeanCorpusSchemaManifest();
        var error = Assert.Throws<InvalidDataException>(() => mapper.Map([source], schema));
        Assert.Contains("Shared", error.Message, StringComparison.Ordinal);
        Assert.Empty(schema.Fields);
    }

    [Fact]
    public void MapperRejectsMissingIdentityAndInconsistentVectorDimensions()
    {
        var mapper = new LeanCorpusDocumentMapper(Microsoft.Extensions.Logging.Abstractions.NullLogger<LeanCorpusDocumentMapper>.Instance);
        var schema = new LeanCorpusSchemaManifest();
        Assert.Throws<ArgumentException>(() => new DocumentIndex(""));
        foreach (string id in new[] { " ", "\t" })
            Assert.Contains("without an ID", Assert.Throws<InvalidDataException>(() => mapper.Map([new DocumentIndex(id)], schema)).Message, StringComparison.Ordinal);
        var malformed = new DocumentIndex("article");
        malformed.Entries.Add(new DocumentIndex.DocumentIndexEntry("Vector", new[] { 1f, 2f },
            DocumentIndex.Types.Vector, DocumentIndexOptions.None) { Dimensions = 3 });
        Assert.Contains("inconsistent dimensions", Assert.Throws<InvalidDataException>(() => mapper.Map([malformed], schema)).Message, StringComparison.Ordinal);
        Assert.Empty(schema.Fields);
    }

    [Fact]
    public void MapperPreservesRenderedHtmlAndNormalisesDateTimesToUtcTicks()
    {
        var mapper = new LeanCorpusDocumentMapper(Microsoft.Extensions.Logging.Abstractions.NullLogger<LeanCorpusDocumentMapper>.Instance);
        var source = new DocumentIndex("one");
        var instant = new DateTime(2026, 1, 3, 12, 0, 0, DateTimeKind.Utc);
        source.Entries.Add(new DocumentIndex.DocumentIndexEntry("Body", new Microsoft.AspNetCore.Html.HtmlString("<b>green</b>"),
            DocumentIndex.Types.Text, DocumentIndexOptions.Store));
        source.Entries.Add(new DocumentIndex.DocumentIndexEntry("Utc", instant, DocumentIndex.Types.DateTime, DocumentIndexOptions.None));
        source.Entries.Add(new DocumentIndex.DocumentIndexEntry("Unspecified", DateTime.SpecifyKind(instant, DateTimeKind.Unspecified),
            DocumentIndex.Types.DateTime, DocumentIndexOptions.None));
        source.Entries.Add(new DocumentIndex.DocumentIndexEntry("Local", instant.ToLocalTime(), DocumentIndex.Types.DateTime, DocumentIndexOptions.None));
        source.Entries.Add(new DocumentIndex.DocumentIndexEntry("Offset", new DateTimeOffset(2026, 1, 3, 17, 30, 0, TimeSpan.FromHours(5.5)),
            DocumentIndex.Types.DateTime, DocumentIndexOptions.None));
        var document = Assert.Single(mapper.Map([source], new LeanCorpusSchemaManifest()).Documents);
        Assert.Equal("<b>green</b>", Assert.IsType<TextField>(document.GetField("Body")).Value);
        Assert.Equal(instant.Ticks, Assert.IsType<Int64Field>(document.GetField("Utc")).Value);
        Assert.Equal(instant.Ticks, Assert.IsType<Int64Field>(document.GetField("Unspecified")).Value);
        Assert.Equal(instant.Ticks, Assert.IsType<Int64Field>(document.GetField("Local")).Value);
        Assert.Equal(instant.Ticks, Assert.IsType<Int64Field>(document.GetField("Offset")).Value);
    }

    [Theory]
    [InlineData((DocumentIndex.Types)999, "unknown")]
    [InlineData(DocumentIndex.Types.Text, 42)]
    [InlineData(DocumentIndex.Types.GeoPoint, "invalid")]
    [InlineData(DocumentIndex.Types.DateTime, "invalid")]
    [InlineData(DocumentIndex.Types.Number, double.PositiveInfinity)]
    [InlineData(DocumentIndex.Types.Number, double.NaN)]
    public void InvalidFieldValuesLeaveTheOriginalManifestUntouched(DocumentIndex.Types type, object value)
    {
        var mapper = new LeanCorpusDocumentMapper(Microsoft.Extensions.Logging.Abstractions.NullLogger<LeanCorpusDocumentMapper>.Instance);
        var source = new DocumentIndex("one");
        source.Set("Title", "valid", DocumentIndexOptions.None);
        source.Entries.Add(new DocumentIndex.DocumentIndexEntry("Invalid", value, type, DocumentIndexOptions.None));
        var empty = new LeanCorpusSchemaManifest();
        Assert.Throws<InvalidDataException>(() => mapper.Map([source], empty));
        Assert.Empty(empty.Fields);

        // The first field alone would change what is known about it.
        var earlier = new DocumentIndex("earlier");
        earlier.Set("Title", "one", DocumentIndexOptions.None);
        var schema = mapper.Map([earlier], new LeanCorpusSchemaManifest()).Manifest;
        source.Entries.Insert(0, new DocumentIndex.DocumentIndexEntry("Title", "second value", DocumentIndex.Types.Text, DocumentIndexOptions.None));
        var before = schema.Fields.ToArray();
        Assert.False(schema.Fields["Title"].MultiValued);
        Assert.Throws<InvalidDataException>(() => mapper.Map([source], schema));
        Assert.Equal(before, schema.Fields.ToArray());
    }

    [Fact]
    public void FirstNonNullVectorEstablishesDimensionsForFutureBatches()
    {
        var mapper = new LeanCorpusDocumentMapper(Microsoft.Extensions.Logging.Abstractions.NullLogger<LeanCorpusDocumentMapper>.Instance);
        static DocumentIndex Vector(string id, float[]? value)
        {
            var source = new DocumentIndex(id);
            source.Entries.Add(new DocumentIndex.DocumentIndexEntry("Vector", value, DocumentIndex.Types.Vector,
                DocumentIndexOptions.None) { Dimensions = value?.Length ?? 0 });
            return source;
        }

        var empty = mapper.Map([Vector("one", null)], new LeanCorpusSchemaManifest()).Manifest;
        Assert.Null(empty.Fields["Vector"].Dimensions);
        var observed = mapper.Map([Vector("two", [1f, 0f])], empty).Manifest;
        Assert.Equal(2, observed.Fields["Vector"].Dimensions);
        var retained = mapper.Map([Vector("three", null)], observed).Manifest;
        Assert.Equal(2, retained.Fields["Vector"].Dimensions);
        Assert.Throws<InvalidDataException>(() => mapper.Map([Vector("four", [1f, 0f, 0f])], retained));
    }

    [Fact]
    public void PathResolverIsDeterministicTenantLocalAndRejectsPathTraversal()
    {
        string root = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("server-tests"), "orchard-path-test");
        var first = new LeanCorpusIndexPathResolver(root, "North/Tenant").Resolve("North/Tenant/Search/../../Lucene");
        var repeated = new LeanCorpusIndexPathResolver(root, "North/Tenant").Resolve("North/Tenant/Search/../../Lucene");
        var otherTenant = new LeanCorpusIndexPathResolver(root, "South").Resolve("North/Tenant/Search/../../Lucene");

        Assert.Equal(first.IndexDirectory, repeated.IndexDirectory);
        Assert.NotEqual(first.IndexDirectory, otherTenant.IndexDirectory);
        Assert.StartsWith(Path.GetFullPath(root), first.IndexDirectory, StringComparison.Ordinal);
        Assert.DoesNotContain("..", Path.GetRelativePath(root, first.IndexDirectory), StringComparison.Ordinal);
        Assert.NotEqual(first.SchemaPath, otherTenant.SchemaPath);
        Assert.NotEqual(first.StatePath, otherTenant.StatePath);
    }

    [Fact]
    public void MapperStoresReservedIdentityAndMapsFieldTypes()
    {
        var mapper = new LeanCorpusDocumentMapper(Microsoft.Extensions.Logging.Abstractions.NullLogger<LeanCorpusDocumentMapper>.Instance);
        var source = new DocumentIndex("article-1");
        source.Set("Title", "Crème brûlée 東京 🚀", DocumentIndexOptions.Store);
        source.Set("Category", "software", DocumentIndexOptions.Keyword | DocumentIndexOptions.Store);
        source.Set("Featured", true, DocumentIndexOptions.None);
        source.Set("Sequence", 42, DocumentIndexOptions.Store);
        source.Set("Rating", 4.75d, DocumentIndexOptions.None);
        source.Set("PublishedUtc", new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(2)), DocumentIndexOptions.None);
        source.Entries.Add(new DocumentIndex.DocumentIndexEntry("Optional", null, DocumentIndex.Types.Text, DocumentIndexOptions.None));
        source.Entries.Add(new DocumentIndex.DocumentIndexEntry("Location", new DocumentIndex.GeoPoint { Latitude = 51.5m, Longitude = -0.1m },
            DocumentIndex.Types.GeoPoint, DocumentIndexOptions.None));
        source.Entries.Add(new DocumentIndex.DocumentIndexEntry("Embedding", new[] { 0.1f, 0.2f, 0.3f },
            DocumentIndex.Types.Vector, DocumentIndexOptions.None) { Dimensions = 3 });

        LeanCorpusMappedBatch result = mapper.Map([source], new LeanCorpusSchemaManifest());
        var mapped = result.Documents.Single();

        Assert.Equal("article-1", Assert.IsType<StringField>(mapped.GetField(LeanCorpusDocumentMapper.DocumentIdField)).Value);
        Assert.Equal("article-1", Assert.IsType<StringField>(mapped.GetField(LeanCorpusDocumentMapper.ContentItemIdField)).Value);
        Assert.Equal("true", Assert.IsType<StringField>(mapped.GetField(
            LeanCorpusDocumentMapper.ContentItemVersionIdField + LeanCorpusDocumentMapper.NullSuffix)).Value);
        Assert.IsType<TextField>(mapped.GetField("Title"));
        Assert.IsType<StringField>(mapped.GetField("Category"));
        Assert.IsType<StringField>(mapped.GetField("Featured"));
        Assert.Equal(42, Assert.IsType<Int64Field>(mapped.GetField("Sequence")).Value);
        Assert.Equal(4.75d, Assert.IsType<NumericField>(mapped.GetField("Rating")).Value);
        long expectedTicks = new DateTimeOffset(2026, 1, 2, 1, 4, 5, TimeSpan.Zero).UtcDateTime.Ticks;
        Assert.Equal(expectedTicks, Assert.IsType<Int64Field>(mapped.GetField("PublishedUtc")).Value);
        Assert.Equal("true", Assert.IsType<StringField>(mapped.GetField("Optional.__lc_null")).Value);
        Assert.IsType<GeoPointField>(mapped.GetField("Location"));
        Assert.Equal(3, Assert.IsType<VectorField>(mapped.GetField("Embedding")).Value.Length);
        Assert.Equal("keyword", result.Manifest.Fields["Category"].Representation);
        Assert.Equal("standard", result.Manifest.Fields["Title"].Analyser);
        Assert.Equal(3, result.Manifest.Fields["Embedding"].Dimensions);

        var contentItem = new ContentItemDocumentIndex("content-item-1", "version-1");
        LeanCorpusMappedBatch contentItemBatch = mapper.Map([contentItem], new LeanCorpusSchemaManifest());
        var mappedContentItem = contentItemBatch.Documents.Single();
        Assert.Equal("content-item-1", Assert.IsType<StringField>(
            mappedContentItem.GetField(LeanCorpusDocumentMapper.ContentItemIdField)).Value);
        Assert.Equal("version-1", Assert.IsType<StringField>(
            mappedContentItem.GetField(LeanCorpusDocumentMapper.ContentItemVersionIdField)).Value);
    }

    [Fact]
    public void MapperRejectsReservedFieldsAndPersistedTypeConflicts()
    {
        var mapper = new LeanCorpusDocumentMapper(Microsoft.Extensions.Logging.Abstractions.NullLogger<LeanCorpusDocumentMapper>.Instance);
        var reserved = new DocumentIndex("reserved");
        reserved.Set("__lc_internal", "must not overwrite", DocumentIndexOptions.None);
        Assert.Throws<InvalidDataException>(() => mapper.Map([reserved], new LeanCorpusSchemaManifest()));

        var number = new DocumentIndex("number");
        number.Set("Price", 2.5d, DocumentIndexOptions.None);
        LeanCorpusSchemaManifest schema = mapper.Map([number], new LeanCorpusSchemaManifest()).Manifest;
        var text = new DocumentIndex("text");
        text.Set("Price", "two pounds", DocumentIndexOptions.None);
        Assert.Throws<InvalidDataException>(() => mapper.Map([text], schema));

        var collision = new DocumentIndex("null-marker-collision");
        collision.Set("Title.__lc_null", "reserved", DocumentIndexOptions.None);
        Assert.Throws<InvalidDataException>(() => mapper.Map([collision], new LeanCorpusSchemaManifest()));
    }

    [Fact]
    public void SchemaAllowsSingleToMultiValueExpansionAndKeepsItMultiValued()
    {
        var mapper = new LeanCorpusDocumentMapper(Microsoft.Extensions.Logging.Abstractions.NullLogger<LeanCorpusDocumentMapper>.Instance);
        var first = new DocumentIndex("first");
        first.Set("Tag", "one", DocumentIndexOptions.None);
        LeanCorpusSchemaManifest schema = mapper.Map([first], new LeanCorpusSchemaManifest()).Manifest;
        Assert.False(schema.Fields["Tag"].MultiValued);

        var second = new DocumentIndex("second");
        second.Entries.Add(new DocumentIndex.DocumentIndexEntry("Tag", "one", DocumentIndex.Types.Text, DocumentIndexOptions.None));
        second.Entries.Add(new DocumentIndex.DocumentIndexEntry("Tag", "two", DocumentIndex.Types.Text, DocumentIndexOptions.None));
        schema = mapper.Map([second], schema).Manifest;
        Assert.True(schema.Fields["Tag"].MultiValued);

        var third = new DocumentIndex("third");
        third.Set("Tag", "three", DocumentIndexOptions.None);
        Assert.True(mapper.Map([third], schema).Manifest.Fields["Tag"].MultiValued);
    }

    [Fact]
    public void MapperRecordsComplexFieldsAsUnsupportedAndRejectsInvalidGeoAndVectorValues()
    {
        var mapper = new LeanCorpusDocumentMapper(Microsoft.Extensions.Logging.Abstractions.NullLogger<LeanCorpusDocumentMapper>.Instance);
        var complex = new DocumentIndex("complex");
        complex.Entries.Add(new DocumentIndex.DocumentIndexEntry("Metadata", new object(),
            DocumentIndex.Types.Complex, DocumentIndexOptions.Store));
        LeanCorpusMappedBatch complexBatch = mapper.Map([complex], new LeanCorpusSchemaManifest());
        Assert.False(complexBatch.Manifest.Fields["Metadata"].Indexed);
        Assert.Equal("unsupported", complexBatch.Manifest.Fields["Metadata"].Representation);
        Assert.Null(complexBatch.Documents.Single().GetField("Metadata"));

        var invalidGeo = new DocumentIndex("invalid-geo");
        invalidGeo.Entries.Add(new DocumentIndex.DocumentIndexEntry("Location",
            new DocumentIndex.GeoPoint { Latitude = 91m, Longitude = -0.1m },
            DocumentIndex.Types.GeoPoint, DocumentIndexOptions.None));
        Assert.Throws<InvalidDataException>(() => mapper.Map([invalidGeo], new LeanCorpusSchemaManifest()));

        var invalidVector = new DocumentIndex("invalid-vector");
        invalidVector.Entries.Add(new DocumentIndex.DocumentIndexEntry("Embedding", new[] { float.NaN, 0.2f },
            DocumentIndex.Types.Vector, DocumentIndexOptions.None) { Dimensions = 2 });
        Assert.Throws<InvalidDataException>(() => mapper.Map([invalidVector], new LeanCorpusSchemaManifest()));
    }

    [Fact]
    public async Task CursorStateDefaultsToZeroAndPreservesOldValueAcrossUnpublishedFailures()
    {
        string path = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("server-tests"), "orchard-cursor-test", Guid.NewGuid().ToString("N"), "state.json");
        var failures = new SwitchableFailureInjector();
        try
        {
            Assert.Equal(0, await LeanCorpusIndexingStateStore.ReadLastTaskIdAsync(path, TestContext.Current.CancellationToken));
            await LeanCorpusIndexingStateStore.PublishAsync(path, 8, failures, TestContext.Current.CancellationToken);
            using (JsonDocument saved = JsonDocument.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)))
            {
                Assert.Equal(1, saved.RootElement.GetProperty("version").GetInt32());
                Assert.Equal(8, saved.RootElement.GetProperty("lastTaskId").GetInt64());
            }

            failures.Point = LeanCorpusFailurePoint.DuringCursorWrite;
            await Assert.ThrowsAsync<IOException>(() => LeanCorpusIndexingStateStore.PublishAsync(path, 9, failures, TestContext.Current.CancellationToken));
            Assert.Equal(8, await LeanCorpusIndexingStateStore.ReadLastTaskIdAsync(path, TestContext.Current.CancellationToken));
            Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(path)!, "state.json.tmp-*"));

            failures.Point = LeanCorpusFailurePoint.AfterCursorFlushBeforePublish;
            await Assert.ThrowsAsync<IOException>(() => LeanCorpusIndexingStateStore.PublishAsync(path, 10, failures, TestContext.Current.CancellationToken));
            Assert.Equal(8, await LeanCorpusIndexingStateStore.ReadLastTaskIdAsync(path, TestContext.Current.CancellationToken));

            failures.Point = LeanCorpusFailurePoint.AfterCursorPublish;
            await Assert.ThrowsAsync<IOException>(() => LeanCorpusIndexingStateStore.PublishAsync(path, 11, failures, TestContext.Current.CancellationToken));
            Assert.Equal(11, await LeanCorpusIndexingStateStore.ReadLastTaskIdAsync(path, TestContext.Current.CancellationToken));

            await File.WriteAllTextAsync(path, "{", TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                LeanCorpusIndexingStateStore.ReadLastTaskIdAsync(path, TestContext.Current.CancellationToken));
        }
        finally
        {
            string? directory = Path.GetDirectoryName(path);
            if (directory is not null && Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }
}
