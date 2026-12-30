using System.Xml.Linq;
using Rowles.LeanCorpus.Tests.Architecture.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Architecture;

[Trait("Area", "Architecture")]
public sealed class RemoveInBoundaryTests
{
    [Fact]
    public void Removal_annotation_is_internal_and_does_not_add_runtime_dependencies()
    {
        var assembly = ArchitectureContext.CoreAssembly;
        var annotation = assembly.GetType("Rowles.LeanCorpus.Annotations.RemoveInAttribute", throwOnError: true)!;
        Assert.False(annotation.IsVisible);
        Assert.True(annotation.IsSealed);
        Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference =>
            reference.Name == "Rowles.LeanCorpus.Analysers" || reference.Name!.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("Rowles.LeanCorpus")]
    [InlineData("Rowles.Text")]
    public void Library_compiles_shared_annotation_and_uses_private_analyser_only(string name)
    {
        var project = XDocument.Load(RepositoryPaths.FromRoot("src", "core", name, name + ".csproj"));
        var source = Assert.Single(project.Descendants("Compile"), item =>
            ((string?)item.Attribute("Include"))?.Replace('\\', '/').EndsWith("shared/Rowles.LeanCorpus.Annotations/RemoveInAttribute.cs", StringComparison.Ordinal) == true);
        Assert.Equal("Annotations/RemoveInAttribute.cs", ((string?)source.Attribute("Link"))?.Replace('\\', '/'));
        var reference = Assert.Single(project.Descendants("ProjectReference"));
        Assert.EndsWith("Rowles.LeanCorpus.Analysers.csproj", (string?)reference.Attribute("Include"));
        Assert.Equal("Analyzer", (string?)reference.Attribute("OutputItemType"));
        Assert.Equal("false", (string?)reference.Attribute("ReferenceOutputAssembly"));
        Assert.Equal("all", (string?)reference.Attribute("PrivateAssets"));
        Assert.Contains(project.Descendants("CompilerVisibleProperty"), property => (string?)property.Attribute("Include") == "Version");
        Assert.Empty(project.Descendants("PackageReference"));
        // Nothing switches either of them off.
        Assert.All(source.AncestorsAndSelf().Concat(reference.AncestorsAndSelf()), static element => Assert.Null(element.Attribute("Condition")));
    }

    [Fact]
    public void Internal_analyser_is_non_packable_and_isolated_from_shipping_libraries()
    {
        var project = XDocument.Load(RepositoryPaths.FromRoot("src", "devops", "tooling", "Rowles.LeanCorpus.Analysers", "Rowles.LeanCorpus.Analysers.csproj"));
        Assert.Equal("false", Assert.Single(project.Descendants("IsPackable")).Value);
        Assert.Equal("netstandard2.0", Assert.Single(project.Descendants("TargetFramework")).Value);
        Assert.Empty(project.Descendants("ProjectReference"));
        var package = Assert.Single(project.Descendants("PackageReference"));
        Assert.Equal("Microsoft.CodeAnalysis.CSharp", (string?)package.Attribute("Include"));
        Assert.Equal("all", (string?)package.Attribute("PrivateAssets"));
        var generator = XDocument.Load(RepositoryPaths.FromRoot("src", "core", "Rowles.LeanCorpus.SourceGen", "Rowles.LeanCorpus.SourceGen.csproj"));
        Assert.DoesNotContain(generator.Descendants("ProjectReference"), item =>
            ((string?)item.Attribute("Include"))?.Contains("Rowles.LeanCorpus.Analysers", StringComparison.Ordinal) == true);
        // Whoever else refers to it does so as an analyser only.
        string[] shipping = new[] { "core", "server" }
            .SelectMany(static area => Directory.EnumerateFiles(RepositoryPaths.FromRoot("src", area), "*.csproj", SearchOption.AllDirectories))
            .Where(static path => !path.Replace('\\', '/').Contains("/src/server/devops/", StringComparison.Ordinal)).ToArray();
        Assert.True(shipping.Length > 10, $"Only {shipping.Length} projects.");
        Assert.All(shipping, static path => Assert.All(
            XDocument.Load(path).Descendants("ProjectReference")
                .Where(static item => ((string?)item.Attribute("Include"))!.Contains("Rowles.LeanCorpus.Analysers", StringComparison.Ordinal)),
            static item =>
            {
                Assert.Equal("Analyzer", (string?)item.Attribute("OutputItemType"));
                Assert.Equal("false", (string?)item.Attribute("ReferenceOutputAssembly"));
                Assert.Equal("all", (string?)item.Attribute("PrivateAssets"));
            }));
    }

    [Fact]
    public void Existing_Core_removal_deadlines_target_the_next_major_release()
    {
        var scheduled = ArchitectureContext.CoreAssembly.GetTypes()
            .SelectMany(type => type.GetMembers(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly).Cast<System.Reflection.MemberInfo>().Append(type))
            .SelectMany(member => member.GetCustomAttributesData().Where(attribute =>
                attribute.AttributeType.FullName == "Rowles.LeanCorpus.Annotations.RemoveInAttribute"));
        var attributes = scheduled.ToArray();
        // Six from #163, seven sequence-range members deprecated by #166 (ADR061), three for the postings skip interval, two for the analyser intern cache and one for the accent filter.
        Assert.Equal(19, attributes.Length);
        Assert.All(attributes, attribute => Assert.Equal("5.0.0", attribute.ConstructorArguments[0].Value));
    }
}
