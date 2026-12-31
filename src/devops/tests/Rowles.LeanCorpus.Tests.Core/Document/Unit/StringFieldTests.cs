namespace Rowles.LeanCorpus.Tests.Core.Document;

/// <summary>
/// Unit tests for <see cref="StringField"/> construction and property values.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Document)]
public sealed class StringFieldTests
{
    [Fact(DisplayName = "StringField: Null Value Throws ArgumentNullException")]
    public void NullValue_ThrowsArgumentNullException()
        => Assert.Throws<ArgumentNullException>(() => new StringField("tag", null!));

    [Fact(DisplayName = "StringField: Stored False Sets IsStored False")]
    public void StoredFalse_SetsIsStoredFalse()
    {
        var f = new StringField("tag", "value", stored: false);
        Assert.False(f.IsStored);
    }

    [Fact(DisplayName = "StringField: FieldType Returns String")]
    public void FieldType_ReturnsString()
    {
        var f = new StringField("tag", "value");
        Assert.Equal(FieldType.String, f.FieldType);
    }

    [Fact(DisplayName = "StringField: IsIndexed Returns True")]
    public void IsIndexed_ReturnsTrue()
    {
        var f = new StringField("tag", "value");
        Assert.True(f.IsIndexed);
    }

    [Fact(DisplayName = "StringField: Default Constructor Stores Value")]
    public void DefaultConstructor_StoresValue()
    {
        var f = new StringField("category", "books");
        Assert.Equal("category", f.Name);
        Assert.Equal("books", f.Value);
        Assert.True(f.IsStored);
    }

    [Fact(DisplayName = "StringField: Doc values are left to the schema's field usage")]
    public void DocValues_AreLeftToTheSchemaFieldUsage()
    {
        var field = new StringField("tag", "value", stored: false, boost: 1.0f, FieldIndexOptions.DocsOnly);

        Assert.False(field.StoreDocValues);
        Assert.Equal(FieldIndexOptions.DocsOnly, field.IndexOptions);
    }
}
