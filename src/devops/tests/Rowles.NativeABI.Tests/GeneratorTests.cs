using System.Diagnostics;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Rowles.NativeABI.Generator;

namespace Rowles.NativeABI.Tests;

public sealed partial class GeneratorTests
{
    private static readonly MetadataReference[] References = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Where(path => Path.GetFileName(path).StartsWith("System.", StringComparison.Ordinal))
        .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

    private static CSharpCompilation Compile(string code)
    {
        var assembly = typeof(GeneratorTests).Assembly;
        var trees = assembly.GetManifestResourceNames().Where(n => n.EndsWith(".cs", StringComparison.Ordinal))
            .Select(n => CSharpSyntaxTree.ParseText(SourceText.From(assembly.GetManifestResourceStream(n)!)));
        return CSharpCompilation.Create("Example", trees.Append(CSharpSyntaxTree.ParseText(
            "using System; using Rowles.NativeABI.Attributes; [assembly: NativeLibrary(\"test\")]\n" + code)), References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, nullableContextOptions: NullableContextOptions.Enable));
    }

    private static GeneratorDriver Driver(string? baseline = null, bool frozen = false) => CSharpGeneratorDriver.Create(
        [new NativeABIGenerator().AsSourceGenerator()], additionalTexts: baseline is null ? [] : [new Baseline(baseline)],
        optionsProvider: frozen ? new FrozenOptions() : null, driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, true));

    private static GeneratedLibrary Generate(string source, string? baseline = null, string? expected = null, bool frozen = false)
    {
        var driver = Driver(baseline, frozen).RunGeneratorsAndUpdateCompilation(Compile(source), out var compilation, out var diagnostics);
        var errors = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error || d.Id == "CS8785").ToArray();
        if (expected == null)
        {
            Assert.Empty(errors);
            Assert.Empty(compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        }
        else Assert.Contains(errors, d => d.Id == expected);
        string Field(string name) => (string?)compilation.GetTypeByMetadataName("Rowles.NativeABI.Runtime.NativeABIText")?
            .GetMembers(name).OfType<IFieldSymbol>().Single().ConstantValue ?? "";
        return new(Field("Header"), Field("Lock"), string.Join("\n", driver.GetRunResult().GeneratedTrees),
            diagnostics.ToArray(), compilation);
    }

    [Fact]
    public void HeaderCompilesInBothLanguages()
    {
        var output = Generate("""
            public enum Bits : uint { High = 2147483648U }
            [NativeStruct("test_record")] internal struct Record { public int Union; }
            public static class Example {
                [NativeExport("test_remove")] public static Bits Remove(int delete, int friend) => Bits.High;
            }
            """);
        using var directory = RepositoryTemporaryStorage.CreateDirectory("tests", "native-header-");
        WindowsCompiler.Prepare();
        foreach (var (compiler, language, standard) in new[] { ("cc", "c", "c11"), ("c++", "c++", "c++17") })
        {
            string file = Path.Combine(directory.Path, language == "c" ? "check.c" : "check.cpp");
            File.WriteAllText(file, output.Header);
            var start = OperatingSystem.IsWindows()
                ? new ProcessStartInfo("cl", // NOSONAR: S4036, the developer environment decides which compiler this is.
                    $"/nologo /std:{standard} /WX /Zs")
                : new ProcessStartInfo(compiler, $"-x {language} -std={standard} -pedantic-errors -Werror -fsyntax-only");
            start.Arguments += $" \"{file}\"";
            start.RedirectStandardError = true;
            using var process = Process.Start(start)!;
            string errors = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, errors);
        }
    }

    [Fact]
    public void UnrelatedEditsReuseIdenticalOutput()
    {
        var input = Compile("class Other { int N => 1; }");
        var driver = Driver().RunGenerators(input, TestContext.Current.CancellationToken);
        var edited = input.AddSyntaxTrees(CSharpSyntaxTree.ParseText("class More { }", cancellationToken: TestContext.Current.CancellationToken));
        var result = driver.RunGenerators(edited, TestContext.Current.CancellationToken).GetRunResult();
        Assert.Equal(Driver().RunGenerators(edited, TestContext.Current.CancellationToken).GetRunResult().GeneratedTrees.Select(t => t.ToString()), result.GeneratedTrees.Select(t => t.ToString()));
        Assert.Equal(IncrementalStepRunReason.Unchanged, result.Results.Single().TrackedSteps["NativeExports"].Single().Outputs.Single().Reason);
    }

    [Fact]
    public void LockedOverloadRetainsItsNameAndReadOnlyTarget()
    {
        const string api = """
            [assembly: NativeProject(typeof(Api), "test_api")]
            public static class Api {
                public static int Read(ReadOnlySpan<int> values) => 1;
            }
            """;
        var first = Generate(api);
        var second = Generate(api.Replace("=> 1;", "=> 1; public static int Read(Span<int> values) => 2;"), first.Lock);
        Assert.Contains("test_api_read(const int32_t*", second.Header);
        Assert.Contains("(global::System.ReadOnlySpan<int>)", second.Source);
        Assert.Contains("MethodImplOptions.NoInlining", second.Source);
        Assert.Contains("try { if (global::Rowles.NativeABI.Runtime.NativeProcess.Forked)", second.Source);
    }

    [Fact]
    public void InheritedMethodsHaveIndependentLockEntries()
    {
        const string api = """
            [assembly: NativeProject(typeof(A), "test_a")]
            [assembly: NativeProject(typeof(B), "test_b")]
            public class Parent { public int Read() => 1; }
            public class A : Parent { }
            public class B : Parent { }
            """;
        var first = Generate(api);
        Assert.Contains("test_b_read", first.Header);
        Assert.Equal(first.Lock, Generate(api, first.Lock).Lock);
        Generate(api, first.Lock + first.Lock, "NABI001");
    }

    [Fact]
    public void RejectsMutableProjectionsAndInvalidNames()
    {
        Generate("[assembly: NativeProject(typeof(Counter), \"test_counter\")] public struct Counter { public int Count; }", expected: "NABI001");
        Generate("class Api { [NativeExport(\"delete\")] public static void Run() {} }", expected: "NABI001");
    }
}
