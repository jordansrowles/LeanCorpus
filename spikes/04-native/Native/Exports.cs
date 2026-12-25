using System.Buffers;
using System.Runtime.InteropServices;
using System.Text.Json;
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Json;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Search;
using Rowles.LeanCorpus.Search.Parsing;
using Rowles.LeanCorpus.Search.Scoring;
using Rowles.LeanCorpus.Search.Searcher;

namespace NativeAbi;

/// <summary>One matching document.</summary>
[NativeStruct("lc_hit")]
internal struct NativeHit { public int DocId; public float Score; }

/// <summary>Outcome of a search. Set struct_size first. The hits themselves go into the caller's array.</summary>
[NativeStruct("lc_search_result", Sized = true)]
internal struct NativeSearchResult { public uint StructSize; public int TotalHits; public int HitCount; public int IsPartial; }

/// <summary>Search limits. Set struct_size to sizeof(lc_search_options); zero means the default.</summary>
[NativeStruct("lc_search_options", Sized = true)]
internal struct NativeSearchOptions { public uint StructSize; public int TimeoutMs; public long MaxResultBytes; }

/// <summary>A point-in-time view of an index. Freeing it returns the engine's searcher lease.</summary>
[NativeHandle("lc_searcher")]
internal sealed class NativeSearcher(SearcherLease lease) : IDisposable
{
    private int _released;
    public IndexSearcher Searcher => Volatile.Read(ref _released) == 0 ? lease.Searcher : throw new ObjectDisposedException("lc_searcher");
    public int Generation => lease.CommitGeneration;
    public void Dispose() { if (Interlocked.Exchange(ref _released, 1) == 0) lease.Dispose(); }
}

/// <summary>Calls whose C shape differs from the managed one: bulk copies, ownership and shutdown.</summary>
internal static unsafe class Exports
{
    /// <summary>Gets the ABI version: major in the high 16 bits, minor in the low 16 bits.</summary>
    [NativeExport("lc_abi_version")] public static uint AbiVersion() => 0u << 16 | 2;

