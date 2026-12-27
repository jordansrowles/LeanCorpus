using System.Reflection;

namespace Rowles.NativeABI.Tests;

public sealed partial class GeneratorTests
{
    [Fact]
    public void InitPropertiesAreReadOnly()
    {
        var result = Generate("""
            [assembly: NativeProject(typeof(Options), "test_options")]
            public class Options { public int Age { get; init; } }
            """);
        Assert.DoesNotContain("UnsafeAccessor", result.Source);
        Assert.Contains("get_age", result.Header);
    }

    [Theory]
    [InlineData("Missing")]
    [InlineData("Read")]
    public void ExplicitProjectionCannotDisappear(string name) =>
        Generate($$"""
            [assembly: NativeProject(typeof(Api), "test_api", Only = new[] { "{{name}}" })]
            public static class Api { public static decimal Read() => 1; }
            """, expected: "NABI001");

    [Fact]
    public void PartialFieldIsRejected()
    {
        var assembly = Load(Generate(Api + """
            internal static unsafe class Probe {
                [NativeExport("test_size")] internal static void Read(in Stats stats) {}
                public static int Run() {
                    Stats stats = new() { StructSize = 6 };
                    delegate* unmanaged[Cdecl]<Stats*, nint*, int> call = &Rowles.NativeABI.Runtime.NativeExports.test_size;
                    return call(&stats, null);
                }
            }
            """));
        Assert.Equal(1, assembly.GetType("Probe")!.GetMethod("Run")!.Invoke(null, null));
    }

    [Fact]
    public void FailedTupleLeavesNoOutputsOrResources()
    {
        var assembly = Load(Generate("""
            [assembly: NativeContract("test_pair", Owns = true)]
            [NativeHandle("test_ticket")] internal class Ticket : IDisposable {
                public static int Releases;
                public void Dispose() => Releases++;
            }
            internal static unsafe class Probe {
                [NativeExport("test_pair")] internal static (Ticket Ticket, string Good, string Bad) Make() => (new(), "hello", "\ud800");
                public static bool Run() {
                    nint ticket = 0;
                    Rowles.NativeABI.Runtime.NativeBuffer good = default, bad = default;
                    delegate* unmanaged[Cdecl]<nint*, Rowles.NativeABI.Runtime.NativeBuffer*, Rowles.NativeABI.Runtime.NativeBuffer*, nint*, int> call = &Rowles.NativeABI.Runtime.NativeExports.test_pair;
                    return call(&ticket, &good, &bad, null) != 0 && ticket == 0 && good.Data == null &&
                        Ticket.Releases == 1 && Rowles.NativeABI.Runtime.NativeHandles.Live == 0;
                }
            }
            """));
        Assert.True((bool)assembly.GetType("Probe")!.GetMethod("Run")!.Invoke(null, null)!);
    }

    [Fact]
    public void BorrowedHandlesIgnoreCustomRelease()
    {
        var assembly = Load(Generate("""
            [assembly: NativeProject(typeof(Ticket), "test_ticket", ClosedBy = "test_close")]
            public class Ticket {}
            internal static class Probe {
                [NativeExport("test_close")] internal static void Close(Ticket ticket) {}
                public static void Run() => Rowles.NativeABI.Runtime.NativeCommon.Free(
                    Rowles.NativeABI.Runtime.NativeHandles.Add(new Ticket(), false));
            }
            """));
        assembly.GetType("Probe")!.GetMethod("Run")!.Invoke(null, null);
    }

