using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;
using Rowles.LeanCorpus.Tests.Shared.Fixtures;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>The analyser of a schema mapping is used for its field, and recorded as the field's analysis.</summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class SchemaAnalyserTests : IClassFixture<TestDirectoryFixture>
{
    private readonly TestDirectoryFixture _fixture;

    public SchemaAnalyserTests(TestDirectoryFixture fixture) => _fixture = fixture;

    [Fact(DisplayName = "Schema: a mapping's analyser is used for its field")]
    public void Mapping_WithAnalyser_IsUsedForItsField()
    {
        using var directory = Directory("used");
        Write(directory, new IndexWriterConfig { Schema = KeywordTitle() });

        using var searcher = new IndexSearcher(directory);
        Assert.Equal(1, searcher.Count(new TermQuery("title", "Bath Spa")));
        Assert.Equal(0, searcher.Count(new TermQuery("title", "bath")));
        Assert.Equal(1, searcher.Count(new TermQuery("body", "bath")));
    }

    [Fact(DisplayName = "Schema: a field analyser of the writer wins over the mapping")]
    public void Mapping_WithAnalyser_YieldsToTheWritersFieldAnalyser()
    {
        using var directory = Directory("precedence");
        Write(directory, new IndexWriterConfig
        {
            Schema = KeywordTitle(),
            FieldAnalysers = new Dictionary<string, IAnalyser> { ["title"] = new StandardAnalyser() }
        });

        using var searcher = new IndexSearcher(directory);
        Assert.Equal(1, searcher.Count(new TermQuery("title", "bath")));
    }

    [Fact(DisplayName = "Schema: a mapping's analyser is recorded as the field's analysis")]
    public void Mapping_WithAnalyser_IsRecordedAsTheFieldsIdentity()
    {
        using var directory = Directory("recorded");
        Write(directory, new IndexWriterConfig { Schema = KeywordTitle() });

        var identities = IndexAnalysisIdentities.Read(directory);
        Assert.NotNull(identities);
        Assert.NotEqual(identities["body"], identities["title"]);
        Assert.Throws<AnalysisIdentityMismatchException>(() => new IndexWriter(directory, new IndexWriterConfig()));
        Write(directory, new IndexWriterConfig { Schema = KeywordTitle() });
    }

    private static IndexSchema KeywordTitle()
        => new IndexSchema()
            .Add(new FieldMapping("title", FieldType.Text) { Analyser = new KeywordAnalyser() })
            .Add(new FieldMapping("body", FieldType.Text));

    private static void Write(MMapDirectory directory, IndexWriterConfig config)
    {
        using var writer = new IndexWriter(directory, config);
        var document = new LeanDocument();
        document.Add(new TextField("title", "Bath Spa"));
        document.Add(new TextField("body", "Bath Spa"));
        writer.AddDocument(document);
        writer.Commit();
    }

    private MMapDirectory Directory(string name) => new(Path.Combine(_fixture.Path, "schema_analyser_" + name));
}
