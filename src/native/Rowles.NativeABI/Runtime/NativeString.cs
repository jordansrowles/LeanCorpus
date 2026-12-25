#nullable enable
using Rowles.NativeABI.Attributes;

namespace Rowles.NativeABI.Runtime;

/// <summary>Text passed in by the caller. A length of NTS means it ends with a zero byte.</summary>
[NativeStruct("~str")]
internal unsafe struct NativeString
{
    public byte* Data;
    public nuint Len;
}
