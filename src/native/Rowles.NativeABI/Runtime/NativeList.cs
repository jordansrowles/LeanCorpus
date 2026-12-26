#nullable enable
using System;
using Rowles.NativeABI.Attributes;

namespace Rowles.NativeABI.Runtime;

[NativeHandle("~list")]
internal sealed class NativeList(Array items)
{
    public Array Items => items;

    public nuint Copy<T>(Span<T> destination)
    {
        if (items is not T[] values) throw new ArgumentException("List element type differs.");
        if (!values.AsSpan().TryCopyTo(destination)) throw new ArgumentException("Destination is too small.");
        return (nuint)values.Length;
    }
}
