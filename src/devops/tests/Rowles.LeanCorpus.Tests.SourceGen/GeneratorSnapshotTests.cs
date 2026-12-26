using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Document;
using System.Linq;
using Xunit;

namespace Rowles.LeanCorpus.Tests.SourceGen;

public sealed class GeneratorSnapshotTests
{
    [Fact]
    public void Emits_Index_class_with_Map_property_and_Fields()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class Product
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanText("title")] public string? Title { get; init; }
            }
            """;

        var result = GeneratorTestHarness.Run(source);

        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Empty(result.CompilationErrors);
        var src = result.CombinedSource;
        Assert.Contains("public static class ProductIndex", src);
        Assert.Contains("public static LeanDocumentMap<global::Sample.Product> Map { get; }", src);
        Assert.Contains("public static class Fields", src);
        Assert.Contains("public static readonly LeanField<global::Sample.Product, string> Id", src);
        Assert.Contains("public static LeanDocument ToDocument(global::Sample.Product value)", src);
        Assert.Contains("public static IndexSchema CreateSchema(bool strict = true)", src);
        Assert.Contains("public static global::Sample.Product FromStoredDocument(StoredDocument document)", src);
        Assert.Contains("file sealed class ProductDocumentMap", src);
    }

    [Fact]
    public void Emits_null_guards_for_optional_string_fields()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class Article
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanText("body")] public string? Body { get; init; }
            }
            public static class Try
            {
                public static global::Rowles.LeanCorpus.Document.LeanDocument WithBody() => ArticleIndex.ToDocument(new Article { Id = "a", Body = "moors" });
                public static global::Rowles.LeanCorpus.Document.LeanDocument WithoutBody() => ArticleIndex.ToDocument(new Article { Id = "a" });
            }
            """;
        var result = GeneratorTestHarness.Run(source);
        Assert.Empty(result.GeneratorDiagnostics);
        var src = result.CombinedSource;
        Assert.Contains("if (value.Body is not null)", src);
        Assert.Contains("new TextField(Fields.Body.Name, value.Body, true)", src);
        Assert.Equal(["id=a", "body=moors"], Values(result.Try<LeanDocument>("WithBody")));
        Assert.Equal(["id=a"], Values(result.Try<LeanDocument>("WithoutBody")));
    }

    [Fact]
    public void Emits_collection_loop_for_repeated_text_fields()
    {
        const string source = """
            using System.Collections.Generic;
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class Bag
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanText("tag")] public IReadOnlyList<string>? Tags { get; init; }
            }
            public static class Try
            {
                public static global::Rowles.LeanCorpus.Document.LeanDocument Two() => BagIndex.ToDocument(new Bag { Id = "a", Tags = ["red", "blue"] });
                public static global::Rowles.LeanCorpus.Document.LeanDocument None() => BagIndex.ToDocument(new Bag { Id = "a" });
            }
            """;
        var result = GeneratorTestHarness.Run(source);
        Assert.Empty(result.GeneratorDiagnostics);
        var src = result.CombinedSource;
        Assert.Contains("foreach (var s in value.Tags)", src);
        Assert.Contains("new TextField(Fields.Tags.Name, s, true)", src);
        Assert.Equal(["id=a", "tag=red", "tag=blue"], Values(result.Try<LeanDocument>("Two")));
        Assert.Equal(["id=a"], Values(result.Try<LeanDocument>("None")));
    }

    [Fact]
    public void Emits_numeric_encoder_call_for_DateTimeOffset()
    {
        const string source = """
            using System;
            using Rowles.LeanCorpus.Mapping;
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class Event
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanNumeric("at", Encoding = LeanNumericEncoding.UnixMilliseconds)] public DateTimeOffset At { get; init; }
            }
            public static class Try
            {
                public static global::Rowles.LeanCorpus.Document.LeanDocument Map() => EventIndex.ToDocument(new Event { Id = "a", At = new DateTimeOffset(2026, 12, 26, 1, 0, 0, TimeSpan.FromHours(1)) });
            }
            """;
        var result = GeneratorTestHarness.Run(source);
        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Contains("LeanNumericEncoders.ToUnixMilliseconds(value.At)", result.CombinedSource);
        Assert.Equal(["id=a", "at=1798243200000"], Values(result.Try<LeanDocument>("Map")));
    }

    [Fact]
    public void Emits_schema_with_field_mappings()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class Product
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanText("title")] public string? Title { get; init; }
            }
            public static class Try
            {
                public static global::Rowles.LeanCorpus.Index.Indexer.IndexSchema Schema() => ProductIndex.CreateSchema();
            }
            """;
        var result = GeneratorTestHarness.Run(source);
        var src = result.CombinedSource;
        Assert.Contains("schema.Add(new FieldMapping(\"id\", FieldType.String)", src);
        Assert.Contains("schema.Add(new FieldMapping(\"title\", FieldType.Text)", src);
        Assert.Contains("IsRequired = true", src);
        var schema = result.Try<IndexSchema>("Schema");
        Assert.Equal(
            [("id", FieldType.String, true), ("title", FieldType.Text, false)],
            schema.Mappings.Values.Select(static field => (field.Name, field.FieldType, field.IsRequired)).Order());
    }

    [Fact]
    public void Emits_schema_default_from_LeanDocument_StrictSchema()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument(StrictSchema = false)]
            public partial class Product
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
            }
            public static class Try
            {
                public static global::Rowles.LeanCorpus.Index.Indexer.IndexSchema Schema() => ProductIndex.CreateSchema();
                public static global::Rowles.LeanCorpus.Index.Indexer.IndexSchema Strict() => ProductIndex.CreateSchema(strict: true);
            }
            """;
        var result = GeneratorTestHarness.Run(source);
        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Empty(result.CompilationErrors);
        Assert.Contains("public static IndexSchema CreateSchema(bool strict = false)", result.CombinedSource);
        Assert.False(result.Try<IndexSchema>("Schema").StrictMode);
        Assert.True(result.Try<IndexSchema>("Strict").StrictMode);
    }

    [Fact]
    public void Escapes_CSharp_keyword_property_names()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class KeywordDoc
            {
                [LeanString("class", Required = true)] public required string @class { get; init; }
            }
            """;
        var result = GeneratorTestHarness.Run(source);
        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Empty(result.CompilationErrors);
        Assert.Contains("Fields.@class.Name", result.CombinedSource);
        Assert.Contains("value.@class", result.CombinedSource);
        Assert.Contains("@class = value0!", result.CombinedSource);
    }

    [Fact]
    public void Emits_Int64Field_for_integral_property()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class Inventory
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanNumeric("count")] public int Count { get; init; }
            }
            """;
        var result = GeneratorTestHarness.Run(source);
        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Empty(result.CompilationErrors);
        var src = result.CombinedSource;
        Assert.Contains("new Int64Field(Fields.Count.Name, (long)value.Count", src);
        Assert.Contains("\"count\", FieldType.Int64", src);
    }

    [Fact]
    public void Emits_NumericField_for_floating_point_property()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class Reading
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanNumeric("temperature")] public double Temperature { get; init; }
            }
            """;
        var result = GeneratorTestHarness.Run(source);
        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Empty(result.CompilationErrors);
        var src = result.CombinedSource;
        Assert.Contains("new NumericField(Fields.Temperature.Name, (double)value.Temperature", src);
        Assert.Contains("\"temperature\", FieldType.Numeric", src);
    }

    [Fact]
    public void Emits_vector_dimension_guard_and_blocks_FromStoredDocument()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class VectorDoc
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanVector("embedding", Dimension = 3)] public float[]? Embedding { get; init; }
            }
            public static class Try
            {
                public static global::Rowles.LeanCorpus.Document.LeanDocument Fits() => VectorDocIndex.ToDocument(new VectorDoc { Id = "a", Embedding = new float[3] });
                public static global::Rowles.LeanCorpus.Document.LeanDocument Short() => VectorDocIndex.ToDocument(new VectorDoc { Id = "a", Embedding = new float[2] });
                public static object Read() => VectorDocIndex.FromStoredDocument(global::Rowles.LeanCorpus.Mapping.StoredDocument.Empty);
            }
            """;
        var result = GeneratorTestHarness.Run(source);
        Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "LCGEN004");
        Assert.Empty(result.CompilationErrors);
        Assert.Contains("value.Embedding.Length != 3", result.CombinedSource);
        Assert.Contains("throw new NotSupportedException", result.CombinedSource);
        Assert.Equal(3, Assert.IsType<VectorField>(result.Try<LeanDocument>("Fits").GetField("embedding")).Value.Length);
        Assert.Contains("expected dimension 3", Assert.Throws<InvalidOperationException>(() => result.Try<LeanDocument>("Short")).Message, StringComparison.Ordinal);
        Assert.Throws<NotSupportedException>(() => result.Try<object>("Read"));
    }

    /// <summary>The fields of a document in order, as name and value.</summary>
    internal static string[] Values(LeanDocument document)
        => [.. document.Fields.Select(static field => field.Name + "=" + field switch
        {
            StringField value => value.Value,
            TextField value => value.Value,
            NumericField value => value.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
            Int64Field value => value.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            StoredField value => value.Value,
            _ => field.GetType().Name,
        })];
}
