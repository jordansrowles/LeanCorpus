using Rowles.NativeABI.Attributes;

namespace Rowles.NativeABI.Example.Zoo.Interop;

[NativeStruct("zoo_point")]
internal struct Point
{
    public int X;
    public int Y;
}
