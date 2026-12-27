using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.NativeABI.Attributes;

namespace Rowles.LeanCorpus.Native;

internal static class SearchExports
{
    /// <summary>Parses query text. The analyser may be null for the standard one.</summary>
    [NativeExport("lc_query_parse")]
    public static Query Parse(string defaultField, string text, IAnalyser? analyser) =>
        new QueryParser(defaultField, analyser ?? new StandardAnalyser(), QueryParserOptions.Default).Parse(text);

    /// <summary>Copies the best hits into the caller's array. Options and cancel may be null.</summary>
    [NativeExport("lc_searcher_search")]
    public static NativeSearchResult Search(NativeSearcher searcher, Query query, in NativeSearchOptions options, Span<NativeHit> hits, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        return Copy(searcher.Searcher.Search(query, hits.Length, options.ToManaged(cancel)), hits);
    }

    /// <summary>Copies the first hits in the order of the sort fields into the caller's array.</summary>
    [NativeExport("lc_searcher_search_sorted")]
    public static NativeSearchResult SearchSorted(NativeSearcher searcher, Query query, IReadOnlyList<SortField> sorts, in NativeSearchOptions options, Span<NativeHit> hits, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        return Copy(searcher.Searcher.Search(query, hits.Length, sorts, options.ToManaged(cancel)), hits);
    }

    /// <summary>Gets the engine's searcher, which has every other kind of search. Use it only while this searcher is open.</summary>
    [NativeExport("lc_searcher_get_index_searcher")]
    public static IndexSearcher GetIndexSearcher(NativeSearcher searcher) => searcher.Searcher;

    /// <summary>Counts matching documents.</summary>
    [NativeExport("lc_searcher_count")]
    public static int Count(NativeSearcher searcher, Query query) => searcher.Searcher.Count(query);

    /// <summary>Gets the commit that this searcher reads.</summary>
    [NativeExport("lc_searcher_generation")]
    public static int Generation(NativeSearcher searcher) => searcher.Generation;

    /// <summary>Gets the first stored value of a field, or a null buffer when the document has none.</summary>
    [NativeExport("lc_searcher_stored_value")]
    public static string? StoredValue(NativeSearcher searcher, int document, string field) =>
        searcher.Searcher.GetStoredFields(document, new HashSet<string> { field }).TryGetValue(field, out var values) && values.Count > 0 ? values[0] : null;

    /// <summary>Calls accept for each hit in order of score until it returns false. Returns how many it was given. It runs on this thread and is not kept.</summary>
    [NativeExport("lc_searcher_visit")]
    public static int Visit(NativeSearcher searcher, Query query, int limit, [NativeSynchronous] Func<int, float, bool> accept)
    {
        int given = 0;
        foreach (var hit in searcher.Searcher.Search(query, limit).ScoreDocs)
        {
            given++;
            if (!accept(hit.DocId, hit.Score)) break;
        }
        return given;
    }

    // Copied by name, so that a change to the engine's own struct cannot move what C reads.
    private static NativeSearchResult Copy(TopDocs found, Span<NativeHit> hits)
    {
        for (int i = 0; i < found.ScoreDocs.Length; i++)
            hits[i] = new NativeHit { DocId = found.ScoreDocs[i].DocId, Score = found.ScoreDocs[i].Score };
        return new NativeSearchResult { TotalHits = found.TotalHits, HitCount = found.ScoreDocs.Length, IsPartial = found.IsPartial ? 1 : 0 };
    }
}
