#nullable enable
using System;
using System.Threading;

namespace Rowles.NativeABI.Runtime;

internal sealed class HandleEntry(object target, bool owns)
{
    public object Target => target;
    public IDisposable? Owner = owns ? target as IDisposable : null;
    public int References = 1;

    public void Drop()
    {
        if (Interlocked.Decrement(ref References) == 0) Owner?.Dispose();
    }
}
