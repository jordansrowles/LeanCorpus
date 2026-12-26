#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Rowles.NativeABI.Runtime;

internal static class NativeHandles
{
    private static readonly Dictionary<nint, HandleEntry> Entries = [];
    private static readonly Lock Gate = new();
    private static long _last;
    [ThreadStatic] private static Stack<HandleEntry>? t_held;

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
                Entries.Add(handle, new HandleEntry(target, owns));
                return handle;
            }
        }
        catch
        {
            if (owns) HandleEntry.DisposeTarget(target);
            throw;
        }
    }

    public static nint AddList<T>(IEnumerable<T>? items) =>
        items is null ? 0 : Add(new NativeList(items.ToArray()), true);

    public static T Get<T>(nint handle, string name)
    {
        if (handle == 0) throw new ArgumentNullException(name);
        lock (Gate)
        {
            if (!Entries.TryGetValue(handle, out var entry) || entry.Target is not T value)
                throw new NativeHandleException($"'{name}' is not an open handle of the required type.");
            if (entry.Owns && entry.Target is IDisposable or IAsyncDisposable)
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

    public static void Discard(object? target)
    {
        if (target == null) return;
        try { HandleEntry.DisposeTarget(target); }
        catch (Exception) { } // Continue releasing the remaining results.
    }

    public static void Rollback(nint handle)
    {
        try { Release(handle, dispose: true); }
        catch (Exception) { } // Preserve the marshalling failure.
    }

    public static void Release(nint handle, bool dispose, bool checkClose = false)
    {
        if (handle == 0) return;
        HandleEntry entry;
        lock (Gate)
        {
            if (!Entries.TryGetValue(handle, out entry!)) throw new NativeHandleException("The handle is not open.");
            if (checkClose && entry.Owns && NativeHooks.ClosedBy(entry.Target) is { } close)
                throw new InvalidOperationException($"Release this handle with {close}, which can report a failure.");
            Entries.Remove(handle);
            if (!dispose) entry.Owns = false;
        }
        entry.Drop();
    }
}
