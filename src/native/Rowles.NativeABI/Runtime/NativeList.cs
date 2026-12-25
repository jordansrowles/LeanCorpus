#nullable enable
using Rowles.NativeABI.Attributes;

namespace Rowles.NativeABI.Runtime;

[NativeHandle("~list")]
internal sealed class NativeList(object?[] items)
{
    public object?[] Items => items;
}
