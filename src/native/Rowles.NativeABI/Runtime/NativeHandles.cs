#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Rowles.NativeABI.Runtime;

internal static class NativeHandles
{
    private static readonly Dictionary<nint, Entry> Entries = [];
    private static readonly Lock Gate = new();
    private static long _last;
    [ThreadStatic] private static Stack<Entry>? t_held;

    private sealed class Entry(object target, bool owns)
    {
        public object Target => target;
        public IDisposable? Owner = owns ? target as IDisposable : null;
        public int References = 1;

        public void Drop()
        {
            if (Interlocked.Decrement(ref References) == 0) Owner?.Dispose();
        }
    }

    public static int Live { get { lock (Gate) return Entries.Count; } }
    public static int Mark() => t_held?.Count ?? 0;

    public static void Unpin(int mark)
    {
        while (t_held?.Count > mark)
        {
            // A deferred disposal failure cannot be returned to the caller that freed the handle.
            try { t_held.Pop().Drop(); } catch (Exception) { }
        }
    }

    public static nint Add(object? target, bool owns)
    {
        if (target is null) return 0;
        try
        {
            lock (Gate)
            {
                nint handle = checked((nint)(++_last));
                Entries.Add(handle, new Entry(target, owns));
                return handle;
            }
        }
        catch
        {
            if (owns && target is IDisposable disposable) disposable.Dispose();
            throw;
        }
    }

    public static nint AddList<T>(IEnumerable<T>? items) =>
        items is null ? 0 : Add(new NativeList(items.Cast<object?>().ToArray()), true);

    public static T Get<T>(nint handle, string name)
    {
        if (handle == 0) throw new ArgumentNullException(name);
        lock (Gate)
        {
            if (!Entries.TryGetValue(handle, out var entry) || entry.Target is not T value)
                throw new NativeHandleException($"'{name}' is not an open handle of the required type.");
            if (entry.Owner != null)
            {
                (t_held ??= new()).Push(entry);
                Interlocked.Increment(ref entry.References);
            }
            return value;
        }
    }

    public static T? GetOptional<T>(nint handle, string name) where T : class => handle == 0 ? null : Get<T>(handle, name);

    public static object? Peek(nint handle)
    {
        lock (Gate) return Entries.GetValueOrDefault(handle)?.Target;
    }

    public static void Release(nint handle, bool dispose)
    {
        if (handle == 0) return;
        Entry entry;
        lock (Gate)
        {
            if (!Entries.Remove(handle, out entry!)) throw new NativeHandleException("The handle is not open.");
            if (!dispose) entry.Owner = null;
        }
        entry.Drop();
    }
}
