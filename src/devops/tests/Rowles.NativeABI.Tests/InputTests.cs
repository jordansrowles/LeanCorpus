using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Rowles.NativeABI.Runtime;

namespace Rowles.NativeABI.Tests;

public sealed partial class GeneratorTests
{
    [Fact]
    public void RulesForBaseTypesCanComeFirst()
    {
        var assembly = Load(Generate("""
            [assembly: NativeStatusMap(typeof(System.IO.IOException), 100, "disk")]
            [assembly: NativeStatusMap(typeof(System.IO.EndOfStreamException), 101, "truncated")]
            [assembly: NativeProject(typeof(Ticket), "test_ticket", ClosedBy = "test_ticket_close")]
            [assembly: NativeProject(typeof(Season), "test_season", ClosedBy = "test_season_close")]
            public class Ticket { }
            public class Season : Ticket { }
            public static class Desk {
                [NativeExport("test_ticket_close")] public static void Close(Ticket ticket) { }
                [NativeExport("test_season_close")] public static void CloseSeason(Season season) { }
            }
            internal static class Probe {
                public static string Run() => string.Join(" ",
                    Rowles.NativeABI.Runtime.NativeHooks.Classify(new System.IO.IOException()),
                    Rowles.NativeABI.Runtime.NativeHooks.Classify(new System.IO.EndOfStreamException()),
                    Rowles.NativeABI.Runtime.NativeHooks.ClosedBy(new Ticket()),
                    Rowles.NativeABI.Runtime.NativeHooks.ClosedBy(new Season()));
            }
            """));
        Assert.Equal("100 101 test_ticket_close test_season_close", assembly.GetType("Probe")!.GetMethod("Run")!.Invoke(null, null));
    }

    [Fact]
    public void StaticMembersOfInterfacesAreLeftOut()
    {
        const string api = "public interface IShape { int Area(); static STATIC int Sides() BODY static int Unit() => 1; }";
        const string project = "[assembly: NativeProject(typeof(IShape), \"test_shape\")]\n";
        var result = Generate(project + api.Replace("STATIC", "virtual").Replace("BODY", "=> 0;"));
        Assert.Contains("test_shape_area", result.Header);
        Assert.Contains("test_shape_unit", result.Header);
        Assert.DoesNotContain("test_shape_sides", result.Header);

        // C# does not accept this one as a type argument, so no handle can hold it.
        var generic = api.Replace("STATIC", "abstract").Replace("BODY", ";");
        Generate(project + generic, expected: "NABI001");
        var whole = Generate("[assembly: NativeProjectAssembly(typeof(Garden))]\npublic class Garden { public int Beds => 4; }\n" + generic);
        Assert.Contains("test_garden_get_beds", whole.Header);
        Assert.DoesNotContain("shape", whole.Header);
    }

    [Fact]
    public void MissingArrayWithALengthIsRefused()
    {
        var assembly = Load(Generate("""
            internal static unsafe class Probe {
                [NativeExport("test_total")] internal static int Total(int[]? values, string? name) => (values?.Length ?? -1) * 10 + (name?.Length ?? -1);
                public static string Run() {
                    int none = 0;
                    delegate* unmanaged[Cdecl]<int*, nuint, byte*, nuint, int*, nint*, int> call = &Rowles.NativeABI.Runtime.NativeExports.test_total;
                    return string.Join(" ", call(null, 0, null, 0, &none, null), none, call(null, 0, null, nuint.MaxValue, &none, null),
                        call(null, 3, null, 0, &none, null), call(null, 0, null, 3, &none, null));
                }
            }
            """));
        Assert.Equal("0 -11 0 1 1", assembly.GetType("Probe")!.GetMethod("Run")!.Invoke(null, null));
    }

    [Fact]
    public void PackageTypesAreHiddenFromOtherProjects()
    {
        var library = Compile("[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"Wrapper\")] public class Garden { }").WithAssemblyName("Library");
        using var image = new MemoryStream();
        Assert.True(library.AddSyntaxTrees(Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("""
            namespace Rowles.NativeABI.Runtime;
            internal static partial class NativeHooks {
                public static partial int Classify(System.Exception exception) => 0;
                public static partial string? ClosedBy(object target) => null;
                internal static (int, int, int) AbiVersion => (0, 1, 0);
                internal const string ContractHash = "", LibraryVersion = "";
            }
            """, cancellationToken: TestContext.Current.CancellationToken)).Emit(image, cancellationToken: TestContext.Current.CancellationToken).Success);
        var wrapper = Compile("[assembly: NativeProject(typeof(Garden), \"test_garden\")]").WithAssemblyName("Wrapper")
            .AddReferences(Microsoft.CodeAnalysis.MetadataReference.CreateFromImage(image.ToArray()));
        Driver().RunGeneratorsAndUpdateCompilation(wrapper, out var compilation, out _, TestContext.Current.CancellationToken);
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken).Where(d => d.Severity >= Microsoft.CodeAnalysis.DiagnosticSeverity.Warning));
    }
}

public sealed class CallerMistakeTests
{
    [Theory]
    [InlineData(typeof(IndexOutOfRangeException), 1)]
    [InlineData(typeof(FormatException), 1)]
    [InlineData(typeof(KeyNotFoundException), 3)]
    [InlineData(typeof(InvalidCastException), 99)]
    public void MistakesHaveTheirOwnStatus(Type failure, int status) =>
        Assert.Equal(status, (int)NativeErrors.Classify((Exception)Activator.CreateInstance(failure)!));

    [Fact]
    public void ListsRefuseOtherTypesAndPositions()
    {
        var numbers = new NativeList(new[] { 1, 2 });
        Assert.Equal(2, NativeCommon.ListGetInt(numbers, 1));
        Assert.Equal("tea", NativeCommon.ListGetString(new NativeList(new[] { "tea" }), 0));
        Assert.Throws<IndexOutOfRangeException>(() => NativeCommon.ListGetInt(numbers, 2));
        Assert.Throws<IndexOutOfRangeException>(() => NativeCommon.ListGetObject(numbers, -1));
        Assert.Throws<ArgumentException>(() => NativeCommon.ListGetString(numbers, 0));
        // The runtime would take one for the other.
        Assert.Throws<ArgumentException>(() => NativeCommon.ListGetUint(numbers, 0));
        Assert.Throws<ArgumentException>(() => numbers.Copy(new uint[2].AsSpan()));
    }

    [Theory]
    [InlineData(65_537u)]
    [InlineData(uint.MaxValue)]
    [SuppressMessage("Security", "S6640:Unsafe code blocks should not be used", Justification = "The test passes a pointer to a local as a C caller does.")]
    public unsafe void StructSizeThatWasNeverSetIsRefused(uint size)
    {
        // The memory behind the size is a mapping of its own only by chance, so a wrong check would read past this value.
        ulong options = size;
        try { NativeMarshal.CheckSized(&options, "options"); }
        catch (ArgumentException) { return; }
        Assert.Fail("The size was accepted.");
    }
}
