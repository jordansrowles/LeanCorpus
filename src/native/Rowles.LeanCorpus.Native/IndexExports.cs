using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Json;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search;
using Rowles.NativeABI.Attributes;
using Rowles.NativeABI.Runtime;

namespace Rowles.LeanCorpus.Native;

internal static class IndexExports
{
    /// <summary>Opens or creates an index. The configuration may be null. Returns LC_STATUS_NOT_FOUND when there is no index to open.</summary>
    [NativeExport("lc_index_open", Replaces = "Rowles.LeanCorpus.Index.LeanCorpusIndexHandle.Open")]
    public static LeanCorpusIndexHandle Open(string path, LeanCorpusIndexCreation creation, LeanCorpusIndexOpenMode mode, IndexWriterConfig? config)
    {
        bool cannotCreate = creation == LeanCorpusIndexCreation.OpenExisting
            || creation == LeanCorpusIndexCreation.OpenOrCreate && mode == LeanCorpusIndexOpenMode.ReadOnly;
        // The engine reports an empty folder as invalid data, which would reach C as a corrupt index.
        if (cannotCreate && !LeanCorpusIndexHandle.Exists(path)) throw new FileNotFoundException($"There is no index at '{path}'.");
        return LeanCorpusIndexHandle.Open(path, new LeanCorpusIndexOpenOptions { Creation = creation, Mode = mode, WriterConfig = config });
    }

    /// <summary>Closes an index after its calls and searchers finish. Documents added since the last commit are lost. Returns LC_STATUS_TIMEOUT if they are still open, and then the call can be repeated. Any other result frees the handle, also when closing failed.</summary>
    [NativeExport("lc_index_close")]
    public static void Close(nint index, int timeoutMs)
    {
        var target = NativeHandles.Get<LeanCorpusIndexHandle>(index, nameof(index));
        using var timeout = new CancellationTokenSource();
        if (timeoutMs >= 0) timeout.CancelAfter(timeoutMs);
        try { target.CloseAsync(timeout.Token).AsTask().GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException("The index is still in use. Free its searchers and call lc_index_close again.");
        }
        catch
        {
            // A close happens once and would fail alike for every later call, so the handle could never be freed.
            Forget(index);
            throw;
        }
        Forget(index);
    }

    private static void Forget(nint index)
    {
        try { NativeHandles.Release(index, dispose: false); }
        catch (NativeHandleException) { /* Another thread that closed the index at the same time freed the handle. */ }
    }

    /// <summary>Adds one document.</summary>
    [NativeExport("lc_index_add")]
    public static void Add(LeanCorpusIndexHandle index, LeanDocument document)
    {
        using var operation = index.EnterOperation();
        operation.Writer.AddDocument(document);
    }

    /// <summary>Adds one JSON object per line. Strings no longer than exact_length are exact values, and the others are text. Added is stored on failure too: the documents before the bad line stay in the index.</summary>
    [NativeExport("lc_index_add_json_lines")]
    public static void AddJsonLines(LeanCorpusIndexHandle index, ReadOnlySpan<byte> json, int exactLength, [NativeProgress] out long added)
    {
        added = 0;
        var mapping = new JsonMappingOptions { StringFieldMaxLength = exactLength };
        using var operation = index.EnterOperation();
        foreach (var range in json.Split((byte)'\n'))
        {
            var line = json[range].Trim(" \r\t"u8);
            if (line.IsEmpty) continue;
            AddJsonLine(operation.Writer, line, mapping);
            added++;
        }
    }

    /// <summary>Adds a file of JSON lines in the background, with every string as text. Documents added before a failure or cancellation stay in the index.</summary>
    [NativeExport("lc_index_import_async")]
    public static Task<int> ImportAsync(LeanCorpusIndexHandle index, string path, CancellationToken cancel) => Task.Run(async () =>
    {
        int added = 0;
        var mapping = new JsonMappingOptions { StringFieldMaxLength = 0 };
        // Strict, so damaged text is an error, as it is for lc_index_add_json_lines, and is not replaced.
        await foreach (var line in File.ReadLinesAsync(path, new UTF8Encoding(false, throwOnInvalidBytes: true), cancel))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var operation = index.EnterOperation();
            AddJsonLine(operation.Writer, Encoding.UTF8.GetBytes(line), mapping);
            added++;
        }
        return added;
    }, cancel);

    private static void AddJsonLine(IndexWriter writer, ReadOnlySpan<byte> line, JsonMappingOptions mapping)
    {
        if (!Utf8.IsValid(line)) throw new JsonException("A line is not valid UTF-8.");
        var reader = new Utf8JsonReader(line);
        using var parsed = JsonDocument.ParseValue(ref reader);
        if (reader.Read()) throw new JsonException("A line holds more than one JSON value.");
        // The mapper would merge the objects of an array into one document.
        if (parsed.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("Every line must be a JSON object.");
        writer.AddDocument(JsonDocumentMapper.FromJson(parsed.RootElement, mapping));
    }

    /// <summary>Checks a background import without waiting. Returns its failure once it has failed.</summary>
    [NativeExport("lc_import_poll")]
    public static (bool Done, int Added) Poll(Task<int> import) =>
        import.IsCompleted ? (true, import.GetAwaiter().GetResult()) : (false, 0);

    /// <summary>Deletes the documents that match a query.</summary>
    [NativeExport("lc_index_delete")]
    public static void Delete(LeanCorpusIndexHandle index, Query query)
    {
        using var operation = index.EnterOperation();
        operation.Writer.DeleteDocuments(query);
    }

    /// <summary>Opens a searcher on the last refreshed commit.</summary>
    [NativeExport("lc_index_acquire_searcher", Replaces = "Rowles.LeanCorpus.Index.LeanCorpusIndexHandle.AcquireSearcher")]
    public static NativeSearcher AcquireSearcher(LeanCorpusIndexHandle index) => new(index.AcquireSearcher());

    [NativeExport("lc_field_analysers_new")]
    public static Dictionary<string, IAnalyser> NewAnalysers() => new(StringComparer.Ordinal);

    /// <summary>Keep the analyser alive while the configuration or index uses it. A field can be added once.</summary>
    [NativeExport("lc_field_analysers_add")]
    public static void AddAnalyser(Dictionary<string, IAnalyser> map, string field, IAnalyser analyser) => map.Add(field, analyser);

    [NativeExport("lc_field_analysers_get")]
    public static IAnalyser GetAnalyser(Dictionary<string, IAnalyser> map, string field) => map[field];
}
