namespace Rowles.LeanCorpus.Tests.Core.Foundation.Unit;

[Category(TestCategory.Unit)]
[Area(TestArea.Foundation)]
public sealed class TestMetadataContractTests
{
    [Fact]
    public void CategoryAttribute_exposes_a_single_typed_category_trait()
    {
        foreach (TestCategory value in Enum.GetValues<TestCategory>())
        {
            var attribute = new CategoryAttribute(value);

            Assert.Equal(value, attribute.Category);
            Assert.Equal([new KeyValuePair<string, string>("Category", Enum.GetName(value)!)], attribute.GetTraits());
        }
    }

    [Fact]
    public void AreaAttribute_exposes_a_typed_area_trait()
    {
        foreach (TestArea value in Enum.GetValues<TestArea>())
        {
            var attribute = new AreaAttribute(value);

            Assert.Equal(value, attribute.Area);
            Assert.Equal([new KeyValuePair<string, string>("Area", Enum.GetName(value)!)], attribute.GetTraits());
        }
    }

    [Fact]
    public void ScopeAttribute_exposes_a_typed_scope_trait()
    {
        foreach (TestScope value in Enum.GetValues<TestScope>())
        {
            var attribute = new ScopeAttribute(value);

            Assert.Equal(value, attribute.Scope);
            Assert.Equal([new KeyValuePair<string, string>("Scope", Enum.GetName(value)!)], attribute.GetTraits());
        }
    }
}
