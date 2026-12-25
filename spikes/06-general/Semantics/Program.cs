using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

// Keep the generated exports fixed. Replace only the separately compiled model under them.
var native = Path.GetFullPath(args[0]);
var source = File.ReadAllText(args[1]);
var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
    .Select(path => MetadataReference.CreateFromFile(path)).ToArray();

Assembly Variant(string model)
{
    const string imports = "global using System; global using System.Collections.Generic; global using System.Linq; " +
        "global using System.Threading; global using System.Threading.Tasks; " +
        "[assembly: System.Reflection.AssemblyVersion(\"1.0.0.0\")]\n";
    var compilation = CSharpCompilation.Create("Zoo", [CSharpSyntaxTree.ParseText(imports + model)], references,
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release,
            concurrentBuild: false, nullableContextOptions: NullableContextOptions.Enable));
    using var image = new MemoryStream();
    var result = compilation.Emit(image);
    if (!result.Success) throw new InvalidDataException(string.Join("\n", result.Diagnostics));
    image.Position = 0;
    var context = new AssemblyLoadContext(null);
    context.LoadFromStream(image);
    return context.LoadFromAssemblyPath(native);
}

static SortedDictionary<string, string> Scan(Assembly library) =>
    SemanticLock.Capture(library, AssemblyLoadContext.GetLoadContext(library)!.Assemblies.Single(a => a.GetName().Name == "Zoo"));

var actual = Assembly.LoadFrom(native);
Assembly.LoadFrom(Path.Combine(Path.GetDirectoryName(native)!, "Zoo.dll"));
var failures = Checks.Run(actual);
if (failures.Count != 0) throw new Exception("Built Zoo failed " + string.Join(", ", failures));
Console.WriteLine("Built Zoo behaviour passed");
var control = Variant(source);
var baseline = Scan(control);
if (Checks.Run(control).Count != 0) throw new Exception("Invalid mutation control");

int cases = 0;
void Case(string name, string old, string replacement, string affected, string failed, string? fixture = null)
{
    cases++;
    string original = fixture ?? source;
    var reference = baseline;
    if (fixture != null)
    {
        var before = Variant(original);
        if (Checks.Run(before).Count != 0) throw new Exception("Invalid fixture " + name);
        reference = Scan(before);
    }
    if (original.Split(old).Length != 2) throw new InvalidDataException("Ambiguous mutation " + name);
    var variant = Variant(original.Replace(old, replacement));
    var warnings = SemanticLock.Changes(reference, Scan(variant)).ToArray();
    var symbols = string.Join(",", warnings.SelectMany(w => w.Exports).Distinct().Order(StringComparer.Ordinal));
    var observed = string.Join(",", Checks.Run(variant));
    Console.WriteLine($"{name,-26} review [{symbols}]  failed checks [{observed}]");
    if (symbols != affected || observed != failed)
        throw new Exception($"Expected [{affected}] [{failed}]\n" + string.Join("\n", warnings.AsEnumerable()));
}

Case("seconds to milliseconds", "portions * 60", "portions * 60000", "zoo_feed_duration", "duration");
Case("initial value", "Closed { get; private set; }", "Closed { get; private set; } = true;", "zoo_ticket_get_fresh,zoo_ticket_new", "initial state,fresh state");
Case("comparison", "animals < 0", "animals < -1", "zoo_feed_divide", "invalid divisor");
Case("rounding", "food /= animals;", "food = (int)Math.Round((double)food / animals);", "zoo_feed_divide", "division");
Case("exception", "checked(portions", "unchecked(portions", "zoo_feed_duration", "overflow");
Case("shared dependency", "(_animals.Count,", "(_animals.Count + 1,", "zoo_park_stats,zoo_park_summary", "stats,summary");
Case("async continuation", "amount >= 0 ? amount", "amount >= 0 ? amount + 1", "zoo_feed_count_async", "async result");
Case("comment and spacing", "portions * 60", "portions /* seconds */  *  60", "", "");
Case("rename local", "a => a.Diet", "animal => animal.Diet", "", "");
Case("unrelated metadata", "public enum Diet", "public enum Padding { A, B }\npublic enum Diet", "", "");
Case("equivalent arithmetic", "portions * 60", "60 * portions", "", "");
Case("formerly missed input", "portions * 60", "portions == 7 ? 0 : portions * 60", "zoo_feed_duration", "duration");
Case("distant input", "portions * 60", "portions == 1234567 ? 0 : portions * 60", "zoo_feed_duration", "duration");
Case("negative input", "portions * 60", "portions == -79 ? 0 : portions * 60", "zoo_feed_duration", "duration");
Case("near overflow", "portions * 60", "portions == int.MaxValue / 60 + 1 ? 0 : portions * 60", "zoo_feed_duration", "overflow");
Case("swap and change constant", "portions * 60", "61 * portions", "zoo_feed_duration", "duration");
Case("swap and lose check", "checked(portions * 60)", "unchecked(60 * portions)", "zoo_feed_duration", "overflow");
Case("dispose via interface", "Dispose() => Closed = true", "Dispose() => Closed = false", "?zoo_free", "owner disposal");

