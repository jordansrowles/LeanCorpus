using System;
using System.Collections.Generic;
using System.Linq;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Mapping;
using Rowles.LeanCorpus.Tests.SourceGen.Models;
using Xunit;

namespace Rowles.LeanCorpus.Tests.SourceGen;

public sealed class MapRoundTripTests
{
    [Fact]
    public void Generated_Map_exposes_field_bindings()
    {
        var map = ProductIndex.Map;
        Assert.NotNull(map);
        Assert.Equal("Product", map.DocumentName);
        Assert.Equal(
            [
                "id String stored=True indexed=True required=True None",
                "title Text stored=True indexed=True required=False None",
                "tag Text stored=True indexed=True required=False None",
                "price Numeric stored=True indexed=True required=True None",
                "count Int64 stored=True indexed=True required=False None",
                "at Numeric stored=True indexed=True required=True UnixMilliseconds",
                "amount Stored stored=True indexed=False required=True DecimalAsString",
                "blob Binary stored=True indexed=False required=False None",
            ], map.Fields.Select(static f => $"{f.Name} {f.FieldType} stored={f.IsStored} indexed={f.IsIndexed} required={f.IsRequired} {f.NumericEncoding}"));
    }

    [Fact]
    public void Generated_Map_CreateSchema_declares_attribute_usages()
    {
        var mappings = UsageProductIndex.Map.CreateSchema().Mappings;
        Assert.Equal(FieldUsage.None, mappings["id"].Usage);
        Assert.Equal(FieldUsage.Sort | FieldUsage.Facet, mappings["brand"].Usage);
        Assert.Equal(FieldUsage.Sort, mappings["price"].Usage);
    }

    [Fact]
    public void Generated_Map_CreateSchema_uses_document_strict_default()
    {
        Assert.False(LooseProductIndex.Map.StrictSchema);
        Assert.False(LooseProductIndex.Map.CreateSchema().StrictMode);
        Assert.True(LooseProductIndex.Map.CreateSchema(strict: true).StrictMode);
    }

    [Fact]
    public void ToDocument_emits_expected_fields_for_a_full_product()
    {
        var p = new Product
        {
            Id = "p-1",
            Title = "Widget",
            Tags = new[] { "red", "blue" },
            Price = 19.95,
            Count = 7,
            CreatedAt = new DateTimeOffset(2024, 6, 15, 12, 30, 45, TimeSpan.Zero),
            Amount = 100.50m,
            Blob = new byte[] { 1, 2, 3, 4 }
        };

        var doc = ProductIndex.ToDocument(p);
        Assert.Equal(["id", "title", "tag", "tag", "price", "count", "at", "amount", "blob"], doc.Fields.Select(static field => field.Name));
        Assert.Equal("p-1", Assert.IsType<StringField>(doc.GetField("id")).Value);
        Assert.Equal("Widget", Assert.IsType<TextField>(doc.GetField("title")).Value);
        Assert.Equal(["red", "blue"], doc.GetFields("tag").Select(static field => Assert.IsType<TextField>(field).Value));
        Assert.Equal("100.50", Assert.IsType<StoredField>(doc.GetField("amount")).Value);
    }

    [Fact]
    public void ToDocument_skips_null_optional_fields()
    {
        var p = new Product { Id = "p-2", Price = 1.0, Amount = 0m };
        var doc = ProductIndex.ToDocument(p);
        var fields = doc.Fields.ToList();

        Assert.DoesNotContain(fields, f => f.Name == "title");
        Assert.DoesNotContain(fields, f => f.Name == "tag");
        Assert.DoesNotContain(fields, f => f.Name == "count");
        Assert.DoesNotContain(fields, f => f.Name == "blob");
    }

