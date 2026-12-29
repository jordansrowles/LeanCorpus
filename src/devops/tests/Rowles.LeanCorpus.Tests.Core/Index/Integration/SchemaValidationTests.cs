using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;

namespace Rowles.LeanCorpus.Tests.Core.Index;

/// <summary>
/// Contains unit tests for Schema Validation.
/// </summary>
[Category(TestCategory.Integration)]
[Area(TestArea.Index)]
public sealed class SchemaValidationTests
{
    /// <summary>
    /// Verifies the Validate: Required Field Missing Throws scenario.
    /// </summary>
    [Fact(DisplayName = "Validate: Required Field Missing Throws")]
    public void Validate_RequiredFieldMissing_Throws()
    {
        var schema = new IndexSchema()
            .Add(new FieldMapping("title", FieldType.Text) { IsRequired = true });

        var doc = new LeanDocument();
        doc.Add(new NumericField("price", 9.99));

        var ex = Assert.Throws<SchemaValidationException>(() => schema.Validate(doc));
        Assert.Contains("title", ex.Message);
    }

    /// <summary>
    /// Verifies the Validate: Wrong Field Type Throws scenario.
    /// </summary>
    [Fact(DisplayName = "Validate: Wrong Field Type Throws")]
    public void Validate_WrongFieldType_Throws()
    {
        var schema = new IndexSchema()
            .Add(new FieldMapping("price", FieldType.Numeric));

        var doc = new LeanDocument();
        doc.Add(new TextField("price", "not a number"));

        var ex = Assert.Throws<SchemaValidationException>(() => schema.Validate(doc));
        Assert.Contains("price", ex.Message);
        Assert.Contains("Numeric", ex.Message);
    }

    /// <summary>
    /// Verifies the Validate: Strict Mode Rejects Unknown Fields scenario.
    /// </summary>
    [Fact(DisplayName = "Validate: Strict Mode Rejects Unknown Fields")]
    public void Validate_StrictMode_RejectsUnknownFields()
    {
        var schema = new IndexSchema { StrictMode = true }
            .Add(new FieldMapping("title", FieldType.Text));

        var doc = new LeanDocument();
        doc.Add(new TextField("title", "hello"));
        doc.Add(new TextField("body", "world")); // not in schema

        var ex = Assert.Throws<SchemaValidationException>(() => schema.Validate(doc));
        Assert.Contains("body", ex.Message);
    }

    /// <summary>
    /// Verifies the Validate: Non Strict Mode Allows Unknown Fields scenario.
    /// </summary>
    [Fact(DisplayName = "Validate: Non Strict Mode Allows Unknown Fields")]
    public void Validate_NonStrictMode_AllowsUnknownFields()
    {
        var schema = new IndexSchema { StrictMode = false }
            .Add(new FieldMapping("title", FieldType.Text));

        var doc = new LeanDocument();
        doc.Add(new TextField("title", "hello"));
        doc.Add(new TextField("body", "world"));

        // Should not throw
        schema.Validate(doc);
    }

    /// <summary>
    /// Verifies the Validate: Correct Document Passes scenario.
    /// </summary>
    [Fact(DisplayName = "Validate: Correct Document Passes")]
    public void Validate_CorrectDocument_Passes()
    {
        var schema = new IndexSchema()
            .Add(new FieldMapping("title", FieldType.Text) { IsRequired = true })
            .Add(new FieldMapping("price", FieldType.Numeric));

        var doc = new LeanDocument();
        doc.Add(new TextField("title", "Widget"));
        doc.Add(new NumericField("price", 19.99));

        schema.Validate(doc); // no exception
    }

    [Fact]
    public void Validate_VectorDimension_IsAuthoritative()
    {
        var schema = new IndexSchema()
            .Add(new FieldMapping("embedding", FieldType.Vector) { VectorDimension = 3 });
        var document = new LeanDocument();
        document.Add(new VectorField("embedding", new float[] { 1, 2 }));

        var exception = Assert.Throws<SchemaValidationException>(() => schema.Validate(document));
        Assert.Contains("dimension 2", exception.Message, StringComparison.Ordinal);
        Assert.Contains("requires 3", exception.Message, StringComparison.Ordinal);
    }

    [Fact(DisplayName = "IndexWriter: Batch Paths Validate Schema Before Indexing")]
    public async Task IndexWriter_BatchPaths_ValidateSchemaBeforeIndexing()
    {
        using var directory = new Rowles.LeanCorpus.Store.MMapDirectory(RepositoryTemporaryStorage.NewPath("tests"));
        var ct = TestContext.Current.CancellationToken;
        var schema = new IndexSchema()
            .Add(new FieldMapping("title", FieldType.Text) { IsRequired = true });
        using var writer = new IndexWriter(directory, new IndexWriterConfig { Schema = schema });

        var valid = new LeanDocument();
        valid.Add(new TextField("title", "valid"));
        var invalid = new LeanDocument();
        invalid.Add(new StringField("id", "missing-title"));

        Assert.Throws<SchemaValidationException>(() => writer.AddDocuments([valid, invalid]));
        await Assert.ThrowsAsync<SchemaValidationException>(() => writer.AddDocumentsAsync([valid, invalid], TestContext.Current.CancellationToken).AsTask());
        Assert.Throws<SchemaValidationException>(() => writer.AddDocumentBlock([valid, invalid]));
        await Assert.ThrowsAsync<SchemaValidationException>(() => writer.AddDocumentBlockAsync([valid, invalid], TestContext.Current.CancellationToken).AsTask());
        Assert.Throws<SchemaValidationException>(() => writer.UpdateDocument("id", "1", invalid));
        // AddDocuments keeps the valid document before the refused one; the other ways keep nothing.
        var later = new LeanDocument();
        later.Add(new TextField("title", "later"));
        await writer.AddDocumentAsync(later, ct);
        await writer.CommitAsync(ct);
        using var searcher = new Rowles.LeanCorpus.Search.Searcher.IndexSearcher(directory);
        Assert.Equal((2, 1, 1), (searcher.Count(new MatchAllDocsQuery()), searcher.Count(new TermQuery("title", "valid")), searcher.Count(new TermQuery("title", "later"))));
    }
}