var indirect = source.Replace("checked(portions * 60)", "ScaleRules.Current.Seconds(portions)") + """
    internal interface IScale { int Seconds(int n); }
    internal abstract class Scale : IScale { public abstract int Seconds(int n); }
    internal sealed class Minutes : Scale { public override int Seconds(int n) => checked(n * 60); }
    internal static class ScaleRules { public static IScale Current => new Minutes(); }
    """;
Case("interface implementation", "n * 60", "n * 59", "?zoo_feed_duration", "duration,overflow", indirect);
Case("virtual override", "n * 60", "n * 59", "?zoo_feed_duration", "duration,overflow",
    indirect.Replace("IScale Current", "Scale Current"));
Case("indirect literal", "n * 60", "n == 7654321 ? 0 : n * 60", "?zoo_feed_duration", "duration", indirect);
Case("unselected implementation", "n * 11", "n * 13", "?zoo_feed_duration", "",
    indirect + "internal sealed class Unused : Scale { public override int Seconds(int n) => n * 11; }");
var subtraction = source.Replace("checked(portions * 60)", "checked(Rules.Sub(portions, 0) * 60)") +
    "internal static class Rules { public static int Sub(int a, int b) => a - b; }";
Case("swapped subtraction", "a - b", "b - a", "zoo_feed_duration", "duration", subtraction);
var effects = source.Replace("checked(portions * 60)", "checked(portions * Rules.Factor(ref portions))") +
    "internal static class Rules { public static int Factor(ref int n) { n++; return 60; } }";
Case("side effect order", "portions * Rules.Factor(ref portions)", "Rules.Factor(ref portions) * portions",
    "zoo_feed_duration", "duration,overflow", effects);
Console.WriteLine($"All {cases} mutation expectations passed");

static unsafe class Checks
{
    private struct Stats { public uint Size; public int Count; public long Food; }

