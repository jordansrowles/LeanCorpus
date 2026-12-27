using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.NativeABI.Attributes;

namespace Rowles.LeanCorpus.Native;

/// <summary>A view of an index at one commit. Freeing it returns the engine's lease.</summary>
[NativeHandle("lc_searcher")]
internal sealed class NativeSearcher(SearcherLease lease) : IDisposable
{
    public IndexSearcher Searcher => lease.Searcher;
    public int Generation => lease.CommitGeneration;
    public void Dispose() => lease.Dispose();
}
