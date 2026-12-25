using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

[assembly: NativeAbi.NativeContract("~list_get_object", Owns = false)]
[assembly: NativeAbi.NativeContract("~cancel_new", Owns = true)]

namespace NativeAbi;

/// <summary>
/// Handles given to C. A handle is a slot number and a generation, never an address, so a stale, freed or
/// invented handle is reported as an error instead of reaching another object or freed memory.
/// </summary>
internal static class NativeHandles
{
    private const int ChunkBits = 10, ChunkSize = 1 << ChunkBits, MaxChunks = 1 << 14;
    private struct Slot { public object? Target; public Hold? Hold; public uint Generation; }

    /// <summary>Counts the handle and the calls using it. The object is disposed when the last of them is finished.</summary>
    private sealed class Hold(IDisposable target)
    {
        private int _count = 1;
        private volatile bool _abandoned;

        public bool TryEnter()
        {
            int count = Volatile.Read(ref _count);
            while (count > 0)
            {
                int seen = Interlocked.CompareExchange(ref _count, count + 1, count);
                if (seen == count) return true;
                count = seen;
            }
            return false;
        }

        public void Abandon() => _abandoned = true;
        public void Exit() { if (Interlocked.Decrement(ref _count) == 0 && !_abandoned) target.Dispose(); }
    }

    [ThreadStatic] private static Hold?[]? t_held;
    [ThreadStatic] private static int t_count;

    /// <summary>Every export that reads handles calls this first, then <see cref="Unpin"/> with the result.</summary>
    public static int Mark() => t_count;

    /// <summary>Lets go of the handles read since the mark. Calls can nest when a callback calls back into the library.</summary>
    public static void Unpin(int mark)
    {
        while (t_count > mark)
        {
            var hold = t_held![--t_count]!;
            t_held[t_count] = null;
            // The free call has already returned, and the call that is ending did not fail, so nobody can be told.
            try { hold.Exit(); } catch (Exception) { }
        }
    }

    private static bool Keep(Hold hold)
    {
        if (!hold.TryEnter()) return false;
        var held = t_held ??= new Hold?[8];
        if (t_count == held.Length) { Array.Resize(ref held, t_count * 2); t_held = held; }
        held[t_count++] = hold;
        return true;
    }
    private static readonly Slot[]?[] Chunks = new Slot[]?[MaxChunks];
    private static readonly Stack<int> Free = new();
    private static readonly Lock Gate = new();
    private static int _next, _live;

    public static int Live => Volatile.Read(ref _live);

    public static nint Add(object? target, bool owns)
    {
        if (target is null) return 0;
        lock (Gate)
        {
            if (!Free.TryPop(out int index))
            {
                index = _next;
                if (index >> ChunkBits >= MaxChunks) throw new InvalidOperationException("Too many open handles.");
                Chunks[index >> ChunkBits] ??= new Slot[ChunkSize];
                _next++;
            }
            ref Slot slot = ref Chunks[index >> ChunkBits]![index & (ChunkSize - 1)];
            if (slot.Generation == 0) slot.Generation = 1;
            slot.Hold = owns && target is IDisposable disposable ? new Hold(disposable) : null;
            Volatile.Write(ref slot.Target, target);
            _live++;
            return (nint)(((ulong)slot.Generation << 32) | (uint)(index + 1));
        }
    }

    public static nint AddList<T>(IEnumerable<T>? items) =>
        items is null ? 0 : Add(new NativeList(items.Select(static item => (object?)item).ToArray()), true);

    private static bool TryRead(nint handle, out object? target, out Hold? hold)
    {
        target = null;
        hold = null;
        ulong bits = (ulong)handle;
        uint index = (uint)bits - 1, generation = (uint)(bits >> 32);
        if ((uint)bits == 0 || generation == 0 || index >> ChunkBits >= MaxChunks || Chunks[index >> ChunkBits] is not { } chunk) return false;
        ref Slot slot = ref chunk[index & (ChunkSize - 1)];
        // Read the target first: Release raises the generation before it clears or reuses the slot.
        target = Volatile.Read(ref slot.Target);
        hold = Volatile.Read(ref slot.Hold);
        return target is not null && Volatile.Read(ref slot.Generation) == generation;
    }

