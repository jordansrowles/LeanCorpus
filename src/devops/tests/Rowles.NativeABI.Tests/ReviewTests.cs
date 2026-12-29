using Rowles.NativeABI.Tool;
using Rowles.NativeABI.Tool.Review;

namespace Rowles.NativeABI.Tests;

public sealed partial class GeneratorTests
{
    [Fact]
    public void VerificationRequiresBothTheDeclaredAndPublishedContract()
    {
        var library = Original.Value;
        var names = SemanticLock.Exports(Load(library)).Keys.ToList();
        names.AddRange(["DotNetRuntimeDebugHeader", "DotNetRuntimeContractDescriptor", "BrotliDecoderDecompress", "_kBrotliPrefixCodeRanges"]);
        Assert.Empty(BinaryContract.Compare(names, library.Header, library.Lock));
        names.Remove("test_time");
        names.Add("test_surprise");
        var failures = BinaryContract.Compare(names, library.Header.Replace("test_read(", "test_other("), library.Lock);
        Assert.Contains("Missing symbol test_time", failures);
        Assert.Contains("Unexpected symbol test_surprise", failures);
        Assert.Contains(failures, message => message.StartsWith("Missing declaration int32_t test_read("));
    }

    [Fact]
    public void ReviewSeparatesChangedBodiesFromNewPaths()
    {
        var before = SemanticLock.Capture(Load(Original.Value));
        Assert.Contains(before.Keys, key => key.StartsWith("scope Example"));
        Assert.Contains(before.Keys, key => key.StartsWith("outside "));
        var after = new Dictionary<string, string>(before);
        var method = before.Keys.Single(key => key.Contains("::Int32 Duration(") && !key.StartsWith("outside "));
        after[method] += ",test_alias";
        Assert.Equal("reachability", Assert.Single(SemanticLock.Changes(before, after)).Kind);
        after[method] = "different\ttest_time";
        Assert.Equal("implementation", Assert.Single(SemanticLock.Changes(before, after)).Kind);
    }

    [Fact]
    public void GenericInterfaceDispatchReachesImplementation()
    {
        var result = Generate("""
            public interface IFeed { int Read<T>(T item); }
            public class Feed : IFeed { public int Read<T>(T item) => 42; }
            public static class Api {
                [NativeExport("test_read")] public static int Read() => ((IFeed)new Feed()).Read(5);
            }
            """);
        var snapshot = SemanticLock.Capture(Load(result));
        Assert.Contains(snapshot, row => row.Key.StartsWith("Example:Feed::") && row.Key.Contains("Read") && row.Value.Contains("?test_read"));
    }

    [Fact]
    public void UnboundedGenericExpansionIsReported()
    {
        var library = Load(Generate("""
            public static class Api {
                [NativeExport("test_run")] public static void Run() => Visit<int>(0);
                private static void Visit<T>(int n) { if (n > 0) Visit<T[]>(n - 1); }
            }
            """));
        Assert.Contains(SemanticLock.Capture(library).Keys, key => key.StartsWith("unresolved ") && key.Contains("Visit"));
    }

    [Fact]
    public void ReviewNoticesLayoutMetadataWithoutNewInstructions()
    {
        const string api = """
            [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 4)]
            public struct Pair { public int Id; public long Count; }
            public static class Api {
                [NativeExport("test_size")] public static unsafe int Size() => sizeof(Pair);
            }
            """;
        var before = SemanticLock.Capture(Load(Generate(api)));
        var after = SemanticLock.Capture(Load(Generate(api.Replace("Pack = 4", "Pack = 8"))));
        Assert.Contains(SemanticLock.Changes(before, after), change => change.Method.Contains("::Int32 Size("));
    }
}
