using Rowles.LeanCorpus.DevOps.Packaging;

namespace Rowles.LeanCorpus.DevOps.Tests.Packaging;

public sealed class PackageProjectInspectorTests
{
    [Fact]
    public void ReadsPackageMetadataAndShippingDependenciesFromProjectReferences()
    {
        using var repository = new TemporaryRepository();
        var project = repository.WriteProject("src/Example/Example.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <PackageId>Example.Package</PackageId><Version>1.2.3</Version>
                <AssemblyName>Example.Assembly</AssemblyName><PackageReadmeFile>README.md</PackageReadmeFile>
                <PackageLicenseFile>LICENSE</PackageLicenseFile><RepositoryUrl>https://example.test/repo</RepositoryUrl>
              </PropertyGroup>
              <ItemGroup>
                <PackageReference Include="Example.Dependency;Example.Another" />
                <PackageReference Include="Private.Dependency" PrivateAssets="all" />
                <PackageReference Update="Updated.Dependency" ExcludeAssets="all" />
                <ProjectReference Include="../Thing/Thing.csproj" />
              </ItemGroup>
            </Project>
            """);
        repository.WriteProject("src/Thing/Thing.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><PackageId>Thing.Package</PackageId></PropertyGroup>
            </Project>
            """);

        var metadata = PackageProjectInspector.ReadMetadata(project);
        var dependencies = PackageProjectInspector.ReadDependencyIds(project, repository.Root);

        Assert.Equal(new PackageProjectMetadata(
            "Example.Package", "1.2.3", "Example.Assembly", "README.md", "LICENSE", "https://example.test/repo"), metadata);
        Assert.Equal(["Example.Another", "Example.Dependency", "Thing.Package"], dependencies);
    }

    [Fact]
    public void ReadsPackagesPrunedByEachTargetFrameworkFromRestoreOutput()
    {
        using var repository = new TemporaryRepository();
        var project = repository.WriteProject("src/Example/Example.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup><PackageReference Include="Framework.Supplied" /></ItemGroup>
            </Project>
            """);
        Assert.Empty(PackageProjectInspector.ReadPrunedPackageIds(project, repository.Root));

        // net11.0 supplies Framework.Supplied 10.0.0, so pack prunes it there. net10.0 only supplies older versions,
        // Newer.Package is referenced above net11.0's range, and Not.Referenced is not a dependency of the project.
        repository.WriteProject("artifacts/obj/Example/project.assets.json", """
            {
              "project": { "frameworks": {
                "net10.0": {
                  "dependencies": { "Framework.Supplied": { "target": "Package", "version": "[10.0.0, )" } },
                  "packagesToPrune": { "Framework.Supplied": "(,9.0.32767]" }
                },
                "net11.0": {
                  "dependencies": {
                    "Framework.Supplied": { "target": "Package", "version": "[10.0.0, )" },
                    "Newer.Package": { "target": "Package", "version": "[12.0.0-preview.1, )" }
                  },
                  "packagesToPrune": { "Framework.Supplied": "(,11.0.32767]", "Newer.Package": "(,11.0.32767]", "Not.Referenced": "(,11.0.32767]" }
                }
              } }
            }
            """);

        var pruned = PackageProjectInspector.ReadPrunedPackageIds(project, repository.Root);

        Assert.False(pruned.ContainsKey("net10.0"));
        Assert.Equal("Framework.Supplied", Assert.Single(pruned["net11.0"]));
    }

    private sealed class TemporaryRepository : IDisposable
    {
        public TemporaryRepository()
        {
            Root = RepositoryTemporaryStorage.NewPath("devops-tests", "leancorpus-package-project-");
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public string WriteProject(string relativePath, string content)
        {
            var path = Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
            return path;
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
