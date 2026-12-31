using BenchmarkDotNet.Attributes;
using Lucene.Net.Analysis.Standard;
using Lucene.Net.Documents;
using Lucene.Net.Util;
using Rowles.LeanCorpus.Store;
using LeanDocument = Rowles.LeanCorpus.Document.LeanDocument;
using LeanStringField = Rowles.LeanCorpus.Document.Fields.StringField;
using LeanTextField = Rowles.LeanCorpus.Document.Fields.TextField;
using LuceneMMapDirectory = Lucene.Net.Store.MMapDirectory;
using LuceneStringField = Lucene.Net.Documents.StringField;
using LuceneTextField = Lucene.Net.Documents.TextField;

namespace Rowles.LeanCorpus.Benchmarks;

[MemoryDiagnoser]
[HtmlExporter]
[JsonExporterAttribute.Full]
[MarkdownExporterAttribute.GitHub]
[RPlotExporter]
[KeepBenchmarkFiles]
[WarmupCount(2)]
[IterationCount(5)]
[InvocationCount(1)]
public class IndexingBenchmarks
{
    public static IEnumerable<int> DocCounts => BenchmarkData.GetDocCounts(BenchmarkData.DefaultDocCount);

    [ParamsSource(nameof(DocCounts))]
    public int DocumentCount { get; set; }

    [Params(IndexingWorkloadProfile.PostingsOnly, IndexingWorkloadProfile.StoredFields,
        IndexingWorkloadProfile.SortedDocValues)]
    public IndexingWorkloadProfile Profile { get; set; }

    private string[] _documents = [];
    private readonly List<string> _createdPaths = [];

    [GlobalSetup]
    public void Setup()
    {
        _documents = BenchmarkData.BuildDocuments(DocumentCount);
    }

    [IterationCleanup]
    public void IterationCleanup()
    {
        foreach (var path in _createdPaths)
            BenchmarkHelpers.DeleteDirectory(path);
        _createdPaths.Clear();
    }

    [Benchmark(Baseline = true)]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public int LeanCorpus_IndexDocuments()
    {
        var path = Path.Combine(BenchmarkHelpers.TempRoot, $"leancorpus-bench-index-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        _createdPaths.Add(path);

        using (var directory = new MMapDirectory(path))
        using (var writer = new Rowles.LeanCorpus.Index.Indexer.IndexWriter(
                   directory,
                   new Rowles.LeanCorpus.Index.Indexer.IndexWriterConfig
                   {
                       MaxBufferedDocs = 10_000,
                       RamBufferSizeMB = 256,
                       Schema = CreateLeanSchema()
                   }))
        {
            for (int i = 0; i < _documents.Length; i++)
            {
                var doc = new LeanDocument();
                AddLeanFields(doc, i, _documents[i]);
                writer.AddDocument(doc);
            }

            writer.Commit();
            return _documents.Length;
        }
    }

    [Benchmark]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public int LuceneNet_IndexDocuments()
    {
        var path = Path.Combine(BenchmarkHelpers.TempRoot, $"lucenenet-bench-index-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        _createdPaths.Add(path);

        using (var directory = new LuceneMMapDirectory(new DirectoryInfo(path)))
        using (var analyzer = new StandardAnalyzer(LuceneVersion.LUCENE_48))
        using (var writer = new Lucene.Net.Index.IndexWriter(
                   directory,
                   new Lucene.Net.Index.IndexWriterConfig(LuceneVersion.LUCENE_48, analyzer)))
        {
            for (int i = 0; i < _documents.Length; i++)
            {
                var doc = new Lucene.Net.Documents.Document();
                AddLuceneFields(doc, i, _documents[i]);
                writer.AddDocument(doc);
            }

            writer.Commit();
            return _documents.Length;
        }
    }

    /// <summary>The sorted doc values profile declares the identifier sortable, as Lucene.NET adds them.</summary>
    private Rowles.LeanCorpus.Index.Indexer.IndexSchema CreateLeanSchema()
    {
        var schema = new Rowles.LeanCorpus.Index.Indexer.IndexSchema();
        schema.Add(new Rowles.LeanCorpus.Index.Indexer.FieldMapping("id", Rowles.LeanCorpus.Document.Fields.FieldType.String)
        {
            IsStored = Profile == IndexingWorkloadProfile.StoredFields,
            Usage = Profile == IndexingWorkloadProfile.SortedDocValues
                ? Rowles.LeanCorpus.Index.Indexer.FieldUsage.Sort
                : Rowles.LeanCorpus.Index.Indexer.FieldUsage.None
        });
        return schema;
    }

    private void AddLeanFields(LeanDocument document, int id, string body)
    {
        bool stored = Profile == IndexingWorkloadProfile.StoredFields;
        document.Add(new LeanStringField("id", id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            stored));
        document.Add(new LeanTextField("body", body, stored));
    }

    private void AddLuceneFields(Lucene.Net.Documents.Document document, int id, string body)
    {
        var store = Profile == IndexingWorkloadProfile.StoredFields ? Field.Store.YES : Field.Store.NO;
        string identifier = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        document.Add(new LuceneStringField("id", identifier, store));
        document.Add(new LuceneTextField("body", body, store));
        if (Profile == IndexingWorkloadProfile.SortedDocValues)
            document.Add(new SortedDocValuesField("id", new BytesRef(identifier)));
    }

}

public enum IndexingWorkloadProfile
{
    PostingsOnly,
    StoredFields,
    SortedDocValues
}
