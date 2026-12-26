#nullable enable
using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Rowles.NativeABI.Attributes;

namespace Rowles.NativeABI.Runtime;

/// <summary>Bytes owned by the library. Release with the buffer_free function.</summary>
[NativeStruct("~buffer")]
[SuppressMessage("Security", "S6640:Unsafe code blocks should not be used",
    Justification = "C callers read this struct, so it must hold a pointer. Every write stays inside the memory allocated here.")]
internal unsafe struct NativeBuffer
{
    public byte* Data;
    public nuint Len;

    public static NativeBuffer From(string? text)
    {
        if (text is null) return default;
        int length = NativeMarshal.Utf8.GetByteCount(text);
        var buffer = Allocate(length);
        NativeMarshal.Utf8.GetBytes(text, new Span<byte>(buffer.Data, length));
        return buffer;
    }

    public static NativeBuffer From(byte[]? bytes) => bytes is null ? default : From(bytes.AsSpan());

    public static NativeBuffer From(ReadOnlySpan<byte> bytes)
    {
        var buffer = Allocate(bytes.Length);
        bytes.CopyTo(new Span<byte>(buffer.Data, bytes.Length));
        return buffer;
    }

    /// <summary>Frees the bytes. An empty buffer is ignored.</summary>
    public void Free() => NativeMemory.Free(Data);

    // One extra zero byte lets C print text directly. The length never includes it.
    private static NativeBuffer Allocate(int length)
    {
        var data = (byte*)NativeMemory.Alloc((nuint)length + 1);
        data[length] = 0;
        return new NativeBuffer { Data = data, Len = (nuint)length };
    }
}