    [Fact]
    public void CreateSchema_lists_every_field()
    {
        var schema = ProductIndex.CreateSchema(strict: true);
        Assert.True(schema.StrictMode);
        Assert.Equal(["amount", "at", "blob", "count", "id", "price", "tag", "title"], schema.Mappings.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void FromStoredDocument_round_trips_string_numeric_and_decimal_fields()
    {
        var original = new Product
        {
            Id = "p-7",
            Title = "Round trip",
            Tags = new[] { "x", "y" },
            Price = 42.5,
            Count = 11,
            CreatedAt = new DateTimeOffset(2024, 1, 2, 3, 4, 5, TimeSpan.Zero),
            Amount = 123.456m,
            Blob = new byte[] { 9, 8, 7 }
        };

        var stored = new Dictionary<string, IReadOnlyList<string>>
        {
            ["id"] = new[] { original.Id },
            ["title"] = new[] { original.Title! },
            ["tag"] = (IReadOnlyList<string>)original.Tags!,
            ["price"] = new[] { original.Price.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            ["count"] = new[] { original.Count!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            ["at"] = new[] { "1704164645000" },
            ["amount"] = new[] { "123.456" }
        };
        var bin = new Dictionary<string, IReadOnlyList<byte[]>>
        {
            ["blob"] = new[] { original.Blob! }
        };
        var snapshot = StoredDocument.Create(stored, bin);

        var revived = ProductIndex.FromStoredDocument(snapshot);

        Assert.Equal(original.Id, revived.Id);
        Assert.Equal(original.Title, revived.Title);
        Assert.Equal(original.Tags, revived.Tags);
        Assert.Equal(original.Price, revived.Price);
        Assert.Equal(original.Count, revived.Count);
        Assert.Equal(original.CreatedAt, revived.CreatedAt);
        Assert.Equal(original.Amount, revived.Amount);
        Assert.Equal(original.Blob, revived.Blob);
    }

    [Fact]
    public void FromStoredDocument_throws_when_required_field_missing()
    {
        var stored = new Dictionary<string, IReadOnlyList<string>>
        {
            ["id"] = ["p-1"],
            ["price"] = ["19.95"],
            ["at"] = ["1718454645000"],
            ["amount"] = ["100.50"]
        };
        Assert.Equal("p-1", ProductIndex.FromStoredDocument(StoredDocument.Create(stored, null)).Id);

        foreach (string missing in stored.Keys)
        {
            var rest = stored.Where(field => field.Key != missing).ToDictionary(static field => field.Key, static field => field.Value);
            var exception = Assert.Throws<InvalidOperationException>(() => ProductIndex.FromStoredDocument(StoredDocument.Create(rest, null)));
            Assert.Equal("Missing required stored field: " + missing, exception.Message.TrimEnd('.'));
        }
    }

    [Fact]
    public void FromStoredDocument_throws_when_required_collection_missing()
    {
        var stored = new Dictionary<string, IReadOnlyList<string>>
        {
            ["id"] = new[] { "p-1" }
        };
        var snapshot = StoredDocument.Create(stored, null);
        var exception = Assert.Throws<InvalidOperationException>(() => CollectionProductIndex.FromStoredDocument(snapshot));
        Assert.Equal("Missing required stored field: tag", exception.Message.TrimEnd('.'));
    }

    [Fact]
    public void FromStoredDocument_preserves_null_optional_collection()
    {
        var stored = new Dictionary<string, IReadOnlyList<string>>
        {
            ["id"] = new[] { "p-1" },
            ["tag"] = new[] { "red", "blue" }
        };
        var snapshot = StoredDocument.Create(stored, null);

        var revived = CollectionProductIndex.FromStoredDocument(snapshot);

        Assert.Equal(new[] { "red", "blue" }, revived.Tags);
        Assert.Null(revived.Aliases);
    }

    [Theory]
    [InlineData("51.5074,-0.1278", 51.5074, -0.1278)]
    [InlineData("-51.7,-57.85", -51.7, -57.85)]
    [InlineData("0,179.5", 0, 179.5)]
    public void FromStoredDocument_round_trips_geo_location(string value, double latitude, double longitude)
    {
        var revived = GeoProductIndex.FromStoredDocument(StoredGeo(value));

        Assert.Equal(new LeanGeoLocation(latitude, longitude), revived.Location);
        Assert.Equal(value, Assert.Single(GeoProductIndex.ToDocument(revived).Fields.OfType<GeoPointField>()).Value);
    }

    private static StoredDocument StoredGeo(string value) => StoredDocument.Create(
        new Dictionary<string, IReadOnlyList<string>> { ["id"] = ["p-1"], ["loc"] = [value] }, null);

    [Fact]
    public void FromStoredDocument_preserves_null_optional_geo_location()
    {
        var stored = new Dictionary<string, IReadOnlyList<string>>
        {
            ["id"] = new[] { "p-1" }
        };
        var snapshot = StoredDocument.Create(stored, null);

        var revived = GeoProductIndex.FromStoredDocument(snapshot);

        Assert.Null(revived.Location);
    }

    [Theory]
    [InlineData("not-a-geo-point")]
    [InlineData("51.5")]
    [InlineData("51.5,not-a-number")]
    [InlineData("not-a-number,0.1")]
    [InlineData("51.5,")]
    [InlineData(",0.1")]
    [InlineData("51.5,0.1,2")]
    [InlineData("")]
    public void FromStoredDocument_throws_for_malformed_geo_payload(string value)
        => Assert.Throws<FormatException>(() => GeoProductIndex.FromStoredDocument(StoredGeo(value)));

    [Fact]
    public void FromStoredDocument_round_trips_DateOnly_and_TimeOnly()
    {
        var date = new DateOnly(2026, 5, 20);
        var time = new TimeOnly(21, 30, 45);
        var stored = new Dictionary<string, IReadOnlyList<string>>
        {
            ["id"] = new[] { "p-1" },
            ["date"] = new[] { "739755" },
            ["time"] = new[] { "774450000000" }
        };
        var snapshot = StoredDocument.Create(stored, null);

        var revived = TemporalProductIndex.FromStoredDocument(snapshot);

        Assert.Equal(date, revived.Date);
        Assert.Equal(time, revived.Time);
    }
}