    [Fact]
    public void ListOfDisposablesNeedsAnotherOwner()
    {
        const string api = """
            [NativeHandle("test_ticket")] public class Ticket : IDisposable { public void Dispose() {} }
            [NativeHandle("test_plain")] public class Plain {}
            public static class Desk {
                [NativeExport("test_tickets")] public static Ticket[] Tickets() => [new()];
                [NativeExport("test_plains")] public static Plain[] Plains() => [new()];
            }
            """;
        Generate(api, expected: "NABI001");
        Generate("[assembly: NativeContract(\"test_tickets\", Owns = true)]\n" + api, expected: "NABI001");
        var borrowed = Generate("[assembly: NativeContract(\"test_tickets\", Owns = false)]\n" + api);
        Assert.Contains("borrowed items", Assert.Single(borrowed.Lock.Split('\n'), static line => line.StartsWith("test_tickets\t", StringComparison.Ordinal)));
        Assert.DoesNotContain("borrowed items", Assert.Single(borrowed.Lock.Split('\n'), static line => line.StartsWith("test_plains\t", StringComparison.Ordinal)));
    }

    [Fact]
    public void EnumAllocationStaysInRangeAndRejectsUnknownResults()
    {
        var original = Api.Replace("Diet { Plants, Meat, Both", "Diet : byte { Plants, Meat, Both = 255");
        var result = Generate(original.Replace("Both = 255", "Both = 3, Fish = 255"), Generate(original).Lock);
        var method = Load(result).GetType("Rowles.NativeABI.Runtime.NativeEnums")!.GetMethod("To_test_diet")!;
        Assert.IsType<ArgumentOutOfRangeException>(Assert.Throws<TargetInvocationException>(
            () => method.Invoke(null, [(byte)99])).InnerException);
    }

    [Fact]
    public void ReplacementPreservesOnlyTheDeclaredMethod()
    {
        const string api = """
            [assembly: NativeProject(typeof(Api), "test_api")]
            public static class Api { public static int Read(int n) => n; }
            """;
        const string adapter = """
            public static class Adapter {
                [NativeExport("test_api_read", Replaces = "Api.Read")]
                public static int Read(int n) => n;
            }
            """;
        var baseline = Generate(api).Lock;
        Assert.Equal(baseline, Generate(api + adapter, baseline).Lock);
        Generate(api + adapter.Replace("int Read", "long Read"), baseline, "NABI004");
    }

    [Fact]
    public void ReleaseAndExceptionRulesAreContracts()
    {
        Generate(Api.Replace("TimeoutException", "FormatException"), Original.Value.Lock, "NABI004");
        const string api = """
            [assembly: NativeProject(typeof(Ticket), "test_ticket", ClosedBy = "test_close")]
            public class Ticket {}
            public static class Adapter {
                [NativeExport("test_close")] public static void Close(Ticket ticket) {}
                [NativeExport("test_other")] public static void Other(Ticket ticket) {}
            }
            """;
        Generate(api.Replace("ClosedBy = \"test_close", "ClosedBy = \"test_other"), Generate(api).Lock, "NABI004");
    }

    [Fact]
    public void InstanceAdapterKeepsItsReceiverAndOtherOverloads()
    {
        const string api = """
            [assembly: NativeProject(typeof(Park), "test_park")]
            public class Park {
                public int Read() => 1;
                public int Read(int number) => number;
            }
            """;
        const string adapter = """
            public static class Adapter {
                [NativeExport("test_park_read", Replaces = "Park.Read")]
                public static int Read(Park self) => self.Read();
            }
            """;
        var baseline = Generate(api).Lock;
        Assert.Equal(baseline, Generate(api + adapter, baseline).Lock);
    }

    [Fact]
    public void GuidUsesNetworkByteOrder()
    {
        var id = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var value = Runtime.NativeGuid.From(id);
        Assert.Equal(0x00, value.Octet0);
        Assert.Equal(0x33, value.Octet3);
        Assert.Equal(0x44, value.Octet4);
        Assert.Equal(0xff, value.Octet15);
    }

    [Theory]
    [InlineData("int[]", "double[]")]
    [InlineData("ReadOnlyMemory<int>", "ReadOnlyMemory<double>")]
    public void BulkElementTypeIsLocked(string before, string after)
    {
        const string template = """
            public static class Api {
                [NativeExport("test_items")] public static ELEMENT Items() => default!;
            }
            """;
        var baseline = Generate(template.Replace("ELEMENT", before)).Lock;
        Generate(template.Replace("ELEMENT", after), baseline, "NABI004");
    }
}
