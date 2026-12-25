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
}
