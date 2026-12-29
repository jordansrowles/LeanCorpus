using System.IO.Compression;
using Rowles.LeanCorpus.DevOps.Packaging;

namespace Rowles.LeanCorpus.DevOps.Tests.Packaging;

public sealed class PackageArchiveInspectorTests
{
    [Fact]
    public void AcceptsPolicyCompliantLibraryArchive()
    {
        using var package = CreatePackage(addUnexpectedAsset: false);

        PackageArchiveInspector.Validate(package.Path, null, package.Policy, package.Project, []);
    }

    [Fact]
    public void ChecksApplicationAndAnalyserAssetsBeforeRepositoryMetadata()
    {
        using var package = CreatePackage(addUnexpectedAsset: false);
        var project = package.Project with { RepositoryUrl = null };
        var application = package.Policy with { Kind = "application" };
        var analyser = package.Policy with { Kind = "analyzer" };

        var missing = Assert.Throws<InvalidDataException>(() =>
            PackageArchiveInspector.Validate(package.Path, null, application, project, []));
        Assert.Contains("lib/net10.0/Example.runtimeconfig.json", missing.Message, StringComparison.Ordinal);

        using (var archive = ZipFile.Open(package.Path, ZipArchiveMode.Update))
        {
            archive.GetEntry("lib/net10.0/Example.xml")!.Delete();
            AddEntry(archive, "lib/net10.0/Example.runtimeconfig.json", "{}");
        }
        PackageArchiveInspector.Validate(package.Path, null, application, package.Project, []);

        using (var archive = ZipFile.Open(package.Path, ZipArchiveMode.Update))
        {
            AddEntry(archive, "analyzers/dotnet/cs/Example.dll", "binary");
        }
        var mixed = Assert.Throws<InvalidDataException>(() =>
            PackageArchiveInspector.Validate(package.Path, null, analyser, project, []));
        Assert.Contains("must not contain a lib implementation assembly", mixed.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsUnexpectedLibraryAssets()
    {
        using var package = CreatePackage(addUnexpectedAsset: true);

        var exception = Assert.Throws<InvalidDataException>(() =>
            PackageArchiveInspector.Validate(package.Path, null, package.Policy, package.Project, []));

        Assert.Contains("Unexpected library asset", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RequiresTheSupportedCoreRangeForCompressionPackages()
    {
        using var package = CreateCompressionPackage("[3.0.0,4.0.0)");

        var exception = Assert.Throws<InvalidDataException>(() =>
            PackageArchiveInspector.ValidateCompressionDependencyRange(package.Path, package.Policy, CompressionContract));

        Assert.Contains("LeanCorpus [4.0.0,5.0.0)", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AcceptsTheSupportedCoreRangeForCompressionPackages()
    {
        using var package = CreateCompressionPackage("[4.0.0,5.0.0)");

        PackageArchiveInspector.ValidateCompressionDependencyRange(package.Path, package.Policy, CompressionContract);
    }

    [Fact]
    public void AcceptsADependencyPrunedOnlyFromTheFrameworkThatSuppliesIt()
    {
        using var package = CreateMultiTargetPackage(net11Dependencies: ["Example.Core"]);
        string[] dependencies = ["Example.Core", "Framework.Supplied"];
        var pruned = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["net11.0"] = new HashSet<string>(["Framework.Supplied"], StringComparer.OrdinalIgnoreCase),
        };

        PackageArchiveInspector.Validate(package.Path, null, package.Policy, package.Project, dependencies, pruned);

        // Without restore evidence of pruning the missing dependency is still an error.
        var exception = Assert.Throws<InvalidDataException>(() =>
            PackageArchiveInspector.Validate(package.Path, null, package.Policy, package.Project, dependencies));
        Assert.Contains("Expected 'Example.Core,Framework.Supplied', found 'Example.Core'", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsAMissingDependencyThatTheFrameworkDoesNotSupply()
    {
        using var package = CreateMultiTargetPackage(net11Dependencies: ["Framework.Supplied"]);
        var pruned = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["net11.0"] = new HashSet<string>(["Framework.Supplied"], StringComparer.OrdinalIgnoreCase),
        };

        var exception = Assert.Throws<InvalidDataException>(() => PackageArchiveInspector.Validate(
            package.Path, null, package.Policy, package.Project, ["Example.Core", "Framework.Supplied"], pruned));

        Assert.Contains("Expected 'Example.Core', found 'Framework.Supplied'", exception.Message, StringComparison.Ordinal);
    }

    private static TemporaryPackage CreateMultiTargetPackage(string[] net11Dependencies)
    {
        var directory = RepositoryTemporaryStorage.NewPath("devops-tests", "leancorpus-package-inspector-");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "Example.Package.1.0.0.nupkg");
        var net11Group = string.Concat(net11Dependencies.Select(static id => $"""<dependency id="{id}" version="1.0.0" />"""));
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            AddEntry(archive, "Example.Package.nuspec", $"""
                <?xml version="1.0"?>
                <package><metadata>
                  <id>Example.Package</id><version>1.0.0</version>
                  <repository type="git" url="https://github.com/example/repo" />
                  <dependencies>
                    <group targetFramework=".NETCoreApp,Version=v10.0"><dependency id="Example.Core" version="1.0.0" /><dependency id="Framework.Supplied" version="10.0.0" /></group>
                    <group targetFramework=".NETCoreApp,Version=v11.0">{net11Group}</group>
                  </dependencies>
                </metadata></package>
                """);
            foreach (var framework in new[] { "net10.0", "net11.0" })
            {
                AddEntry(archive, $"lib/{framework}/Example.dll", "binary");
                AddEntry(archive, $"lib/{framework}/Example.xml", "docs");
            }
        }

        return new TemporaryPackage(
            path,
            new PackagePolicyEntry("Example.Package", "src/Example/Example.csproj", "library", ["net10.0", "net11.0"], ["net10.0", "net11.0"], null, true, false, true, false, [], []),
            new PackageProjectMetadata("Example.Package", "1.0.0", "Example", null, null, "https://github.com/example/repo"),
            directory);
    }

    private static CompressionPackageContract CompressionContract => new(1, "compression", "LeanCorpus",
        ["LeanCorpus", "LeanCorpus.Compression.LZ4", "LeanCorpus.Compression.Snappy", "LeanCorpus.Compression.Zstandard"],
        "[4.0.0,5.0.0)", "3.1.1");

    private static TemporaryPackage CreatePackage(bool addUnexpectedAsset)
    {
        var directory = RepositoryTemporaryStorage.NewPath("devops-tests", "leancorpus-package-inspector-");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "Example.Package.1.0.0.nupkg");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            AddEntry(archive, "Example.Package.nuspec", """
                <?xml version="1.0"?>
                <package><metadata>
                  <id>Example.Package</id><version>1.0.0</version>
                  <repository type="git" url="https://github.com/example/repo" />
                </metadata></package>
                """);
            AddEntry(archive, "lib/net10.0/Example.dll", "binary");
            AddEntry(archive, "lib/net10.0/Example.xml", "docs");
            if (addUnexpectedAsset)
            {
                AddEntry(archive, "lib/net10.0/Unexpected.dll", "binary");
            }
        }

        return new TemporaryPackage(
            path,
            new PackagePolicyEntry("Example.Package", "src/Example/Example.csproj", "library", ["net10.0"], ["net10.0"], null, true, false, true, false, [], []),
            new PackageProjectMetadata("Example.Package", "1.0.0", "Example", null, null, "https://github.com/example/repo"),
            directory);
    }

    private static TemporaryPackage CreateCompressionPackage(string dependencyRange)
    {
        var directory = RepositoryTemporaryStorage.NewPath("devops-tests", "leancorpus-compression-package-");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "LeanCorpus.Compression.LZ4.1.0.1.nupkg");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            AddEntry(archive, "LeanCorpus.Compression.LZ4.nuspec", $"""
                <?xml version="1.0"?>
                <package><metadata>
                  <id>LeanCorpus.Compression.LZ4</id><version>1.0.1</version>
                  <dependencies><group targetFramework=".NETCoreApp,Version=v10.0"><dependency id="LeanCorpus" version="{dependencyRange}" /></group></dependencies>
                </metadata></package>
                """);
        }

        return new TemporaryPackage(
            path,
            new PackagePolicyEntry("LeanCorpus.Compression.LZ4", "src/LZ4/LZ4.csproj", "library", ["net10.0"], ["net10.0"], null, true, false, true, true, ["compression"], []),
            new PackageProjectMetadata("LeanCorpus.Compression.LZ4", "1.0.1", "LZ4", null, null, "https://github.com/example/repo"),
            directory);
    }

    private static void AddEntry(ZipArchive archive, string name, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open());
        writer.Write(content);
    }

    private sealed class TemporaryPackage(string path, PackagePolicyEntry policy, PackageProjectMetadata project, string directory) : IDisposable
    {
        public string Path { get; } = path;

        public PackagePolicyEntry Policy { get; } = policy;

        public PackageProjectMetadata Project { get; } = project;

        public void Dispose() => Directory.Delete(directory, recursive: true);
    }
}
