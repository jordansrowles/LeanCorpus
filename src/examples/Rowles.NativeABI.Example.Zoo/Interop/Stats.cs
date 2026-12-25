using Rowles.NativeABI.Attributes;

namespace Rowles.NativeABI.Example.Zoo.Interop;

[NativeStruct("zoo_stats", Sized = true)]
internal struct Stats
{
    public uint StructSize;
    public int Count;
    public long Food;
}
