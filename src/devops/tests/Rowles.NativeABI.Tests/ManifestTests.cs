using Microsoft.CodeAnalysis;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;
using Rowles.NativeABI.Tool;
using Rowles.NativeABI.Tool.Review;

namespace Rowles.NativeABI.Tests;

public sealed partial class GeneratorTests
{
    private const string Surface = """
        [assembly: NativeProject(typeof(Park), "test_park", ClosedBy = "test_close")]
        public class Park {
            public int Count(int days) => days;
            public string Name => "Richmond";
        }
        public static class Operations {
            [NativeExport("test_close")] public static void Close(Park park) {}
            [NativeExport("test_time")] public static int Seconds(int minutes) => minutes * 60;
        }
        """;

    private static string Candidate(GeneratedLibrary library, params string[] symbols)
    {
        var text = library.Compilation.GetTypeByMetadataName("Rowles.NativeABI.Runtime.NativeABIText")!;
        var manifest = (string)((IFieldSymbol)text.GetMembers("Manifest").Single()).ConstantValue!;
        return ManifestFile.Select(manifest, "0.2.0", symbols);
    }

    private static readonly Lazy<string> Selected = new(() => Candidate(Generate(Surface), "test_park_count", "test_time"));

    [Fact]
    public void FrozenSelectionIncludesReleaseAndExcludesNewMembers()
    {
        var first = Generate(Surface, Selected.Value, frozen: true);
        var extra = Surface.Replace("public string Name", "public int Count() => 0; public string Name") +
            "class Other { [NativeExport(\"test_new\")] private static void Unsupported<T>() {} }";
        var second = Generate(extra, Selected.Value, frozen: true);
        Assert.Equal(Selected.Value, first.Lock);
        Assert.Equal(first.Source, second.Source);
        Assert.Contains("test_close(", second.Header);
        Assert.DoesNotContain("test_park_get_name", second.Header);
        Assert.DoesNotContain("test_new", second.Header);
        Assert.DoesNotContain("test_guid", second.Header);
        Assert.DoesNotContain("test_list_", second.Header);
        Assert.DoesNotContain("test_cancel_", second.Header);
        Assert.DoesNotContain("test_object", second.Header);
        Assert.Contains("test_abi_contract_hash", second.Header);
        Assert.Contains("test_library_version", second.Header);
        Assert.Contains("=> (0,2,0)", second.Source);
    }

    [Theory]
    [InlineData("class", "")]
    [InlineData("interface", "")]
    [InlineData("class", "public class Middle : Park {}")]
    public void FrozenDerivedHandleKeepsTheCloseFunctionOfItsBase(string kind, string middle)
    {
        string api = $$"""
            [assembly: NativeProject(typeof(Park), "test_park", ClosedBy = "test_close")]
            [assembly: NativeProject(typeof(Garden), "test_garden")]
            public {{kind}} Park {}
            {{middle}}
            public class Garden : {{(middle.Length > 0 ? "Middle" : "Park")}} {}
            public static class Operations { [NativeExport("test_close")] public static void Close(Park park) {} }
            """;
        var result = Generate(api, Candidate(Generate(api), "test_garden_new"), frozen: true);
        Assert.Contains("test_garden_new(", result.Header);
        Assert.Contains("test_close(", result.Header);
        Assert.Contains("global::Park => \"test_close\"", result.Source);
    }

    [Fact]
    public void FrozenWholeAssemblyIgnoresNewTypesAndUnsupportedMembers()
    {
        const string api = """
            [assembly: NativeProjectAssembly(typeof(Park))]
            public class Park { public int Read() => 1; }
            """;
        var manifest = Candidate(Generate(api), "test_park_read");
        var changed = api.Replace("public int Read", "public Park New() => this; public int Read") +
            "namespace Other { public class Park { public string Read() => \"new\"; } }";
        var result = Generate(changed, manifest, frozen: true);
        Assert.Equal(manifest, result.Lock);
        Assert.DoesNotContain("test_other_park", result.Header);
    }

    [Theory]
    [InlineData("NativeABIMode", "Unknown")]
    [InlineData("NativeABIExpectedVersion", "Unexpected ABI version")]
    [InlineData("NativeABIExpectedLibraryVersion", "Unexpected library version")]
    [InlineData("NativeABIExpectedHash", "Unexpected native contract hash")]
    public void ReleaseSettingsMustMatch(string setting, string message)
    {
        var result = Driver(Selected.Value).WithUpdatedAnalyzerConfigOptions(new FrozenOptions(setting))
            .RunGenerators(Compile(Surface), TestContext.Current.CancellationToken).GetRunResult();
        Assert.Contains(result.Diagnostics, d => d.Id == "NABI001" && d.GetMessage().Contains(message, StringComparison.Ordinal));
        Assert.Empty(result.GeneratedTrees);
    }

    [Fact]
    public void FrozenRejectsMultipleManifests()
    {
        var result = Driver(Selected.Value, frozen: true).AddAdditionalTexts([new Baseline(Selected.Value)])
            .RunGenerators(Compile(Surface), TestContext.Current.CancellationToken).GetRunResult();
        Assert.Contains(result.Diagnostics, d => d.Id == "NABI001" && d.GetMessage().Contains("multiple baselines", StringComparison.Ordinal));
        Assert.Empty(result.GeneratedTrees);
    }

