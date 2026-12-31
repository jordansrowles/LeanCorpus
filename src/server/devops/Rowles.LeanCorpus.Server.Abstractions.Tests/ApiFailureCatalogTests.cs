using System.Reflection;
using System.Text.RegularExpressions;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

namespace Rowles.LeanCorpus.Server.Abstractions.Tests;

/// <summary>Every failure code has one definition that both transports and the documentation can rely on.</summary>
public sealed partial class ApiFailureCatalogTests
{
    [GeneratedRegex("^[a-z]+(_[a-z]+)*$")]
    private static partial Regex CodePattern();

    [Fact]
    public void Catalogue_DefinesEveryNamedCodeOnce()
    {
        string[] named = [.. typeof(ApiFailureCodes).GetFields(BindingFlags.Public | BindingFlags.Static).Select(static field => (string)field.GetRawConstantValue()!)];
        Assert.Equal(named, ApiFailureCatalog.All.Select(static definition => definition.Code));
        Assert.Equal(named.Length, named.Distinct(StringComparer.Ordinal).Count());
        Assert.All(named, static code =>
        {
            Assert.Matches(CodePattern(), code);
            Assert.True(code.Length <= 64, $"The client ignores codes longer than 64 characters: {code}.");
            Assert.Same(ApiFailureCatalog.All.Single(definition => definition.Code == code), ApiFailureCatalog.Find(code));
        });
    }

    [Fact]
    public void Definitions_AreComplete()
    {
        Assert.All(ApiFailureCatalog.All, static definition =>
        {
            Assert.True(Enum.IsDefined(definition.Category) && Enum.IsDefined(definition.Retry) && Enum.IsDefined(definition.Audience));
            Assert.Matches("^[A-Z][^{}]+[.]$", definition.Title);
        });
        // What the request did is unknown after a failure of the server's own, so none of them may say it is safe to repeat.
        Assert.All(
            ApiFailureCatalog.All.Where(static definition => definition.Category == ApiFailureCategory.Internal),
            static definition => Assert.Equal(ApiFailureRetry.CheckFirst, definition.Retry));
        Assert.Equal([ApiFailureCatalog.ConfirmationTokenDetail], ApiFailureCatalog.Find("confirmation_required")!.DetailKeys);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("invalid_something_new")]
    [InlineData("INDEX_NOT_FOUND")]
    public void UnknownCodes_AreNotGuessed(string? code)
    {
        Assert.Null(ApiFailureCatalog.Find(code));
        Assert.Equal(ApiFailureCategory.Internal, ApiFailureCatalog.CategoryOf(code));
    }
}
