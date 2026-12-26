using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Rowles.LeanCorpus.SourceGen;
using Xunit;

namespace Rowles.LeanCorpus.Tests.SourceGen;

/// <summary>A mapping either compiles or is reported where it is declared. It never breaks a generated file.</summary>
public sealed class GeneratorGuardTests
{
    private static GeneratorRunResult Run(string members, string before = "", string type = "public partial class Sample", string body = "")
        => GeneratorTestHarness.Run($$"""
            using System;
            using System.Collections.Generic;
            using System.Diagnostics.CodeAnalysis;
            using Rowles.LeanCorpus.Mapping;
            using Rowles.LeanCorpus.Mapping.Attributes;
            {{before}}
            [LeanDocument]
            {{type}}
            {
            {{members}}
            {{body}}
            }
            """);

    private static void AssertReported(GeneratorRunResult result, string id, int count = 1)
    {
        Assert.Equal(count, result.GeneratorDiagnostics.Count(d => d.Id == id));
        Assert.All(result.GeneratorDiagnostics, d => Assert.True(d.Location.IsInSource));
        Assert.Empty(result.CompilationErrors);
    }

    private static void AssertCompiles(GeneratorRunResult result)
    {
        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Empty(result.CompilationErrors);
        Assert.NotEmpty(result.GeneratedSources);
    }

    [Theory]
    [InlineData("""[LeanNumeric("p_lat")] public double Other { get; init; }""")]
    [InlineData("""[LeanNumeric("p_lon")] public int Other { get; init; }""")]
    public void A_number_cannot_use_a_name_that_a_point_uses(string member)
    {
        var result = Run($$"""{{member}} [LeanGeoPoint("p")] public LeanGeoLocation Point { get; init; }""");
        AssertReported(result, "LCGEN002", count: 2);
        Assert.Empty(result.GeneratedSources);
    }

    [Fact]
    public void Text_beside_a_point_keeps_its_own_values()
        => AssertCompiles(Run("""[LeanString("p_lat")] public string? Other { get; init; } [LeanGeoPoint("p")] public LeanGeoLocation Point { get; init; }"""));

    [Theory]
    [InlineData("UnixSeconds")]
    [InlineData("UtcTicks")]
    [InlineData("DateOnlyDayNumber")]
    public void A_decimal_cannot_use_the_encoding_of_a_date(string encoding)
        => AssertReported(Run($$"""[LeanNumeric("m", Encoding = LeanNumericEncoding.{{encoding}})] public decimal Amount { get; init; }"""), "LCGEN014");

    [Theory]
    [InlineData("""[LeanString("s")] public string[,] Cells { get; init; } = new string[1, 1];""")]
    [InlineData("""[LeanVector("v", Dimension = 2)] public float[,] Cells { get; init; } = new float[1, 2];""")]
    [InlineData("""[LeanStored("b")] public byte[,] Cells { get; init; } = new byte[1, 1];""")]
    public void An_array_with_two_dimensions_is_reported(string member)
        => Assert.Contains(Run(member) is var result && result.CompilationErrors.Count == 0 ? result.GeneratorDiagnostics : [], d => d.Id is "LCGEN008" or "LCGEN001");

    [Fact]
    public void A_file_local_type_is_reported()
    {
        var result = Run("""[LeanNumeric("n")] public int N { get; init; }""", type: "file partial class Sample");
        AssertReported(result, "LCGEN010");
        Assert.Empty(result.GeneratedSources);
    }

    [Theory]
    [InlineData("part\\\"code")]
    [InlineData("back\\\\slash")]
    [InlineData("line\\u2028separator")]
    [InlineData("{brace}")]
    public void Any_field_name_compiles(string name)
        => AssertCompiles(Run($$"""
            [LeanString("{{name}} 1")] public required string Text { get; init; }
            [LeanString("{{name}} 2")] public required string[] Texts { get; init; }
            [LeanNumeric("{{name}} 3")] public int Number { get; init; }
            [LeanGeoPoint("{{name}} 4")] public LeanGeoLocation Point { get; init; }
            [LeanStored("{{name}} 5")] public required byte[] Bytes { get; init; }
            """));

    [Fact]
    public void A_vector_field_name_is_escaped()
        => Assert.Empty(Run("""[LeanVector("a\"b\\c", Dimension = 2)] public float[]? One { get; init; } [LeanVector("d\"e", Dimension = 2)] public required float[] Two { get; init; }""").CompilationErrors);

    [Theory]
    [InlineData("""[LeanNumeric("a")] public int Price { get; init; } [LeanString("b")] public string? Price__raw { get; init; }""")]
    [InlineData("""[LeanString("a")] public string[]? Tags { get; init; } [LeanString("b")] public string? Tags__present { get; init; }""")]
    public void Property_names_cannot_clash_with_generated_names(string members) => AssertCompiles(Run(members));

    [Theory]
    [InlineData("", "", "public required string Extra;")]
    [InlineData("public class Base { public required string Extra { get; init; } }", " : Base", "")]
    [InlineData("public class Base { public required string Extra; } public class Middle : Base { }", " : Middle", "")]
    public void A_required_member_that_is_not_mapped_is_reported(string before, string bases, string body)
        => AssertReported(Run("""[LeanString("id")] public string? Id { get; init; }""", before, "public partial class Sample" + bases, body), "LCGEN012");

    [Fact]
    public void A_constructor_that_sets_the_required_members_is_enough()
        => AssertCompiles(Run("""[LeanString("id")] public string? Id { get; init; }""",
            body: """public required string Extra; [SetsRequiredMembers] public Sample() => Extra = "x";"""));

    [Fact]
    public void An_unrelated_edit_does_not_generate_again()
    {
        const string source = """
            using Rowles.LeanCorpus.Mapping.Attributes;
            [LeanDocument] public partial class Sample { [LeanNumeric("n")] public int N { get; init; } [LeanVector("v", Dimension = 2)] public float[]? V { get; init; } }
            """;
        var first = GeneratorTestHarness.Run(source).Compilation;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest), cancellationToken: TestContext.Current.CancellationToken);
        var compilation = CSharpCompilation.Create("edit", [tree], first.References, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new LeanDocumentGenerator().AsSourceGenerator()],
            parseOptions: (CSharpParseOptions)tree.Options,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));
        driver = driver.RunGenerators(compilation, TestContext.Current.CancellationToken);

        // A comment moves every declaration, but changes nothing that is generated.
        var edited = tree.WithChangedText(Microsoft.CodeAnalysis.Text.SourceText.From("// A comment.\n" + source));
        driver = driver.RunGenerators(compilation.ReplaceSyntaxTree(tree, edited), TestContext.Current.CancellationToken);

        var output = driver.GetRunResult().Results.Single().TrackedOutputSteps
            .SelectMany(step => step.Value).SelectMany(step => step.Outputs).ToList();
        Assert.Contains(output, o => o.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged);
        Assert.Single(driver.GetRunResult().Diagnostics);
    }
}
