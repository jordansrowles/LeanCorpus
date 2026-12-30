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
    public void Core_5_removes_the_scheduled_legacy_APIs()
    {
        var assembly = ArchitectureContext.CoreAssembly;
        var writer = assembly.GetType("Rowles.LeanCorpus.Index.Indexer.IndexWriter", throwOnError: true)!;
        Assert.Null(writer.GetMethod("InitialiseDwptPool"));
        Assert.Null(writer.GetMethod("AddDocumentLockFree"));
        Assert.NotNull(writer.GetMethod("AddDocumentsConcurrent"));
        var boolean = assembly.GetType("Rowles.LeanCorpus.Search.Queries.BooleanQuery", throwOnError: true)!;
        Assert.Null(boolean.GetConstructor(Type.EmptyTypes));
        Assert.Null(boolean.GetMethod("Add"));
        Assert.Null(assembly.GetType("Rowles.LeanCorpus.Analysis.Tokenisers.ChineseLexicon"));
        Assert.Null(assembly.GetType("Rowles.LeanCorpus.Analysis.Tokenisers.Uax29UrlEmailTokeniser"));

        // Sequence ranges deprecated in 4.2 (ADR061).
        Assert.Null(writer.GetProperty("NextSequenceNumber"));
        Assert.Null(assembly.GetType("Rowles.LeanCorpus.Index.Indexer.IndexWriterConfig", throwOnError: true)!.GetProperty("TrackSequenceNumbers"));
        Assert.Null(assembly.GetType("Rowles.LeanCorpus.IndexWriterDefaultOptions", throwOnError: true)!.GetProperty("TrackSequenceNumbers"));
        foreach (string typeName in new[] { "Rowles.LeanCorpus.Index.Segment.SegmentInfo", "Rowles.LeanCorpus.Index.Segment.SegmentDescriptor" })
        {
            var segment = assembly.GetType(typeName, throwOnError: true)!;
            Assert.Null(segment.GetProperty("MinSequenceNumber"));
            Assert.Null(segment.GetProperty("MaxSequenceNumber"));
        }

        // Settings without any effect, deprecated in 4.3.
        foreach (string typeName in new[] { "Rowles.LeanCorpus.Index.Indexer.IndexWriterConfig", "Rowles.LeanCorpus.IndexWriterDefaultOptions" })
        {
            var settings = assembly.GetType(typeName, throwOnError: true)!;
            Assert.Null(settings.GetProperty("PostingsSkipInterval"));
            Assert.Null(settings.GetProperty("AnalyserInternCacheSize"));
        }
        Assert.Null(assembly.GetType("Rowles.LeanCorpus.Index.Segment.SegmentMerger", throwOnError: true)!.GetField("DefaultSkipInterval"));

        // TextFoldingFilter replaced it in 4.5.
        Assert.Null(assembly.GetType("Rowles.LeanCorpus.Analysis.Filters.AccentFoldingFilter"));
    }
}
