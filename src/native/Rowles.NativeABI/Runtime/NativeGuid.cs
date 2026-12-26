using System;
using System.Diagnostics.CodeAnalysis;
using Rowles.NativeABI.Attributes;

namespace Rowles.NativeABI.Runtime;

[NativeStruct("~guid")]
[SuppressMessage("Security", "S6640:Unsafe code blocks should not be used",
    Justification = "C callers pass a pointer to this struct. Both spans cover exactly its 16 bytes.")]
internal unsafe struct NativeGuid
{
    public byte Octet0, Octet1, Octet2, Octet3, Octet4, Octet5, Octet6, Octet7, Octet8, Octet9, Octet10, Octet11, Octet12, Octet13, Octet14, Octet15;

    public static Guid Read(NativeGuid* value)
    {
        if (value == null) throw new ArgumentNullException(nameof(value));
        return new Guid(new ReadOnlySpan<byte>(value, 16), bigEndian: true);
    }

    public static NativeGuid From(Guid value)
    {
        NativeGuid result = default;
        value.TryWriteBytes(new Span<byte>(&result, 16), bigEndian: true, out _);
        return result;
    }
}
