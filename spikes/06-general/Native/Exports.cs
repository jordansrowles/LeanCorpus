using NativeAbi;
using Zoo;

[assembly: NativeLibrary("zoo")]
[assembly: NativeStatusMap(typeof(CageLockedException), 100, "cage_locked")]
[assembly: NativeProject(typeof(Animal), "zoo_animal")]
[assembly: NativeProject(typeof(Park), "zoo_park")]

namespace ZooNative;

/// <summary>A point that is passed in arrays, so it can never change.</summary>
[NativeStruct("zoo_point")] internal struct Point { public int X; public int Y; }

/// <summary>Size of the park. Set struct_size first.</summary>
[NativeStruct("zoo_stats", Sized = true)] internal struct Stats { public uint StructSize; public int Count; public long Food; }

internal static class Exports
{
    /// <summary>Measures a walk past every point.</summary>
    [NativeExport("zoo_walk")] public static double Walk(ReadOnlySpan<Point> path)
    {
        double total = 0;
        for (int i = 1; i < path.Length; i++) total += Math.Sqrt(Math.Pow(path[i].X - path[i - 1].X, 2) + Math.Pow(path[i].Y - path[i - 1].Y, 2));
        return total;
    }

    /// <summary>Gets the size of the park.</summary>
    [NativeExport("zoo_park_stats")] public static Stats ParkStats(Park park) => new() { Count = park.Summary().Count, Food = 7_000_000_000 };
}
