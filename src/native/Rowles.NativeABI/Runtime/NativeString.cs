#nullable enable
using System.Diagnostics.CodeAnalysis;
using Rowles.NativeABI.Attributes;

namespace Rowles.NativeABI.Runtime;

/// <summary>Text passed in by the caller. A length of NTS means it ends with a zero byte.</summary>
[NativeStruct("~str")]
[SuppressMessage("Security", "S6640:Unsafe code blocks should not be used",
    Justification = "C callers fill this struct, so it must hold a pointer. NativeMarshal checks it before reading.")]
internal unsafe struct NativeString(byte* data, nuint length)
{
    public byte* Data = data;
    public nuint Len = length;
}
