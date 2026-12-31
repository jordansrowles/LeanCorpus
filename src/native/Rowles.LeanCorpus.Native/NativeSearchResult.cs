using Rowles.NativeABI.Attributes;

namespace Rowles.LeanCorpus.Native;

/// <summary>The outcome of a search. Set struct_size first. The hits go into the caller's array.</summary>
[NativeStruct("lc_search_result", Sized = true)]
internal struct NativeSearchResult
{
    public uint StructSize;
    public int TotalHits;
    public int HitCount;
    public int IsPartial;
}
