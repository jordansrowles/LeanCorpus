using Rowles.NativeABI.Attributes;
using Rowles.NativeABI.Example.Zoo.Model;

namespace Rowles.NativeABI.Example.Zoo.Interop;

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
