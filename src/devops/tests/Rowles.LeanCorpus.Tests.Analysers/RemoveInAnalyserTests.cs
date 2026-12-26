using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Rowles.LeanCorpus.Analysers;

namespace Rowles.LeanCorpus.Tests.Analysers;

[Trait("Area", "Architecture")]
[Trait("Category", "Unit")]
public sealed class RemoveInAnalyserTests
{
    private static readonly ImmutableArray<MetadataReference> References =
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)).ToImmutableArray();
    private static readonly string AttributeSource = File.ReadAllText(Path.Combine(
        FindRoot(), "src/shared/Rowles.LeanCorpus.Annotations/RemoveInAttribute.cs"));
    private const string Declaration = """[Rowles.LeanCorpus.Annotations.RemoveIn("5.0.0")] public class Legacy { }""";

    [Theory]
    [InlineData("4.2.0", false)]
    [InlineData("4.99.99", false)]
    [InlineData("5", true)]
    [InlineData("5.0", true)]
    [InlineData("5.0.0", true)]
    [InlineData("5.0.1", true)]
    [InlineData("6.0.0", true)]
    [InlineData("5.0.0-preview.1", true)]
    [InlineData("5.0.0+commit", true)]
    [InlineData("4.2.0-preview.1+commit", false)]
    public async Task Deadline_uses_the_owning_numeric_release(string projectVersion, bool due)
    {
        var diagnostics = await Analyse(Declaration, projectVersion);
        if (!due)
        {
            Assert.Empty(diagnostics);
            return;
        }
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("LCDEP001", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("Legacy", diagnostic.GetMessage());
        Assert.Contains("5.0.0", diagnostic.GetMessage());
        Assert.Contains(projectVersion, diagnostic.GetMessage());
        Assert.True(diagnostic.Location.IsInSource);
    }

    [Theory]
    [InlineData("3")]
    [InlineData("3.0")]
    [InlineData("3.0.0")]
    public async Task Deadline_components_are_normalised(string deadline)
    {
        string source = Declaration.Replace("5.0.0", deadline);
        var diagnostic = Assert.Single(await Analyse(source, "3.0.0"));
        Assert.Equal("LCDEP001", diagnostic.Id);
        Assert.Contains("removal version is 3.0.0", diagnostic.GetMessage());
        Assert.Empty(await Analyse(source, "2.99.99"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("5.0.0-preview.1")]
    [InlineData("5.0.0+build")]
    [InlineData("1.2.3.4")]
    [InlineData("-1")]
    [InlineData("+1")]
    [InlineData("1..2")]
    [InlineData("1.")]
    [InlineData("1. 2")]
    [InlineData("2147483648")]
    [InlineData("release")]
    public async Task Invalid_deadlines_are_errors(string? deadline)
    {
        string argument = deadline is null ? "null!" : SymbolDisplay.FormatLiteral(deadline, quote: true);
        var diagnostics = await Analyse($"[Rowles.LeanCorpus.Annotations.RemoveIn({argument})] class Legacy {{ }}", "4.2.0");
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("LCDEP002", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("1.2.3.4")]
    [InlineData("-1")]
    public async Task Unresolved_project_version_is_one_error_only_when_annotations_exist(string? version)
    {
        var diagnostics = await Analyse(Declaration + Declaration.Replace("Legacy", "Other"), version);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal("LCDEP003", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal(Location.None, diagnostic.Location);
        Assert.Empty(await Analyse("class Current { }", version));
    }

    [Theory]
    [InlineData("class Legacy { }")]
    [InlineData("struct Legacy { }")]
    [InlineData("record Legacy;")]
    [InlineData("interface Legacy { }")]
    [InlineData("enum Legacy { Value }")]
    [InlineData("delegate void Legacy();")]
    [InlineData("class Container { MARK public Container() { } }")]
    [InlineData("class Container { MARK public void Legacy() { } }")]
    [InlineData("class Container { MARK public int Legacy { get; set; } }")]
    [InlineData("class Container { MARK public int this[int i] => i; }")]
    [InlineData("class Container { MARK public int Legacy = 0; }")]
    [InlineData("enum Container { MARK Legacy }")]
    [InlineData("class Container { MARK public event System.Action? Legacy; }")]
    [InlineData("class Container { MARK public static Container operator +(Container a, Container b) => a; }")]
    public async Task Supported_declaration_kinds_are_enforced(string source)
    {
        const string annotation = """[Rowles.LeanCorpus.Annotations.RemoveIn("5")]""";
        source = source.Contains("MARK", StringComparison.Ordinal) ? source.Replace("MARK", annotation) : annotation + source;
        Assert.Equal("LCDEP001", Assert.Single(await Analyse(source, "5.0.0")).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Partial_type_and_members_are_reported_once_each(bool annotateImplementation)
    {
        const string source = """
            using Rowles.LeanCorpus.Annotations;
            [RemoveIn("5")] partial class Legacy {
                DEFINITION partial void Old();
                DEFINITION public partial int Value { get; }
            }
            partial class Legacy {
                IMPLEMENTATION partial void Old() { }
                IMPLEMENTATION public partial int Value => 0;
            }
            """;
        string annotatedSource = source.Replace(annotateImplementation ? "IMPLEMENTATION" : "DEFINITION", "[RemoveIn(\"5\")]")
            .Replace(annotateImplementation ? "DEFINITION" : "IMPLEMENTATION", string.Empty);
        var diagnostics = await Analyse(annotatedSource, "5.0.0");
        Assert.Equal(["Legacy", "Old", "Value"], diagnostics.Select(NameAt).Order(StringComparer.Ordinal));
        Assert.All(diagnostics, diagnostic => Assert.Equal("LCDEP001", diagnostic.Id));
    }

    [Fact]
    public async Task Schedule_is_not_inherited_and_Obsolete_is_not_required()
    {
        Assert.Equal("Legacy", NameAt(Assert.Single(await Analyse(Declaration + "class Child : Legacy { public void Current() { } }", "5.0.0"))));
    }

    [Fact]
    public async Task Same_short_name_in_another_namespace_is_ignored()
    {
        const string source = """
            namespace Other {
                class RemoveInAttribute : System.Attribute { public RemoveInAttribute(string version) { } }
                [RemoveIn("1")] class Unrelated { }
            }
            """;
        Assert.Empty(await Analyse(source, "5.0.0"));
        // Beside a real annotation, only that one is reported.
        Assert.Contains("Legacy", Assert.Single(await Analyse(source + Declaration, "5.0.0")).GetMessage());
    }

    [Fact]
    public async Task Generated_declarations_are_ignored()
    {
        Assert.Single(await Analyse(Declaration, "5.0.0"));
        Assert.Empty(await Analyse("// <auto-generated/>\n" + Declaration, "5.0.0"));
        Assert.Empty(await Analyse("// <auto-generated/>\n" + Declaration, null));
    }

    private static async Task<ImmutableArray<Diagnostic>> Analyse(string source, string? version)
    {
        var compilation = CSharpCompilation.Create("RemovalFixture",
            [CSharpSyntaxTree.ParseText(AttributeSource, path: "RemoveInAttribute.cs"),
             CSharpSyntaxTree.ParseText(source, path: "Fixture.cs")], References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var options = new AnalyzerOptions([], new OptionsProvider(version));
        return await compilation.WithAnalyzers([new RemoveInAnalyser()], options).GetAnalyzerDiagnosticsAsync(TestContext.Current.CancellationToken);
    }

    private static string FindRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "src/Rowles.LeanCorpus.slnx")))
                return directory.FullName;
        throw new DirectoryNotFoundException("Could not locate the repository root.");
    }

    private sealed class OptionsProvider(string? version) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Options(version);
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => new Options(null);
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => new Options(null);
    }

    private sealed class Options(string? version) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value)
        {
            value = version ?? string.Empty;
            return key == "build_property.Version" && version is not null;
        }
    }

    /// <summary>The declaration whose attribute the diagnostic points at.</summary>
    private static string NameAt(Diagnostic diagnostic)
        => diagnostic.Location.SourceTree!.GetRoot().FindNode(diagnostic.Location.SourceSpan)
            .Ancestors().OfType<MemberDeclarationSyntax>().First() switch
        {
            BaseTypeDeclarationSyntax type => type.Identifier.ValueText,
            MethodDeclarationSyntax method => method.Identifier.ValueText,
            PropertyDeclarationSyntax property => property.Identifier.ValueText,
            var other => other.Kind().ToString()
        };
}
