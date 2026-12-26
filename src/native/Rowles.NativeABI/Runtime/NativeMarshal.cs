#nullable enable
using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Rowles.NativeABI.Runtime;

[SuppressMessage("Security", "S6640:Unsafe code blocks should not be used",
    Justification = "C callers pass pointers. Each is checked for null and its length is range checked before it is read or written.")]
internal static unsafe class NativeMarshal
{
    internal static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);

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
    public static T ReadSized<T>(T* source, params ReadOnlySpan<int> ends) where T : unmanaged
    {
        T value = default;
        if (source == null) return value;
        uint size = *(uint*)source;
        CheckSized(source, nameof(source), ends);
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

    public static void CheckSized<T>(T* destination, string name, params ReadOnlySpan<int> ends) where T : unmanaged
    {
        if (destination == null) throw new ArgumentNullException(name);
        uint size = *(uint*)destination;
        if (size < sizeof(T) && !ends.Contains((int)size))
            throw new ArgumentException("struct_size must end at a field boundary.", name);
    }
}