    public static T Get<T>(nint handle, string name)
    {
        if (handle == 0) throw new ArgumentNullException(name);
        if (!TryRead(handle, out var target, out var hold) || hold is not null && !Keep(hold))
            throw new NativeHandleException($"'{name}' is not an open handle. It may already have been freed.");
        return target is T typed ? typed : throw new NativeHandleException($"'{name}' is a {target!.GetType().Name}, not a {typeof(T).Name}.");
    }

    public static T? GetOptional<T>(nint handle, string name) where T : class => handle == 0 ? null : Get<T>(handle, name);

    /// <summary>Reads a handle without holding it.</summary>
    public static object? Peek(nint handle) => TryRead(handle, out var target, out _) ? target : null;

    /// <summary>Closes a handle at once. An owned object is disposed when the last call using it returns.</summary>
    public static void Release(nint handle, bool dispose)
    {
        if (handle == 0) return;
        Hold? hold;
        lock (Gate)
        {
            if (!TryRead(handle, out _, out hold)) throw new NativeHandleException("The handle is not open. It may already have been freed.");
            int index = (int)(uint)handle - 1;
            ref Slot slot = ref Chunks[index >> ChunkBits]![index & (ChunkSize - 1)];
            Volatile.Write(ref slot.Generation, slot.Generation == uint.MaxValue ? 1 : slot.Generation + 1);
            Volatile.Write(ref slot.Target, null);
            Volatile.Write(ref slot.Hold, null);
            Free.Push(index);
            _live--;
        }
        if (!dispose) hold?.Abandon();
        hold?.Exit();
    }
}

/// <summary>
/// Detects a forked child. The engine's file mappings do not exist there, so any call would crash or hang.
/// Linux wipes the marker page in the child, which costs one memory read per call instead of a system call.
/// </summary>
internal static unsafe class NativeProcess
{
    private static readonly byte* Marker = CreateMarker();

    public static bool Forked
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Marker != null && *Marker == 0;
    }

    private static byte* CreateMarker()
    {
        if (!OperatingSystem.IsLinux()) return null;
        const int readWrite = 3, privateAnonymous = 0x22, wipeOnFork = 18;
        nuint size = (nuint)Environment.SystemPageSize;
        void* page = mmap(null, size, readWrite, privateAnonymous, -1, 0);
        if ((nint)page == -1 || madvise(page, size, wipeOnFork) != 0) return null;
        *(byte*)page = 1;
        return (byte*)page;
    }

    [DllImport("libc")] private static extern void* mmap(void* address, nuint length, int protection, int flags, int file, nint offset);
    [DllImport("libc")] private static extern int madvise(void* address, nuint length, int advice);
}

internal sealed class NativeHandleException(string message) : Exception(message);

[NativeHandle("~list")]
internal sealed class NativeList(object?[] items) { public object?[] Items => items; }

[NativeHandle("~cancel")]
internal sealed class NativeCancel : IDisposable { public CancellationTokenSource Source { get; } = new(); public void Dispose() => Source.Dispose(); }

/// <summary>Bytes owned by the library. Release with the buffer_free function.</summary>
[NativeStruct("~buffer")]
internal unsafe struct NativeBuffer
{
    public byte* Data;
    public nuint Len;

    public static NativeBuffer From(string? text)
    {
        if (text is null) return default;
        int length = Encoding.UTF8.GetByteCount(text);
        var buffer = Allocate(length);
        Encoding.UTF8.GetBytes(text, new Span<byte>(buffer.Data, length));
        return buffer;
    }

    public static NativeBuffer From(byte[]? bytes) => bytes is null ? default : From(bytes.AsSpan());

    public static NativeBuffer From(ReadOnlySpan<byte> bytes)
    {
        var buffer = Allocate(bytes.Length);
        bytes.CopyTo(new Span<byte>(buffer.Data, bytes.Length));
        return buffer;
    }

