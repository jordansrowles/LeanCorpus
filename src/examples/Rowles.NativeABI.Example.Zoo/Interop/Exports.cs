using Rowles.NativeABI.Attributes;
using Rowles.NativeABI.Example.Zoo.Model;

namespace Rowles.NativeABI.Example.Zoo.Interop;

internal static class Exports
{
    /// <summary>Measures a walk past every point.</summary>
    [NativeExport("zoo_walk")]
    public static double Walk(ReadOnlySpan<Point> path)
    {
        double total = 0;
        for (int i = 1; i < path.Length; i++) total += Math.Sqrt(Math.Pow((double)path[i].X - path[i - 1].X, 2) + Math.Pow((double)path[i].Y - path[i - 1].Y, 2));
        return total;
    }

    /// <summary>Gets the size of the park.</summary>
    [NativeExport("zoo_park_stats")]
    public static Stats ParkStats(Park park) => new() { Count = park.Summary().Count, Food = 7_000_000_000 };

    [NativeExport("zoo_identity")]
    public static Guid Identity(Guid id) => id;

    [NativeExport("zoo_interval")]
    public static TimeSpan Interval(TimeSpan elapsed) => elapsed;

    [NativeExport("zoo_diets")]
    public static Diet[] Diets(Diet[] items, ref Diet first, out Diet last)
    {
        first = items[0];
        last = items[^1];
        return items;
    }

    [NativeExport("zoo_weights")]
    public static ReadOnlyMemory<int> Weights() => new int[] { 17, 24 };

    [NativeExport("zoo_bytes")]
    public static ReadOnlySpan<byte> Bytes() => "bear"u8;

    [NativeExport("zoo_adjust")]
    public static double Adjust([NativeSynchronous] Func<double, nuint, double> scale) => scale(2.5, 4);

    [NativeExport("zoo_invalid_pair")]
    public static (Ticket Ticket, string Name) InvalidPair() => (new Ticket(), "\ud800");
}
