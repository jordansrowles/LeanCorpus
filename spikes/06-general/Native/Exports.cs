using NativeAbi;
using Zoo;

[assembly: NativeLibrary("zoo")]
[assembly: NativeStatusMap(typeof(CageLockedException), 100, "cage_locked")]
[assembly: NativeProject(typeof(Animal), "zoo_animal")]
[assembly: NativeProject(typeof(Park), "zoo_park")]

[assembly: NativeProject(typeof(Box<int>), "zoo_int_box")]
[assembly: NativeProject(typeof(Ticket), "zoo_ticket")]
[assembly: NativeContract("zoo_ticket_alias", Owns = false)]
[assembly: NativeContract("zoo_ticket_get_fresh", Owns = true)]
[assembly: NativeProject(typeof(Feeding), "zoo_feed")]
[assembly: NativeContract("zoo_feed_duration", Meaning = "seconds")]
[assembly: NativeProject(typeof(Task<int>), "zoo_count", Only = [])]
[assembly: NativeContract("zoo_feed_count_async", Owns = false, Meaning = "free after completion")]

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

internal static class Adapters
{
    /// <summary>Invokes convert exactly once on this thread. Keep context alive until return.</summary>
    [NativeExport("zoo_apply_int")]
    public static int Apply(int value, [NativeSynchronous] Func<int, int> convert) => Feeding.Apply<int>(value, convert);

    /// <summary>Calls visit while the ticket is in use, then reports whether the ticket was closed meanwhile.</summary>
    [NativeExport("zoo_ticket_visit")]
    public static bool Visit(Ticket ticket, int value, [NativeSynchronous] Func<int, int> visit)
    {
        visit(value);
        return ticket.Closed;
    }

    /// <summary>Poll without blocking. Faults and cancellation use the usual status and error.</summary>
    [NativeExport("zoo_count_poll")]
    public static (bool Ready, int Count) Poll(Task<int> task) =>
        task.IsCompleted ? (true, task.GetAwaiter().GetResult()) : (false, 0);
}
