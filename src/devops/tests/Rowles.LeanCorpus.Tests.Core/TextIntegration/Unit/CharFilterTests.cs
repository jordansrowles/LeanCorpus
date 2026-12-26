using Rowles.LeanCorpus.Analysis.Filters;
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Store;

namespace Rowles.LeanCorpus.Tests.Core;

/// <summary>
/// Contains unit tests for Char Filter.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.TextIntegration)]
public class CharFilterTests : IDisposable
{
    private readonly string _dir;

    public CharFilterTests()
    {
        _dir = RepositoryTemporaryStorage.NewPath("tests", "charfilter_tests_");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }
        catch { }
    }

    /// <summary>
    /// Verifies the HTML Strip Char Filter: Removes Tags scenario.
    /// </summary>
    [Fact(DisplayName = "HTML Strip Char Filter: Removes Tags")]
    public void HtmlStripCharFilter_RemovesTags()
    {
        var filter = new HtmlStripCharFilter();
        // Each tag leaves a space, so that words around it stay apart.
        Assert.Equal(" Hello  world  ", filter.Filter("<p>Hello <b>world</b></p>").Text);
    }

    /// <summary>
    /// Verifies the HTML Strip Char Filter: Removes Entities scenario.
    /// </summary>
    [Fact(DisplayName = "HTML Strip Char Filter: Removes Entities")]
    public void HtmlStripCharFilter_RemovesEntities()
    {
        var filter = new HtmlStripCharFilter();
        Assert.Equal("rock & roll", filter.Filter("rock &amp; roll").Text);
        Assert.Equal("caf\u00E9", filter.Filter("caf&eacute;").Text);
    }

    /// <summary>
    /// Verifies the Pattern Replace Char Filter: Replaces Pattern scenario.
    /// </summary>
    [Fact(DisplayName = "Pattern Replace Char Filter: Replaces Pattern")]
    public void PatternReplaceCharFilter_ReplacesPattern()
    {
        var filter = new PatternReplaceCharFilter(@"\d+", "#");
        var result = filter.Filter("abc123def456".AsSpan()).Text;
        Assert.Equal("abc#def#", result);
    }

    /// <summary>
    /// Verifies the Mapping Char Filter: Maps Characters scenario.
    /// </summary>
    [Fact(DisplayName = "Mapping Char Filter: Maps Characters")]
    public void MappingCharFilter_MapsCharacters()
    {
        var mappings = new Dictionary<string, string>
        {
            ["\u201C"] = "\"", // left smart quote → straight
            ["\u201D"] = "\"", // right smart quote → straight
            ["\u2019"] = "'",  // right single smart quote → apostrophe
        };
        var filter = new MappingCharFilter(mappings);
        var result = filter.Filter("\u201CHello\u201D".AsSpan()).Text;
        Assert.Equal("\"Hello\"", result);
    }

    /// <summary>
    /// Verifies the Mapping Char Filter: No Mapping Returns Input scenario.
    /// </summary>
    [Fact(DisplayName = "Mapping Char Filter: No Mapping Returns Input")]
    public void MappingCharFilter_NoMapping_ReturnsInput()
    {
        var mappings = new Dictionary<string, string>();
        var filter = new MappingCharFilter(mappings);
        var result = filter.Filter("unchanged".AsSpan()).Text;
        Assert.Equal("unchanged", result);
    }

    /// <summary>
    /// Verifies the HTML Strip Char Filter: Integrated With Index Writer scenario.
    /// </summary>
    [Fact(DisplayName = "HTML Strip Char Filter: Integrated With Index Writer")]
    public void HtmlStripCharFilter_IntegratedWithIndexWriter()
    {
        string[] terms = IndexedTerms("<p title=\"hidden\">searchable <b>content</b> here</p>", new HtmlStripCharFilter());

        Assert.Equal(["searchable", "content", "here"], terms);
    }

    /// <summary>
    /// Verifies that indexed offsets after a length-changing char filter refer to the original field value.
    /// </summary>
    [Fact(DisplayName = "Char Filter: Indexed Offsets Refer To Original Field Value")]
    public void CharFilter_IndexedOffsetsReferToOriginalFieldValue()
    {
        var config = new IndexWriterConfig
        {
            CharFilters = [new PatternReplaceCharFilter(@"\d+", "")],
            StoreTermVectors = true
        };

        using (var writer = new IndexWriter(new MMapDirectory(_dir), config))
        {
            var doc = new LeanDocument();
            doc.Add(new TextField("body", "prefix123 target", stored: true, boost: 1.0f,
                indexOptions: FieldIndexOptions.DocsAndFreqsAndPositionsAndOffsets));
            writer.AddDocument(doc);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(new MMapDirectory(_dir));
        var reader = Assert.Single(searcher.GetSegmentReaders());
        var vector = reader.GetTermVectors(0)!["body"];
        Assert.Equal(["prefix", "target"], vector.Select(static entry => entry.Term));
        var target = Assert.Single(vector, static entry => entry.Term == "target");

        Assert.Equal([10], target.StartOffsets!);
        Assert.Equal([16], target.EndOffsets!);
    }

    /// <summary>
    /// Verifies the Pattern Replace: Integrated With Index Writer scenario.
    /// </summary>
    [Fact(DisplayName = "Pattern Replace: Integrated With Index Writer")]
    public void PatternReplace_IntegratedWithIndexWriter()
    {
        Assert.Equal(["helloworldtest"], IndexedTerms("hello-world_test", new PatternReplaceCharFilter(@"[_\-]", "")));
    }

    /// <summary>
    /// Verifies the Multiple Char Filters: Chained In Order scenario.
    /// </summary>
    [Fact(DisplayName = "Multiple Char Filters: Chained In Order")]
    public void MultipleCharFilters_ChainedInOrder()
    {
        ICharFilter strip = new HtmlStripCharFilter();
        ICharFilter bracket = new PatternReplaceCharFilter(@"\[(\w+)\]", "<$1>");
        const string text = "<em>item</em> [label]word";

        // The second filter writes a tag, which only a filter after it can remove.
        Assert.Equal(["item", "label", "word"], IndexedTerms(text, strip, bracket));
        Assert.Equal(["item", "word"], IndexedTerms(text, bracket, strip));
    }

    /// <summary>The words in the index of one document whose text goes through these filters.</summary>
    private string[] IndexedTerms(string text, params ICharFilter[] filters)
    {
        string path = Path.Combine(_dir, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        using var directory = new MMapDirectory(path);
        using (var writer = new IndexWriter(directory, new IndexWriterConfig { CharFilters = filters, StoreTermVectors = true }))
        {
            var document = new LeanDocument();
            document.Add(new TextField("body", text));
            writer.AddDocument(document);
            writer.Commit();
        }

        using var searcher = new IndexSearcher(directory);
        string[] terms = [.. Assert.Single(searcher.GetSegmentReaders()).GetTermVectors(0)!["body"].Select(static entry => entry.Term)];
        Assert.All(terms, term => Assert.Equal(1, searcher.Count(new TermQuery("body", term))));
        return terms;
    }
}
