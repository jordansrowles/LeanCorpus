using Rowles.NativeABI.Attributes;

namespace Rowles.NativeABI.Tests.Zoo.Interop;

[NativeStruct("zoo_point")]
internal struct Point
{
    public int X;
    public int Y;
}