    [Fact]
    public void FrozenRejectsSubstitutionAndIncompleteContracts()
    {
        Generate(Surface, null, "NABI001", frozen: true);
        Generate(Surface, Generate(Surface).Lock, "NABI001", frozen: true);
        Generate(Surface, Selected.Value.Replace("NativeABI\t1", "NativeABI\t9"), "NABI001", frozen: true);
        Generate(Surface, Selected.Value.Replace("\ttest\t", "\tother\t"), "NABI001", frozen: true);
        Generate(Surface, Selected.Value + Selected.Value.Split('\n')[1] + "\n", "NABI001", frozen: true);
        Generate(Surface.Replace("Seconds(", "Minutes("), Selected.Value, "NABI001", frozen: true);
        Generate(Surface.Replace("int days", "short days"), Selected.Value, "NABI003", frozen: true);
        var missing = string.Join("\n", Selected.Value.Split('\n').Where(row => !row.StartsWith("test_close\t", StringComparison.Ordinal)));
        Generate(Surface, missing, "NABI001", frozen: true);
        Assert.Throws<InvalidDataException>(() => ManifestFile.Select(Selected.Value, "0.1.0", "test_unknown"));
    }

    [Fact]
    public void ManagedRebindingIsSeparateFromNativeAndBehaviourChanges()
    {
        const string api = """
            [assembly: NativeProject(typeof(Api), "test_api")]
            public static class Api { public static int Read(int n) => n; }
            """;
        const string adapter = """
            public static class Adapter {
                [NativeExport("test_api_read", Replaces = "Api.Read")]
                public static int Read(int n) => Api.Read(n);
            }
            """;
        var before = Candidate(Generate(api), "--all");
        var rebound = Candidate(Generate(api + adapter, before), "--all");
        Assert.Equal("binding", Assert.Single(ManifestFile.Compare(before, rebound)).Category);
        Assert.Equal(rebound, Generate(api + adapter, rebound, frozen: true).Lock);
        var original = Generate(Surface, Selected.Value, frozen: true);
        var changed = Generate(Surface.Replace("* 60;", "* 60000;"), Selected.Value, frozen: true);
        Assert.Empty(ManifestFile.Compare(original.Lock, changed.Lock));
        var changes = SemanticLock.Changes(SemanticLock.Capture(Load(original)), SemanticLock.Capture(Load(changed)));
        Assert.Contains(changes, c => c.Exports.Contains("test_time"));
    }

    [Fact]
    public void SelectionIsDeterministicAndCannotOverwriteAcceptedFiles()
    {
        var original = Generate(Surface);
        Assert.Equal(Selected.Value, Candidate(original, "test_time", "test_park_count", "test_time"));
        using var directory = RepositoryTemporaryStorage.CreateDirectory("tests", "manifest-");
        string file = Path.Combine(directory.Path, "current.lock");
        ManifestFile.Create(file, Selected.Value);
        Assert.Throws<IOException>(() => ManifestFile.Create(file, Candidate(original, "--all")));
        Assert.Throws<InvalidDataException>(() => LockFile.Accept(file, Selected.Value, original.Lock));
        Assert.Equal(Selected.Value, File.ReadAllText(file));
    }

    [Fact]
    public void FrozenSelectionIncludesIndirectCollectionAndLayoutDependencies()
    {
        const string api = """
            public enum Colour { Red, Green }
            public static class View {
                [NativeExport("test_colours")] public static Colour[] Choose(Guid id, string[] names) => [];
            }
            """;
        var contract = Candidate(Generate(api), "test_col*");
        var result = Generate(api, contract, frozen: true);
        Assert.Contains("test_guid", result.Header);
        Assert.Contains("test_str", result.Header);
        Assert.Contains("test_colour", result.Header);
        Assert.Contains("test_list_copy_int", result.Header);
        Generate(api.Replace("Red, Green", "Red, Green, Blue"), contract, "NABI001", frozen: true);
    }

    [Fact]
    public void FrozenSelectionPinsTheClosedDeclaringType()
    {
        const string api = """
            [assembly: NativeProject(typeof(Box<int>), "test_box")]
            public static class Box<T> { public static int Size() => 1; }
            """;
        var contract = Candidate(Generate(api), "test_box_size");
        Assert.Equal(contract, Generate(api, contract, frozen: true).Lock);
        Generate(api.Replace("Box<int>", "Box<long>"), contract, "NABI003", frozen: true);
    }

    [Fact]
    public void ComparisonSeparatesExtensionsFromBreaks()
    {
        var first = Candidate(Original.Value, "test_feed");
        var next = Candidate(Generate(Api.Replace("Meat, Both", "Meat, Both, Fish")), "test_feed", "test_time");
        var changes = ManifestFile.Compare(first, next);
        Assert.Contains(changes, c => c.Category == "enum-review");
        Assert.Contains(changes, c => c.Category == "added" && c.Symbol == "test_time");
        Assert.Contains(ManifestFile.Compare(next, first), c => c.Category == "breaking");
        var layout = Api + "class Read { [NativeExport(\"test_show\")] internal static void Show(in Stats stats) {} }";
        var previous = Candidate(Generate(layout), "test_show");
        var grown = Candidate(Generate(layout.Replace("long Food;", "long Food; public long Water;")), "test_show");
        Assert.Equal("layout-review", Assert.Single(ManifestFile.Compare(previous, grown)).Category);
        Assert.Equal("breaking", Assert.Single(ManifestFile.Compare(grown, previous)).Category);
    }
}