    // Enter through the generated unmanaged stubs. This exercises status mapping and copy-back
    // in the JIT process without publishing a native library for every mutation.
    public static List<string> Run(Assembly library)
    {
        var exports = SemanticLock.Exports(library);
        nint Entry(string symbol) => exports["zoo_" + symbol].MethodHandle.GetFunctionPointer();
        var failures = new List<string>();
        void Expect(bool ok, string check) { if (!ok) failures.Add(check); }
        void Require(int status) { if (status != 0) throw new Exception($"Unexpected status {status}"); }
        void Free(nint handle) => Require(((delegate* unmanaged[Cdecl]<nint, nint, int>)Entry("free"))(handle, 0));
        nint New(string symbol)
        {
            nint handle;
            Require(((delegate* unmanaged[Cdecl]<nint*, nint, int>)Entry(symbol))(&handle, 0));
            return handle;
        }

        int value;
        var duration = (delegate* unmanaged[Cdecl]<int, int*, nint, int>)Entry("feed_duration");
        // Use a wider independent oracle, including just inside and outside both overflow limits.
        // Reading literal operands adds probes for special cases beyond the fixed sample range.
        var model = AssemblyLoadContext.GetLoadContext(library)!.LoadFromAssemblyName(new AssemblyName("Zoo"));
        var literals = SemanticLock.IntegerLiterals(model.GetType("Zoo.Feeding")!.GetMethod("Duration")!);
        var inputs = new SortedSet<int>(Enumerable.Range(-32, 65));
        foreach (long centre in literals.Concat([int.MinValue, int.MinValue / 60, int.MaxValue / 60, int.MaxValue]))
            for (long x = centre - 1; x <= centre + 1; x++)
                if (x is >= int.MinValue and <= int.MaxValue) inputs.Add((int)x);
        bool valid = true, overflow = true;
        foreach (int input in inputs)
        {
            long seconds = 60L * input;
            value = 123;
            int status = duration(input, &value, 0);
            if (seconds is < int.MinValue or > int.MaxValue)
                overflow &= status == 1 && value == 123;
            else
                valid &= status == 0 && value == seconds;
        }
        Expect(valid, "duration");
        Expect(overflow, "overflow");
        var divide = (delegate* unmanaged[Cdecl]<int*, int, int*, nint, int>)Entry("feed_divide");
        int food = 17, remainder = 99;
        Expect(divide(&food, -1, &remainder, 0) == 1 && food == 17 && remainder == 99, "invalid divisor");
        food = 17;
        Expect(divide(&food, 3, &remainder, 0) == 0 && food == 5 && remainder == 2, "division");

        var ticket = New("ticket_new");
        byte closed;
        Require(((delegate* unmanaged[Cdecl]<nint, byte*, nint, int>)Entry("ticket_get_closed"))(ticket, &closed, 0));
        Expect(closed == 0, "initial state");
        nint fresh;
        Require(((delegate* unmanaged[Cdecl]<nint, nint*, nint, int>)Entry("ticket_get_fresh"))(ticket, &fresh, 0));
        Require(((delegate* unmanaged[Cdecl]<nint, byte*, nint, int>)Entry("ticket_get_closed"))(fresh, &closed, 0));
        Expect(closed == 0, "fresh state");
        nint alias;
        Require(((delegate* unmanaged[Cdecl]<nint, nint*, nint, int>)Entry("ticket_alias"))(fresh, &alias, 0));
        Free(fresh);
        // Only this fixture allows observing the disposal flag after the owner closes.
        Require(((delegate* unmanaged[Cdecl]<nint, byte*, nint, int>)Entry("ticket_get_closed"))(alias, &closed, 0));
        Expect(closed == 1, "owner disposal");
        Free(alias);
        Free(ticket);

        var park = New("park_new");
        Stats stats = new() { Size = (uint)sizeof(Stats) };
        Require(((delegate* unmanaged[Cdecl]<nint, Stats*, nint, int>)Entry("park_stats"))(park, &stats, 0));
        Expect(stats.Count == 0, "stats");
        nint* buffer = stackalloc nint[2];
        Require(((delegate* unmanaged[Cdecl]<nint, int*, nint*, nint, int>)Entry("park_summary"))(park, &value, buffer, 0));
        Expect(value == 0, "summary");
        Require(((delegate* unmanaged[Cdecl]<nint*, nint, int>)Entry("buffer_free"))(buffer, 0));
        Free(park);

        nint task;
        Require(((delegate* unmanaged[Cdecl]<int, nint, nint*, nint, int>)Entry("feed_count_async"))(42, 0, &task, 0));
        var poll = (delegate* unmanaged[Cdecl]<nint, byte*, int*, nint, int>)Entry("count_poll");
        byte ready;
        long deadline = Environment.TickCount64 + 5000;
        do
        {
            Thread.Sleep(2);
            Require(poll(task, &ready, &value, 0));
            if (Environment.TickCount64 > deadline) throw new TimeoutException();
        } while (ready == 0);
        Expect(value == 42, "async result");
        Free(task);
        Require(((delegate* unmanaged[Cdecl]<int*, nint, int>)Entry("live_handles"))(&value, 0));
        Expect(value == 0, "handle leak");
        GC.KeepAlive(library);
        return failures;
    }
}
