using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.NativeABI.Attributes;

namespace Rowles.LeanCorpus.Native;

/// <summary>Search limits. Set struct_size to sizeof(lc_search_limits). Zero means the default.</summary>
[NativeStruct("lc_search_limits", Sized = true)]
internal struct NativeSearchOptions
{
    public uint StructSize;
    public int TimeoutMs;
    public long MaxResultBytes;

    public readonly SearchOptions ToManaged(CancellationToken cancel) => new()
    {
        Timeout = TimeoutMs > 0 ? TimeSpan.FromMilliseconds(TimeoutMs) : null,
        MaxResultBytes = MaxResultBytes > 0 ? MaxResultBytes : long.MaxValue,
        CancellationToken = cancel
    };
}
