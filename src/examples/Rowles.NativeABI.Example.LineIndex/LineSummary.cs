using Rowles.NativeABI.Attributes;

namespace Rowles.NativeABI.Example.LineIndex;

/// <summary>The size of a file and its lines, in bytes. C callers set struct_size first, so that fields can be added later.</summary>
[NativeStruct("lines_summary", Sized = true)]
public struct LineSummary
{
    public uint StructSize;
    public int Lines;
    public long Bytes;
    public int LongestLine;
    public int LongestLineBytes;
}