    // One extra zero byte lets C print text directly. The length never includes it.
    private static NativeBuffer Allocate(int length)
    {
        var data = (byte*)NativeMemory.Alloc((nuint)length + 1);
        data[length] = 0;
        return new NativeBuffer { Data = data, Len = (nuint)length };
    }
}

/// <summary>Text passed in by the caller. A length of NTS means it ends with a zero byte.</summary>
[NativeStruct("~str")]
internal unsafe struct NativeString { public byte* Data; public nuint Len; }

internal static unsafe class NativeMarshal
{
    private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);

    public static string? OptionalString(byte* data, nuint length, string name) => data == null ? null : String(data, length, name);

    public static string String(byte* data, nuint length, string name)
    {
        if (data == null) throw new ArgumentNullException(name);
        var bytes = length == nuint.MaxValue ? MemoryMarshal.CreateReadOnlySpanFromNullTerminated(data) : new ReadOnlySpan<byte>(data, checked((int)length));
        try { return Utf8.GetString(bytes); }
        catch (DecoderFallbackException) { throw new ArgumentException("The text is not valid UTF-8.", name); }
    }

    public static Span<T> Span<T>(T* data, nuint count, string name) where T : unmanaged
    {
        if (data == null && count != 0) throw new ArgumentNullException(name);
        return new Span<T>(data, checked((int)count));
    }

    public static T[] Values<T>(T* data, nuint count, string name) where T : unmanaged => Span(data, count, name).ToArray();

    public static string[] Strings(NativeString* data, nuint count, string name)
    {
        var source = Span(data, count, name);
        var result = new string[source.Length];
        for (int i = 0; i < result.Length; i++) result[i] = String(source[i].Data, source[i].Len, name);
        return result;
    }

    public static T[] Handles<T>(nint* data, nuint count, string name)
    {
        var source = Span(data, count, name);
        var result = new T[source.Length];
        for (int i = 0; i < result.Length; i++) result[i] = NativeHandles.Get<T>(source[i], name);
        return result;
    }

    public static CancellationToken Token(nint handle) => handle == 0 ? default : NativeHandles.Get<NativeCancel>(handle, "cancel").Source.Token;

    /// <summary>Reads as many bytes as the caller's struct has; fields it does not know about stay zero.</summary>
    public static T ReadSized<T>(T* source) where T : unmanaged
    {
        T value = default;
        if (source == null) return value;
        uint size = *(uint*)source;
        if (size < sizeof(uint)) throw new ArgumentException("struct_size is not set.");
        // A newer caller may pass a larger struct, but only if every field this version cannot read is zero.
        for (uint i = (uint)sizeof(T); i < size; i++)
            if (((byte*)source)[i] != 0) throw new NotSupportedException("The caller set an option this version does not have.");
        Buffer.MemoryCopy(source, &value, sizeof(T), Math.Min(size, (uint)sizeof(T)));
        return value;
    }

    /// <summary>Fills as much of the caller's struct as it has room for, and records how much in struct_size.</summary>
    public static void WriteSized<T>(T* destination, T value) where T : unmanaged
    {
        uint size = Math.Min(*(uint*)destination, (uint)sizeof(T));
        *(uint*)&value = size;
        Buffer.MemoryCopy(&value, destination, size, size);
    }

    public static void CheckSized<T>(T* destination, string name) where T : unmanaged
    {
        if (destination == null) throw new ArgumentNullException(name);
        if (*(uint*)destination < sizeof(uint)) throw new ArgumentException("struct_size is not set.", name);
    }
}

[NativeHandle("~error")]
internal sealed class NativeError(Exception exception)
{
    public Exception Exception => exception;
    public NativeStatus Status { get; } = NativeErrors.Classify(exception);
}