    /// <summary>
    /// Closes an index: refuses new work, then waits for running calls and open searchers. Returns LC_STATUS_TIMEOUT
    /// if they are still open after timeout_ms (-1 waits for ever); the handle stays valid and the call can be repeated.
    /// </summary>
    [NativeExport("lc_index_close")] public static void IndexClose(nint index, int timeoutMs)
    {
        var target = NativeHandles.Get<LeanCorpusIndexHandle>(index, "index");
        using var timeout = new CancellationTokenSource();
        if (timeoutMs >= 0) timeout.CancelAfter(timeoutMs);
        try { target.CloseAsync(timeout.Token).AsTask().GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { throw new TimeoutException("The index is still in use. Free its searchers and call lc_index_close again."); }
        NativeHandles.Release(index, dispose: false);
    }

    /// <summary>Opens or creates an index. Options may be null to open an existing one. Returns LC_STATUS_NOT_FOUND when there is no index to open, whether or not the folder exists.</summary>
    [NativeExport("lc_index_open", Replaces = "Rowles.LeanCorpus.Index.LeanCorpusIndexHandle.Open")]
    public static LeanCorpusIndexHandle IndexOpen(string path, LeanCorpusIndexOpenOptions? options)
    {
        var creation = options?.Creation ?? LeanCorpusIndexCreation.OpenExisting;
        bool cannotCreate = creation == LeanCorpusIndexCreation.OpenExisting
            || creation == LeanCorpusIndexCreation.OpenOrCreate && options!.Mode == LeanCorpusIndexOpenMode.ReadOnly;
        // The engine reports an empty folder as invalid data, which would reach C as a corrupt index.
        if (cannotCreate && !LeanCorpusIndexHandle.Exists(path)) throw new FileNotFoundException($"There is no index at '{path}'.");
        return LeanCorpusIndexHandle.Open(path, options);
    }

    /// <summary>Adds one document.</summary>
    [NativeExport("lc_index_add")] public static void IndexAdd(LeanCorpusIndexHandle index, LeanDocument document)
    {
        using var operation = index.EnterOperation();
        operation.Writer.AddDocument(document);
    }

    /// <summary>Adds many documents in one call: UTF-8 JSON objects separated by line breaks. Added is stored on failure too: the documents before the bad line stay in the index. Mapping may be null; by default the engine indexes strings as exact values, not as text.</summary>
    [NativeExport("lc_index_add_json_lines")] public static void IndexAddJsonLines(LeanCorpusIndexHandle index, ReadOnlySpan<byte> json, JsonMappingOptions? mapping, [NativeProgress] out long added)
    {
        added = 0;
        using var operation = index.EnterOperation();
        while (!json.IsEmpty)
        {
            int end = json.IndexOf((byte)'\n');
            var line = end < 0 ? json : json[..end];
            json = end < 0 ? default : json[(end + 1)..];
            if (line.Trim(" \r\t"u8).IsEmpty) continue;
            var reader = new Utf8JsonReader(line);
            using var parsed = JsonDocument.ParseValue(ref reader);
            operation.Writer.AddDocument(JsonDocumentMapper.FromJson(parsed.RootElement, mapping));
            added++;
        }
    }

    /// <summary>Deletes the documents that match a query.</summary>
    [NativeExport("lc_index_delete")] public static void IndexDelete(LeanCorpusIndexHandle index, Query query)
    {
        using var operation = index.EnterOperation();
        operation.Writer.DeleteDocuments(query);
    }

    /// <summary>Opens a searcher on the last refreshed commit.</summary>
    [NativeExport("lc_index_acquire_searcher")] public static NativeSearcher AcquireSearcher(LeanCorpusIndexHandle index) => new(index.AcquireSearcher());

    /// <summary>Parses query text. Analyser may be null for the standard analyser.</summary>
    [NativeExport("lc_query_parse")] public static Query QueryParse(string defaultField, string text, IAnalyser? analyser) =>
        new QueryParser(defaultField, analyser ?? new StandardAnalyser(), QueryParserOptions.Default).Parse(text);

    /// <summary>Runs a query and copies up to hits_count results into hits. Options and cancel may be null.</summary>
    [NativeExport("lc_searcher_search")]
    public static NativeSearchResult Search(NativeSearcher searcher, Query query, in NativeSearchOptions options, Span<NativeHit> hits, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        TopDocs found;
        if (options is { TimeoutMs: 0, MaxResultBytes: 0 }) found = searcher.Searcher.Search(query, hits.Length, cancel);
        else found = searcher.Searcher.Search(query, hits.Length, new SearchOptions
        {
            Timeout = options.TimeoutMs > 0 ? TimeSpan.FromMilliseconds(options.TimeoutMs) : null,
            MaxResultBytes = options.MaxResultBytes > 0 ? options.MaxResultBytes : long.MaxValue,
            CancellationToken = cancel
        });
        // Copied by name, so a change to the engine's ScoreDoc can never shift what C reads.
        for (int i = 0; i < found.ScoreDocs.Length; i++) hits[i] = new NativeHit { DocId = found.ScoreDocs[i].DocId, Score = found.ScoreDocs[i].Score };
        return new NativeSearchResult { TotalHits = found.TotalHits, HitCount = found.ScoreDocs.Length, IsPartial = found.IsPartial ? 1 : 0 };
    }

    /// <summary>Counts matching documents.</summary>
    [NativeExport("lc_searcher_count")] public static int Count(NativeSearcher searcher, Query query) => searcher.Searcher.Count(query);

    /// <summary>Gets the stored fields of many documents as UTF-8 JSON, one object per line. Fields may be null for all.</summary>
    [NativeExport("lc_searcher_fetch_json")]
    public static byte[] FetchJson(NativeSearcher searcher, ReadOnlySpan<int> documents, ISet<string>? fields)
    {
        var output = new ArrayBufferWriter<byte>(256 * Math.Max(1, documents.Length));
        using var json = new Utf8JsonWriter(output, new JsonWriterOptions { SkipValidation = true });
        foreach (int document in documents)
        {
            json.Reset(output);
            json.WriteStartObject();
            foreach (var (name, values) in searcher.Searcher.GetStoredFields(document, fields))
            {
                json.WriteStartArray(name);
                foreach (var value in values) json.WriteStringValue(value);
                json.WriteEndArray();
            }
            json.WriteEndObject();
            json.Flush();
            output.Write("\n"u8);
        }
        return output.WrittenSpan.ToArray();
    }

    /// <summary>Gets the first stored value of one field, or a null buffer when the document has none.</summary>
    [NativeExport("lc_searcher_stored_value")]
    public static string? StoredValue(NativeSearcher searcher, int document, string field) =>
        searcher.Searcher.GetStoredFields(document, new HashSet<string> { field }).TryGetValue(field, out var values) && values.Count > 0 ? values[0] : null;
}

internal static class Collections
{
    [NativeExport("lc_field_analysers_new")]
    public static Dictionary<string, IAnalyser> Create() => new(StringComparer.Ordinal);

    /// <summary>Keep the analyser alive while the configuration or writer uses it. Duplicate fields fail.</summary>
    [NativeExport("lc_field_analysers_add")]
    public static void Add(Dictionary<string, IAnalyser> map, string field, IAnalyser analyser) => map.Add(field, analyser);

    [NativeExport("lc_field_analysers_get")]
    public static IAnalyser Get(Dictionary<string, IAnalyser> map, string field) => map[field];

    [NativeExport("lc_searcher_suggest")]
    public static IReadOnlyList<(string, int)> Suggest(NativeSearcher searcher, string prefix, string field, int topN) =>
        searcher.Searcher.Suggest(prefix, field, topN);

    [NativeExport("lc_suggestions_count")]
    public static int Count(IReadOnlyList<(string, int)> suggestions) => suggestions.Count;

    /// <summary>Release the copied term with lc_buffer_free.</summary>
    [NativeExport("lc_suggestions_get")]
    public static (string Term, int DocFreq) Get(IReadOnlyList<(string, int)> suggestions, int index) => suggestions[index];
}
