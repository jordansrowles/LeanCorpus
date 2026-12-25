using Rowles.NativeABI.Tool;
using Rowles.NativeABI.Tool.Review;
using System.Reflection;

namespace Rowles.NativeABI.Tests;

public sealed partial class GeneratorTests
{
    private const string Api = """
        [assembly: NativeContract("test_time", Meaning = "seconds")]
        [assembly: NativeContract("test_alias", Owns = false)]
        [assembly: NativeStatusMap(typeof(TimeoutException), 100, "late")]
        [NativeHandle("test_ticket")] internal class Ticket : IDisposable { public void Dispose() {} }
        public enum Diet { Plants, Meat, Both }
        [Flags] public enum Traits { Flies = 1, Swims = 2 }
        [NativeStruct("test_point")] internal struct Point { public int X; public int Y; }
        [NativeStruct("test_stats", Sized = true)] internal struct Stats { public uint StructSize; public int Count; public long Food; }
        internal static class Calls {
            [NativeExport("test_time")] public static int Duration(int portions = 3) => portions * 60;
            [NativeExport("test_alias")] public static Ticket Alias(Ticket item) => item;
            [NativeExport("test_read")] public static void Read(ref int amount) { amount = 1; }
            [NativeExport("test_feed")] public static int Feed(Diet diet, Traits traits, string? name) => diet == Diet.Both ? 1 : 0;
        }
        """;

    private static readonly Lazy<GeneratedLibrary> Original = new(() => Generate(Api));

    [Theory]
    [InlineData("test_read", "test_other", "NABI003")]
    [InlineData("ref int", "ref long", "NABI004")]
    [InlineData("ref int", "out int", "NABI004")]
    [InlineData("Owns = false", "Owns = true", "NABI004")]
    [InlineData("seconds", "minutes", "NABI004")]
    [InlineData("portions = 3", "portions = 4", "NABI004")]
    [InlineData("string?", "string", "NABI004")]
    [InlineData("Owns = false", "Meaning = \"alias\"", "NABI001")]
    [InlineData("test_alias\", Owns", "test_missing\", Owns", "NABI001")]
    [InlineData("100,", "101,", "NABI008")]
    [InlineData("Plants, Meat", "Plants", "NABI008")]
    [InlineData("enum Diet", "enum Diet : byte", "NABI008")]
    [InlineData("Plants, Meat", "Plants, Meat = 0", "NABI008")]
    [InlineData("Flies = 1", "Flies = 4", "NABI008")]
    [InlineData("[Flags]", "", "NABI008")]
    [InlineData("int Y;", "int Y; public int Z;", "NABI008")]
    [InlineData("int X; public int Y", "int Y; public int X", "NABI008")]
    [InlineData("int Count", "uint Count", "NABI008")]
    [InlineData("public long Food;", "", "NABI008")]
    [InlineData("int Count;", "int More; public int Count;", "NABI008")]
    [InlineData("long Food;", "long Food; public int Water;", "NABI007")]
    [InlineData("int X;", "bool X;", "NABI002")]
    [InlineData("int X;", "Diet X;", "NABI002")]
    [InlineData("ref int amount) { amount = 1;", "Stats[] values) {", "NABI001")]
    public void BreakingChangesFail(string before, string after, string error) =>
        Generate(Api.Replace(before, after), Original.Value.Lock, error);

    [Fact]
    public void InvalidBaselinesProduceDiagnostics()
    {
        Generate(Api, Original.Value.Lock.Replace("PLANTS=0", "PLANTS"), "NABI008");
        Generate(Api, Original.Value.Lock.Replace("enum int32_t PLANTS=0 MEAT=1 BOTH=2", "enum"), "NABI008");
    }

    [Fact]
    public void RenamingEnumTypedefFails() =>
        Generate(Api, Original.Value.Lock.Replace("test_diet\t", "test_food\t"), "NABI008");

    [Theory]
    [InlineData("Plants, Meat", "Plants, Fish, Meat", "NABI009")]
    [InlineData("Plants, Meat", "Meat, Plants", "NABI010")]
    [InlineData("Meat, Both", "Meat, Both, Fish", "NABI009")]
    [InlineData("Swims = 2", "Swims = 2, Bites = 4", "NABI009")]
    [InlineData("long Food;", "long Food; public long Water;", "NABI009")]
    public void CompatibleChangesWarn(string before, string after, string warning)
    {
        var output = Generate(Api.Replace(before, after), Original.Value.Lock);
        Assert.Contains(output.Diagnostics, d => d.Id == warning);
    }

    private static Assembly Load(GeneratedLibrary output)
    {
        using var stream = new MemoryStream();
        var result = output.Compilation.Emit(stream);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return Assembly.Load(stream.ToArray());
    }

    [Fact]
    public void AcceptanceKeepsPublishedValuesAndRejectsUnlockedRebuilds()
    {
        string updated = Api.Replace("Plants, Meat", "Plants, Fish, Meat");
        var candidate = Generate(updated, Original.Value.Lock);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(directory.FullName, "native-abi.lock");
            LockFile.Accept(path, "", Original.Value.Lock);
            Assert.Throws<InvalidDataException>(() => LockFile.Accept(path, "", Generate(updated).Lock));
            LockFile.Accept(path, Original.Value.Lock, candidate.Lock);
            var result = Generate(updated, File.ReadAllText(path));
            var conversion = Load(result).GetType("Rowles.NativeABI.Runtime.NativeEnums")!.GetMethod("From_test_diet")!;
            Assert.Equal("Both", conversion.Invoke(null, [2])!.ToString());
            Assert.Equal(candidate.Lock, result.Lock);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void ReviewDetectsUnitChangeBehindAnIdenticalContract()
    {
        var changed = Generate(Api.Replace("* 60;", "* 60000;"), Original.Value.Lock);
        Assert.Equal(Original.Value.Lock, changed.Lock);
        var before = SemanticLock.Capture(Load(Original.Value));
        var after = SemanticLock.Capture(Load(changed));
        Assert.Contains(SemanticLock.Changes(before, after), warning => warning.Method.Contains("Duration") && warning.Exports.Contains("test_time"));
    }
}