internal enum NativeStatus
{
    Ok = 0, InvalidArgument = 1, InvalidHandle = 2, NotFound = 3, Io = 4, Corrupt = 5,
    Cancelled = 8, Closed = 9, Timeout = 10, Unsupported = 11, InvalidState = 12, OutOfMemory = 13, Forked = 14, Internal = 99
    // 100 and up belong to the library: see NativeStatusMap.
}

internal static unsafe class NativeErrors
{
    public static int Capture(Exception exception, nint* error)
    {
        try
        {
            if (error != null) *error = NativeHandles.Add(new NativeError(exception), true);
        }
        catch (Exception) { /* The status still reports the failure when the details cannot be stored. */ }
        return (int)Classify(exception);
    }

    public static NativeStatus Classify(Exception exception) => exception switch
    {
        NativeHandleException => NativeStatus.InvalidHandle,
        _ when NativeHooks.Classify(exception) is var mapped and not 0 => (NativeStatus)mapped,
        OperationCanceledException => NativeStatus.Cancelled,
        ObjectDisposedException => NativeStatus.Closed,
        TimeoutException => NativeStatus.Timeout,
        OutOfMemoryException => NativeStatus.OutOfMemory,
        NotSupportedException => NativeStatus.Unsupported,
        ArgumentException or OverflowException or System.Text.Json.JsonException => NativeStatus.InvalidArgument,
        FileNotFoundException or DirectoryNotFoundException => NativeStatus.NotFound,
        InvalidDataException => NativeStatus.Corrupt,
        IOException or UnauthorizedAccessException => NativeStatus.Io,
        InvalidOperationException => NativeStatus.InvalidState,
        _ => NativeStatus.Internal
    };
}

/// <summary>Filled in by the generator from the library's own attributes.</summary>
internal static partial class NativeHooks
{
    public static partial int Classify(Exception exception);
    public static partial string? ClosedBy(object target);
}

/// <summary>The calls every library needs.</summary>
internal static unsafe class NativeCommon
{
    /// <summary>Gets the number of handles that have not been freed. Use it in tests to find leaks.</summary>
    [NativeExport("~live_handles")] public static int LiveHandles() => NativeHandles.Live;

    /// <summary>Frees any handle. A null handle is ignored. Does not wait: calls already using it finish normally, and the object is released after the last one. Types that need an orderly shutdown refuse, and name the function to use.</summary>
    [NativeExport("~free")] public static void Free(nint handle)
    {
        if (handle != 0 && NativeHandles.Peek(handle) is { } target && NativeHooks.ClosedBy(target) is { } close)
            throw new InvalidOperationException($"Release this handle with {close}, which can report a failure.");
        NativeHandles.Release(handle, dispose: true);
    }

    /// <summary>Frees memory returned in a buffer.</summary>
    [NativeExport("~buffer_free")] public static void FreeBuffer(in NativeBuffer buffer) => NativeMemory.Free(buffer.Data);

    /// <summary>Gets the status an error was reported with.</summary>
    [NativeExport("~error_status")] public static NativeStatus ErrorStatus(NativeError failure) => failure.Status;
    /// <summary>Gets the message of an error.</summary>
    [NativeExport("~error_message")] public static string ErrorMessage(NativeError failure) => failure.Exception.Message;
    /// <summary>Gets the managed type and stack of an error, for bug reports.</summary>
    [NativeExport("~error_detail")] public static string ErrorDetail(NativeError failure) => failure.Exception.ToString();

    /// <summary>Creates a cancellation signal that any thread may trigger.</summary>
    [NativeExport("~cancel_new")] public static NativeCancel CancelNew() => new();
    /// <summary>Asks every call that was given this signal to stop.</summary>
    [NativeExport("~cancel_trigger")] public static void CancelTrigger(NativeCancel cancel) => cancel.Source.Cancel();

    [NativeExport("~list_count")] public static int ListCount(NativeList list) => list.Items.Length;
    [NativeExport("~list_get_object")] public static object? ListGetObject(NativeList list, int index) => list.Items[index];
    [NativeExport("~list_get_string")] public static string? ListGetString(NativeList list, int index) => (string?)list.Items[index];
}
