#nullable enable
using System;
using System.Threading;

namespace Rowles.NativeABI.Runtime;

internal sealed class HandleEntry(object target, bool owns)
{
    public object Target => target;
    public bool Owns = owns;

    public static void DisposeTarget(object value)
    {
        if (value is IDisposable resource) resource.Dispose();
        else if (value is IAsyncDisposable asyncResource)
        {
            // A synchronous native caller cannot pump a captured context.
            System.Threading.Tasks.Task.Run(async () =>
                await asyncResource.DisposeAsync().ConfigureAwait(false)).GetAwaiter().GetResult();
        }
    }
    public int References = 1;

    public void Drop()
    {
        if (Interlocked.Decrement(ref References) == 0 && Owns) DisposeTarget(target);
    }
}
