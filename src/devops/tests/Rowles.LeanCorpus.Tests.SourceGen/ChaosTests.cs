using Rowles.LeanCorpus.Document;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Mapping;
using Rowles.LeanCorpus.Tests.SourceGen.Models;
using Xunit;

namespace Rowles.LeanCorpus.Tests.SourceGen;

public sealed class ChaosTests
{
    [Fact]
    public void Empty_document_with_no_mapped_fields_produces_no_generated_source()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class Empty
            {
                // no mapped properties
            }
            """;
        var result = GeneratorTestHarness.Run(source);
        Assert.Empty(result.CompilationErrors);
        Assert.Empty(result.GeneratedSources);
    }

    [Fact]
    public void Document_with_only_ignored_fields_produces_no_generated_source()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class AllIgnored
            {
                [LeanIgnore] public required string Id { get; init; }
                [LeanIgnore] public string? Name { get; init; }
            }
            """;
        var result = GeneratorTestHarness.Run(source);
        Assert.Empty(result.GeneratedSources);
    }

    [Fact]
    public void Max_dimension_vector()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class HugeVec
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanVector("v", Dimension = 1536)] public float[]? V { get; init; }
            }
            public static class Try
            {
                public static global::Rowles.LeanCorpus.Document.LeanDocument Fits() => HugeVecIndex.ToDocument(new HugeVec { Id = "a", V = new float[1536] });
                public static global::Rowles.LeanCorpus.Document.LeanDocument Short() => HugeVecIndex.ToDocument(new HugeVec { Id = "a", V = new float[1535] });
                public static object Read() => HugeVecIndex.FromStoredDocument(global::Rowles.LeanCorpus.Mapping.StoredDocument.Empty);
            }
            """;
        var result = GeneratorTestHarness.Run(source);
        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "LCGEN004");
        Assert.Contains("value.V.Length != 1536", result.CombinedSource);
        Assert.Equal(1536, Assert.IsType<VectorField>(result.Try<LeanDocument>("Fits").GetField("v")).Value.Length);
        Assert.Throws<InvalidOperationException>(() => result.Try<LeanDocument>("Short"));
    }

    [Fact]
    public void Many_fields_of_all_types()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using Rowles.LeanCorpus.Mapping;
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument(StrictSchema = false)]
            public partial class FullDoc
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanText("title")] public string? Title { get; init; }
                [LeanText("tags")] public IReadOnlyList<string>? Tags { get; init; }
                [LeanText("aliases")] public string[]? Aliases { get; init; }
                [LeanNumeric("score")] public double Score { get; init; }
                [LeanNumeric("count")] public long Count { get; init; }
                [LeanNumeric("flag")] public short? Flag { get; init; }
                [LeanNumeric("at", Encoding = LeanNumericEncoding.UnixMilliseconds)] public DateTimeOffset At { get; init; }
                [LeanNumeric("date", Encoding = LeanNumericEncoding.DateOnlyDayNumber)] public DateOnly Date { get; init; }
                [LeanNumeric("time", Encoding = LeanNumericEncoding.TimeOnlyTicks)] public TimeOnly Time { get; init; }
                [LeanNumeric("money", Encoding = LeanNumericEncoding.DecimalAsString)] public decimal Money { get; init; }
                [LeanVector("embedding", Dimension = 4)] public float[]? Embedding { get; init; }
                [LeanGeoPoint("loc")] public LeanGeoLocation? Loc { get; init; }
                [LeanStored("note")] public string? Note { get; init; }
                [LeanStored("blob")] public byte[]? Blob { get; init; }
            }
            public static class Try
            {
                public static global::Rowles.LeanCorpus.Document.LeanDocument Map() => FullDocIndex.ToDocument(new FullDoc
                {
                    Id = "a", Title = "moors", Tags = ["red", "blue"], Aliases = ["heath"], Score = 1.5, Count = 7, Flag = -2,
                    At = DateTimeOffset.FromUnixTimeMilliseconds(1234), Date = DateOnly.FromDayNumber(99), Time = new TimeOnly(77), Money = 12.50m,
                    Embedding = new float[4], Loc = new LeanGeoLocation(51.5, -0.12), Note = "kept", Blob = [1, 2]
                });
            }
            """;
        var result = GeneratorTestHarness.Run(source);
        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "LCGEN004");
        Assert.Empty(result.CompilationErrors);
        var src = result.CombinedSource;
        Assert.Contains("public static class FullDocIndex", src);
        Assert.Contains("FullDocDocumentMap", src);
        string[] values = GeneratorSnapshotTests.Values(result.Try<LeanDocument>("Map"));
        Assert.Equal(
            ["id=a", "title=moors", "tags=red", "tags=blue", "aliases=heath", "score=1.5", "count=7", "flag=-2", "at=1234", "date=99", "time=77",
                "money=12.50", "embedding=VectorField", "loc=GeoPointField", "note=kept"],
            values[..15]);
        Assert.StartsWith("blob=", Assert.Single(values[15..]), StringComparison.Ordinal);
    }

    [Fact]
    public void Numeric_overflow_handling_for_integral_types()
    {
        // sbyte is the smallest integral type; test it's in the NumericKind switch
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class SByteDoc
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanNumeric("val")] public sbyte Val { get; init; }
            }
            public static class Try
            {
                static global::Rowles.LeanCorpus.Mapping.StoredDocument Stored(params (string Name, string Value)[] fields)
                {
                    var values = new global::System.Collections.Generic.Dictionary<string, global::System.Collections.Generic.IReadOnlyList<string>> { ["id"] = ["a"] };
                    foreach (var (name, value) in fields)
                        values[name] = [value];
                    return global::Rowles.LeanCorpus.Mapping.StoredDocument.Create(values, null);
                }

                public static sbyte Smallest() => SByteDocIndex.FromStoredDocument(Stored(("val", "-128"))).Val;
                public static sbyte TooLarge() => SByteDocIndex.FromStoredDocument(Stored(("val", "128"))).Val;
            }
            """;
        var result = GeneratorTestHarness.Run(source);
        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Empty(result.CompilationErrors);
        Assert.Contains("checked((sbyte)(long.Parse", result.CombinedSource);
        Assert.Equal(sbyte.MinValue, result.Try<sbyte>("Smallest"));
        Assert.Throws<OverflowException>(() => result.Try<sbyte>("TooLarge"));
    }

    [Fact]
    public void All_unsigned_integral_types_are_supported()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class AllUIntDoc
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanNumeric("a")] public byte A { get; init; }
                [LeanNumeric("b")] public ushort B { get; init; }
                [LeanNumeric("c")] public uint C { get; init; }
                [LeanNumeric("d")] public ulong D { get; init; }
            }
            public static class Try
            {
                static global::Rowles.LeanCorpus.Mapping.StoredDocument Stored(params (string Name, string Value)[] fields)
                {
                    var values = new global::System.Collections.Generic.Dictionary<string, global::System.Collections.Generic.IReadOnlyList<string>> { ["id"] = ["a"] };
                    foreach (var (name, value) in fields)
                        values[name] = [value];
                    return global::Rowles.LeanCorpus.Mapping.StoredDocument.Create(values, null);
                }

                public static global::Rowles.LeanCorpus.Document.LeanDocument Map()
                    => AllUIntDocIndex.ToDocument(new AllUIntDoc { Id = "a", A = byte.MaxValue, B = ushort.MaxValue, C = uint.MaxValue, D = 1UL << 53 });
                public static global::Rowles.LeanCorpus.Document.LeanDocument AboveLong() => AllUIntDocIndex.ToDocument(new AllUIntDoc { Id = "a", D = ulong.MaxValue });
                public static string Read()
                {
                    var read = AllUIntDocIndex.FromStoredDocument(Stored(("a", "255"), ("b", "65535"), ("c", "4294967295"), ("d", "9223372036854775807")));
                    return $"{read.A} {read.B} {read.C} {read.D}";
                }
            }
            """;
        var result = GeneratorTestHarness.Run(source);
        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Empty(result.CompilationErrors);
        Assert.Equal(["id=a", "a=255", "b=65535", "c=4294967295", "d=9007199254740992"], GeneratorSnapshotTests.Values(result.Try<LeanDocument>("Map")));
        Assert.Equal("255 65535 4294967295 9223372036854775807", result.Try<string>("Read"));
        // Numbers are stored as a signed 64-bit value.
        Assert.Throws<OverflowException>(() => result.Try<LeanDocument>("AboveLong"));
    }

    [Fact]
    public void Numeric_with_Required_false_emits_null_check_in_FromStored()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class OptNum
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanNumeric("val", Required = false)] public int? Val { get; init; }
            }
            """;
        var result = GeneratorTestHarness.Run(source);
        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Contains("default(int?)", result.CombinedSource);

        var values = new Dictionary<string, IReadOnlyList<string>>
        {
            ["id"] = ["p-1"], ["title"] = ["test"], ["price"] = ["0"], ["at"] = ["0"], ["amount"] = ["0"],
        };
        Assert.Null(ProductIndex.FromStoredDocument(StoredDocument.Create(values, null)).Count);
        values["count"] = ["7"];
        Assert.Equal(7, ProductIndex.FromStoredDocument(StoredDocument.Create(values, null)).Count);
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(int.MinValue)]
    [InlineData(-1)]
    [InlineData(0)]
    public void FromStoredDocument_round_trips_integral_edge_values(int count)
    {
        var p = new Product
        {
            Id = "edge-1",
            Price = 42.5,
            Amount = 0m,
            Count = count
        };
        var stored = new Dictionary<string, IReadOnlyList<string>>
        {
            ["id"] = new[] { p.Id },
            ["price"] = new[] { p.Price.ToString(CultureInfo.InvariantCulture) },
            ["count"] = new[] { p.Count!.Value.ToString(CultureInfo.InvariantCulture) },
            ["at"] = new[] { "0" },
            ["amount"] = new[] { LeanNumericEncoders.ToDecimalString(0m) }
        };
        var snapshot = StoredDocument.Create(stored, null);
        var revived = ProductIndex.FromStoredDocument(snapshot);

        Assert.Equal(count, revived.Count);
    }

    [Fact]
    public void FromStoredDocument_round_trips_negative_numeric()
    {
        var p = new Product
        {
            Id = "neg-1",
            Price = -123.456,
            Count = -7,
            Amount = -0.25m
        };
        var stored = new Dictionary<string, IReadOnlyList<string>>
        {
            ["id"] = new[] { p.Id },
            ["price"] = new[] { p.Price.ToString(CultureInfo.InvariantCulture) },
            ["count"] = new[] { "-7" },
            ["at"] = new[] { "-86400000" },
            ["amount"] = new[] { LeanNumericEncoders.ToDecimalString(-0.25m) }
        };
        var snapshot = StoredDocument.Create(stored, null);
        var revived = ProductIndex.FromStoredDocument(snapshot);

        Assert.Equal((-123.456, -7, -0.25m, new DateTimeOffset(1969, 12, 31, 0, 0, 0, TimeSpan.Zero)), (revived.Price, revived.Count, revived.Amount, revived.CreatedAt));
    }

    [Fact]
    public void FromStoredDocument_handles_mixed_presence_of_optional_collection_fields()
    {
        // One collection present, the other missing
        var stored = new Dictionary<string, IReadOnlyList<string>>
        {
            ["id"] = new[] { "p-1" },
            ["tag"] = new[] { "red", "blue" }
            // "alias" is missing, should be null
        };
        var snapshot = StoredDocument.Create(stored, null);
        var revived = CollectionProductIndex.FromStoredDocument(snapshot);

        Assert.Equal(new[] { "red", "blue" }, revived.Tags);
        Assert.Null(revived.Aliases);
    }

    [Fact]
    public void Schema_uses_correct_field_type_for_each_kind()
    {
        var schema = ProductIndex.CreateSchema(strict: false);
        Assert.Equal(Document.Fields.FieldType.String, schema.Mappings["id"].FieldType);
        Assert.Equal(Document.Fields.FieldType.Text, schema.Mappings["title"].FieldType);
        Assert.Equal(Document.Fields.FieldType.Text, schema.Mappings["tag"].FieldType);
        Assert.Equal(Document.Fields.FieldType.Numeric, schema.Mappings["price"].FieldType);
        Assert.Equal(Document.Fields.FieldType.Int64, schema.Mappings["count"].FieldType);
        Assert.Equal(Document.Fields.FieldType.Numeric, schema.Mappings["at"].FieldType);
        Assert.Equal(Document.Fields.FieldType.Stored, schema.Mappings["amount"].FieldType);
        Assert.Equal(Document.Fields.FieldType.Binary, schema.Mappings["blob"].FieldType);
    }

    [Fact]
    public void FromStoredDocument_with_null_binary_field()
    {
        var stored = new Dictionary<string, IReadOnlyList<string>>
        {
            ["id"] = new[] { "p-1" },
            ["title"] = new[] { "test" },
            ["price"] = new[] { "0.0" },
            ["at"] = new[] { "0" },
            ["amount"] = new[] { LeanNumericEncoders.ToDecimalString(0m) }
        };
        var snapshot = StoredDocument.Create(stored, null);
        var revived = ProductIndex.FromStoredDocument(snapshot);

        Assert.Null(revived.Blob);
        Assert.Null(revived.Tags);
        Assert.Null(revived.Count);
        Assert.Equal(0m, revived.Amount);
    }
}
