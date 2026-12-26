using System.Text.Json;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Document.Json;

namespace Rowles.LeanCorpus.Tests.Core.Document;

/// <summary>
/// Contains unit tests for JSON Document Mapper.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Document)]
public sealed class JsonDocumentMapperTests
{
    [Fact(DisplayName = "Flat Object: Maps String And Numeric Fields")]
    public void FlatObject_MapsStringAndNumericFields()
    {
        var json = """{"name": "Alice", "age": 30}""";
        var doc = JsonDocumentMapper.FromJsonString(json);

        Assert.Equal(2, doc.Fields.Count);
        Assert.NotNull(doc.GetField("name"));
        Assert.NotNull(doc.GetField("age"));
        Assert.Equal("Alice", Assert.IsType<StringField>(doc.GetField("name")).Value);
        Assert.Equal(30, Assert.IsType<Int64Field>(doc.GetField("age")).Value);
    }

    [Fact(DisplayName = "Nested Object: Produces Prefixed Field Names")]
    public void NestedObject_ProducesPrefixedFieldNames()
    {
        AssertFields("""{"address": {"city": "London", "area": {"zip": "SW1A", "ward": {"name": "St James's"}}}}""", null,
            "address.city=London", "address.area.zip=SW1A", "address.area.ward.name=St James's");
    }

    [Fact(DisplayName = "Array: Produces Multi Valued Fields")]
    public void Array_ProducesMultiValuedFields()
    {
        AssertFields("""{"tags": ["red", "blue", "green"], "people": [{"name": "Ada"}, {"name": "Alan"}]}""", null,
            "tags=red", "tags=blue", "tags=green", "people.name=Ada", "people.name=Alan");
    }

    [Fact(DisplayName = "Boolean Values: Mapped As String Fields")]
    public void BooleanValues_MappedAsStringFields()
    {
        var json = """{"active": true, "deleted": false}""";
        var doc = JsonDocumentMapper.FromJsonString(json);

        var active = doc.GetField("active") as StringField;
        var deleted = doc.GetField("deleted") as StringField;
        Assert.NotNull(active);
        Assert.NotNull(deleted);
        Assert.Equal("true", active!.Value);
        Assert.Equal("false", deleted!.Value);
    }

    [Fact(DisplayName = "Null Values: Are Skipped")]
    public void NullValues_AreSkipped()
    {
        AssertFields("""{"name": "Alice", "bio": null, "tags": [null, "red", null], "address": {"city": null}}""", null,
            "name=Alice", "tags=red");
    }

    /// <summary>
    /// Verifies that JSON strings now default to StringField rather than TextField.
    /// </summary>
    [Fact(DisplayName = "Long Strings: Default To String Fields")]
    public void LongStrings_DefaultToStringFields()
    {
        var longText = new string('x', 100_000);
        var doc = JsonDocumentMapper.FromJsonString($$"""{"body": "{{longText}}"}""");

        Assert.Equal(longText, Assert.IsType<StringField>(doc.GetField("body")).Value);
    }

    [Fact(DisplayName = "Custom Separator: Used For Nested Names")]
    public void CustomSeparator_UsedForNestedNames()
    {
        AssertFields("""{"address": {"city": "London", "area": {"zip": "SW1A"}}}""", new JsonMappingOptions { FieldNameSeparator = "/" },
            "address/city=London", "address/area/zip=SW1A");
    }

    [Fact(DisplayName = "Empty Object: Returns Empty Document")]
    public void EmptyObject_ReturnsEmptyDocument()
    {
        var doc = JsonDocumentMapper.FromJsonString("{}");
        Assert.Empty(doc.Fields);
    }

    /// <summary>
    /// Verifies that large JSON integers are preserved as Int64Field.
    /// </summary>
    [Theory(DisplayName = "Large Integers: Preserved As Int64")]
    [InlineData(long.MaxValue)]
    [InlineData(long.MinValue)]
    [InlineData(-9007199254740993L)]
    [InlineData(0L)]
    public void LargeIntegers_PreservedAsInt64(long value)
    {
        var doc = JsonDocumentMapper.FromJsonString($$"""{"id": {{value}}}""");

        Assert.Equal(value, Assert.IsType<Int64Field>(doc.GetField("id")).Value);
    }

    /// <summary>
    /// Verifies that non-integer JSON numbers are mapped as NumericField.
    /// </summary>
    [Fact(DisplayName = "Floating Point Numbers: Mapped As NumericField")]
    public void FloatingPointNumbers_MappedAsNumericField()
    {
        var json = """{"score": 3.14}""";
        var doc = JsonDocumentMapper.FromJsonString(json);

        Assert.IsType<NumericField>(doc.GetField("score"));
    }

    /// <summary>
    /// Verifies that exceeding MaxDepth throws instead of silently dropping data.
    /// </summary>
    [Fact(DisplayName = "Max Depth Exceeded: Throws")]
    public void MaxDepthExceeded_Throws()
    {
        var json = """{"a": {"b": {"c": 1}}}""";

        Assert.NotNull(JsonDocumentMapper.FromJsonString(json, new JsonMappingOptions { MaxDepth = 3 }).GetField("a.b.c"));
        Assert.Throws<InvalidOperationException>(() => JsonDocumentMapper.FromJsonString(json, new JsonMappingOptions { MaxDepth = 2 }));
    }

    /// <summary>
    /// Verifies that invalid options are rejected on construction.
    /// </summary>
    [Fact(DisplayName = "Invalid Options: Rejected")]
    public void InvalidOptions_Rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new JsonMappingOptions { MaxDepth = -1 });
        Assert.Throws<ArgumentOutOfRangeException>(() => new JsonMappingOptions { StringFieldMaxLength = -1 });
        Assert.Throws<ArgumentNullException>(() => new JsonMappingOptions { FieldNameSeparator = null! });
    }

    private static void AssertFields(string json, JsonMappingOptions? options, params string[] expected)
        => Assert.Equal(expected, JsonDocumentMapper.FromJsonString(json, options).Fields
            .Select(static field => $"{field.Name}={Assert.IsType<StringField>(field).Value}"));
}
