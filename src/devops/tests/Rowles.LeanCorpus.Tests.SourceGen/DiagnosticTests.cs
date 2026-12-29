using System.Linq;
using Xunit;

namespace Rowles.LeanCorpus.Tests.SourceGen;

public sealed class DiagnosticTests
{
    private static GeneratorRunResult AssertReported(string source, string id, string at, string message) => AssertReported(source, id, [at], message);

    /// <summary>
    /// The generator reports this at each of these names, and no other error. A property left out because of an error can
    /// lead to the warning that a stored document cannot be read back.
    /// </summary>
    private static GeneratorRunResult AssertReported(string source, string id, string[] at, string message)
    {
        var result = GeneratorTestHarness.Run(source);
        Assert.Equal(
            at.Select(name => (id, name, message)),
            result.GeneratorDiagnostics.Where(diagnostic => diagnostic.Id == id).Select(diagnostic => (diagnostic.Id,
                source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length),
                diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture))));
        Assert.All(result.GeneratorDiagnostics.Where(diagnostic => diagnostic.Id != id), static diagnostic => Assert.Equal("LCGEN012", diagnostic.Id));
        return result;
    }

    [Fact]
    public void LCGEN001_unsupported_property_type()
    {
        const string source = """
            using System;
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class Bad
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanString("token")] public Guid Token { get; init; }
            }
            """;
        AssertReported(source, "LCGEN001", "Token", "Property 'Token' has unsupported type 'global::System.Guid' for LeanCorpus mapping");
    }

    [Fact]
    public void LCGEN002_duplicate_field_name()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class Dup
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanText("id")] public string? AlsoId { get; init; }
            }
            """;
        AssertReported(source, "LCGEN002", ["Id", "AlsoId"], "Field name 'id' is used by more than one property on 'Dup'");
    }

    [Fact]
    public void LCGEN003_invalid_field_name()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class BadName
            {
                [LeanString("", Required = true)] public required string Id { get; init; }
            }
            """;
        AssertReported(source, "LCGEN003", "Id", "Field name '' on property 'Id' is null, empty, or contains invalid characters");
    }

    [Fact]
    public void LCGEN004_from_stored_blocked_by_vector_required()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class Vec
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanVector("embedding", Dimension = 4, Required = true)] public required float[] Embedding { get; init; }
            }
            """;
        AssertReported(source, "LCGEN004", "Vec", "FromStoredDocument for 'Vec' will throw at runtime because member 'Embedding' cannot be materialised from stored fields");
    }

    [Fact]
    public void LCGEN005_conflicting_attributes()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class Conflict
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanText("title")][LeanString("title2")] public string? Title { get; init; }
            }
            """;
        AssertReported(source, "LCGEN005", "Title", "Property 'Title' has more than one Lean field attribute; only one is allowed");
    }

    [Fact]
    public void LCGEN006_missing_numeric_encoding()
    {
        const string source = """
            using System;
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class MissingEnc
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanNumeric("at")] public DateTimeOffset At { get; init; }
            }
            """;
        AssertReported(source, "LCGEN006", "At", "Property 'At' of type 'global::System.DateTimeOffset' requires an explicit LeanNumericEncoding on [LeanNumeric]");
    }

    [Fact]
    public void LCGEN007_missing_vector_dimension()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class NoDim
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanVector("embedding")] public float[]? Embedding { get; init; }
            }
            """;
        AssertReported(source, "LCGEN007", "Embedding", "Property 'Embedding' marked [LeanVector] must declare a positive Dimension");
    }

    [Fact]
    public void LCGEN008_unsupported_collection_shape()
    {
        const string source = """
            using System.Collections.Generic;
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class BadList
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanText("body")] public List<string>? Body { get; init; }
            }
            """;
        AssertReported(source, "LCGEN008", "Body", "Property 'Body' has unsupported collection shape 'global::System.Collections.Generic.List<string>'; only IReadOnlyList<string>, string[], and float[] (for vectors) are supported");
    }

    [Fact]
    public void LCGEN009_invalid_geo_mapping()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class BadGeo
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanGeoPoint("loc")] public string? Loc { get; init; }
            }
            """;
        AssertReported(source, "LCGEN009", "Loc", "Property 'Loc' marked [LeanGeoPoint] must be of type LeanGeoLocation");
    }

    [Fact]
    public void LCGEN010_unsupported_generic_document_target()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class GenericDoc<T>
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
            }
            """;
        AssertReported(source, "LCGEN010", "GenericDoc", "Type 'Sample.GenericDoc<T>' cannot be mapped by LeanCorpus source generation; generic, nested and file-local types are not supported");
    }

    [Fact]
    public void LCGEN010_unsupported_nested_document_target()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            public static class Outer
            {
                [LeanDocument]
                public partial class NestedDoc
                {
                    [LeanString("id", Required = true)] public required string Id { get; init; }
                }
            }
            """;
        AssertReported(source, "LCGEN010", "NestedDoc", "Type 'Sample.Outer.NestedDoc' cannot be mapped by LeanCorpus source generation; generic, nested and file-local types are not supported");
    }

    [Fact]
    public void LCGEN011_inaccessible_mapped_member()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class ProtectedDoc
            {
                [LeanString("id", Required = true)] protected string Id { get; init; } = "1";
            }
            """;
        AssertReported(source, "LCGEN011", "Id", "Property 'Id' cannot be mapped because it is not an accessible instance property");
    }

    [Fact]
    public void LCGEN012_missing_parameterless_constructor_blocks_materialiser()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class CtorDoc
            {
                public CtorDoc(string id) { Id = id; }
                [LeanString("id", Required = true)] public string Id { get; init; }
            }
            """;
        var result = AssertReported(source, "LCGEN012", "CtorDoc", "FromStoredDocument for 'CtorDoc' will throw at runtime because member or constructor 'CtorDoc' cannot be assigned by generated code");
        Assert.Contains("throw new NotSupportedException(\"FromStoredDocument is not available", result.CombinedSource);
    }

    [Fact]
    public void LCGEN012_getter_only_property_blocks_materialiser()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class GetterOnlyDoc
            {
                [LeanString("id", Required = true)] public string Id { get; } = "1";
            }
            """;
        var result = AssertReported(source, "LCGEN012", "Id", "FromStoredDocument for 'GetterOnlyDoc' will throw at runtime because member or constructor 'Id' cannot be assigned by generated code");
        Assert.Contains("throw new NotSupportedException(\"FromStoredDocument is not available", result.CombinedSource);
    }

    [Fact]
    public void LCGEN012_unmapped_required_member_blocks_materialiser()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class RequiredDoc
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                public required string Name { get; init; }
            }
            """;
        var result = AssertReported(source, "LCGEN012", "Name", "FromStoredDocument for 'RequiredDoc' will throw at runtime because member or constructor 'Name' cannot be assigned by generated code");
        Assert.Contains("throw new NotSupportedException(\"FromStoredDocument is not available", result.CombinedSource);
    }

    [Fact]
    public void LCGEN013_decimal_as_string_must_be_stored()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping;
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class MoneyDoc
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanNumeric("amount", Encoding = LeanNumericEncoding.DecimalAsString, Stored = false)] public decimal Amount { get; init; }
            }
            """;
        var error = Assert.Single(GeneratorTestHarness.Run(source).GeneratorDiagnostics, static diagnostic => diagnostic.Id == "LCGEN013");
        Assert.Equal(Microsoft.CodeAnalysis.DiagnosticSeverity.Error, error.Severity);
    }

    [Fact]
    public void LCGEN015_stored_only_decimal_cannot_declare_usage()
    {
        const string source = """
            using Rowles.LeanCorpus.Index.Indexer;
            using Rowles.LeanCorpus.Mapping;
            using Rowles.LeanCorpus.Mapping.Attributes;
            namespace Sample;
            [LeanDocument]
            public partial class MoneyDoc
            {
                [LeanString("id", Required = true)] public required string Id { get; init; }
                [LeanNumeric("amount", Encoding = LeanNumericEncoding.DecimalAsString, Usage = FieldUsage.Sort)] public decimal Amount { get; init; }
            }
            """;
        AssertReported(source, "LCGEN015", "Amount", "Property 'Amount' is only stored, so it cannot declare a sort or facet Usage; use a numeric encoding that indexes the value");
    }
}
