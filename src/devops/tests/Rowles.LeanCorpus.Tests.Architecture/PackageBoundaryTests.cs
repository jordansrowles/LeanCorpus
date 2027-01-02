using System.Text.RegularExpressions;
using System.Xml.Linq;
using Rowles.LeanCorpus.Tests.Architecture.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Architecture;

public sealed class PackageBoundaryTests
{
    [Fact]
    public void Core_and_shipped_Server_projects_must_not_reference_DataForge_or_its_dependencies()
    {
        string[] forbiddenPackages = ["Bogus", "SharpCompress"];
        var violations = new List<string>();

        foreach (string relativePath in ShippedLibraries())
        {
            XDocument project = LoadProject(relativePath);

            foreach (string reference in project.Descendants("ProjectReference")
                         .Select(static element => (string?)element.Attribute("Include"))
                         .OfType<string>())
            {
                string referencedName = Path.GetFileNameWithoutExtension(
                    reference.Replace('\\', Path.DirectorySeparatorChar));
                if (referencedName.StartsWith("Rowles.DataForge", StringComparison.Ordinal))
                    violations.Add($"{relativePath} -> {referencedName}");
            }

            foreach (string package in project.Descendants("PackageReference")
                         .Select(static element => (string?)element.Attribute("Include"))
                         .OfType<string>())
            {
                if (forbiddenPackages.Contains(package, StringComparer.OrdinalIgnoreCase))
                    violations.Add($"{relativePath} -> package {package}");
            }
        }

        RuleAssert.Empty("Core and shipped Server projects must remain independent of DataForge:", violations);
    }

    [Fact]
    public void DataForge_projects_must_target_both_repository_frameworks_and_be_non_packable()
    {
        XDocument props = XDocument.Load(Path.Combine(RepositoryPaths.Root, "Directory.Build.props"));
        string[] projectNames =
        [
            "Rowles.DataForge",
            "Rowles.DataForge.Workloads",
            "Rowles.DataForge.Tool",
            "Rowles.DataForge.Tests"
        ];
        string[] frameworkConditions = props.Descendants("PropertyGroup")
            .Where(group => string.Equals(group.Element("TargetFrameworks")?.Value, "net10.0;net11.0", StringComparison.Ordinal))
            .Select(group => group.Attribute("Condition")?.Value ?? string.Empty)
            .ToArray();
        string[] nonPackableConditions = props.Descendants("PropertyGroup")
            .Where(group => string.Equals(group.Element("IsPackable")?.Value, "false", StringComparison.OrdinalIgnoreCase))
            .Select(group => group.Attribute("Condition")?.Value ?? string.Empty)
            .ToArray();

        // A list of project names and nothing else: a further condition could switch the group off.
        const string nameList = @"^\s*'\$\(MSBuildProjectName\)' == '[^']+'(\s+Or\s+'\$\(MSBuildProjectName\)' == '[^']+')*\s*$";
        frameworkConditions = frameworkConditions.Where(static value => Regex.IsMatch(value, nameList, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(10))).ToArray();
        nonPackableConditions = nonPackableConditions.Where(static value => Regex.IsMatch(value, nameList, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(10))).ToArray();
        foreach (string projectName in projectNames)
        {
            string condition = $"'$(MSBuildProjectName)' == '{projectName}'";
            Assert.True(frameworkConditions.Any(value => value.Contains(condition, StringComparison.Ordinal)),
                $"{projectName} must use the central net10.0/net11.0 target condition.");
            Assert.True(nonPackableConditions.Any(value => value.Contains(condition, StringComparison.Ordinal)),
                $"{projectName} must use the central non-packable condition.");
        }
    }

    [Fact]
    public void LeanCorpus_must_not_reference_Rowles_Text()
    {
        bool hasReference = ArchitectureContext.CoreAssembly
            .GetReferencedAssemblies()
            .Any(static assembly => string.Equals(assembly.Name, "Rowles.Text", StringComparison.Ordinal));

        Assert.False(hasReference, "LeanCorpus must source-include Analysis and must not reference Rowles.Text.");
    }

    [Fact]
    public void Shipping_projects_must_not_reference_test_or_development_projects()
    {
        var failures = ShippedLibraries().Append("src/devops/tooling/Rowles.LeanCorpus.Cli/Rowles.LeanCorpus.Cli.csproj")
            .SelectMany(project => LoadProject(project).Descendants("ProjectReference")
                .Where(static reference => !IsPrivateAnalyserOnlyProjectReference(reference))
                .Select(static reference => (string?)reference.Attribute("Include"))
                .OfType<string>()
                .Select(reference => (project, reference)))
            .Where(static pair => IsTestOrDevelopmentProject(pair.project, pair.reference))
            .Select(static pair => $"{pair.project} -> {pair.reference}");

        RuleAssert.Empty("Shipping projects must not reference devops, test, benchmark, profiling or example projects:", failures);
    }

    [Fact]
    public void LeanCorpus_must_remain_independent_of_optional_implementations()
    {
        // Whatever Core references, directly or through another project.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var open = new Queue<string>(["src/core/Rowles.LeanCorpus/Rowles.LeanCorpus.csproj"]);
        while (open.TryDequeue(out string? project))
        {
            foreach (string reference in GetProjectReferences(project).Where(seen.Add))
                open.Enqueue(reference);
        }
        string[] packages = seen.Append("src/core/Rowles.LeanCorpus/Rowles.LeanCorpus.csproj")
            .SelectMany(static project => LoadProject(project).Descendants("PackageReference"))
            .Select(static element => (string?)element.Attribute("Include"))
            .OfType<string>()
            .ToArray();

        Assert.NotEmpty(seen);
        foreach (string optional in new[] { "Rowles.Text", "SourceGen", "Compression.", "Server" })
        {
            Assert.DoesNotContain(seen, reference => reference.Contains(optional, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(packages, reference => reference.Contains(optional, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void LeanCorpus_must_not_gain_runtime_package_dependencies()
    {
        XDocument project = LoadProject("src/core/Rowles.LeanCorpus/Rowles.LeanCorpus.csproj");
        var runtimePackages = project.Descendants("PackageReference")
            .Where(IsRuntimePackageReference)
            .Select(static reference => (string?)reference.Attribute("Include") ?? "unnamed package");

        RuleAssert.Empty("LeanCorpus must not gain direct package references:", runtimePackages);
    }

    [Fact]
    public void Rowles_Text_must_not_gain_runtime_package_dependencies()
    {
        XDocument project = LoadProject("src/core/Rowles.Text/Rowles.Text.csproj");
        var runtimePackages = project.Descendants("PackageReference")
            .Where(IsRuntimePackageReference)
            .Select(static reference => (string?)reference.Attribute("Include") ?? "unnamed package");

        RuleAssert.Empty("Rowles.Text must not gain direct package references:", runtimePackages);
    }

    [Fact]
    public void Compression_plugins_must_depend_on_Core_and_their_declared_implementations()
    {
        (string project, string implementation)[] plugins =
        [
            ("src/core/Rowles.LeanCorpus.Compression.LZ4/Rowles.LeanCorpus.Compression.LZ4.csproj", "K4os.Compression.LZ4"),
            ("src/core/Rowles.LeanCorpus.Compression.Snappy/Rowles.LeanCorpus.Compression.Snappy.csproj", "Snappier"),
            ("src/core/Rowles.LeanCorpus.Compression.Zstandard/Rowles.LeanCorpus.Compression.Zstandard.csproj", "ZstdSharp.Port"),
        ];

        foreach ((string projectPath, string implementation) in plugins)
        {
            XDocument project = LoadProject(projectPath);
            string[] projectReferences = GetProjectReferences(projectPath);
            Assert.Equal(["src/core/Rowles.LeanCorpus/Rowles.LeanCorpus.csproj"], projectReferences);

            string[] packageReferences = project.Descendants("PackageReference")
                .Select(static reference => (string?)reference.Attribute("Include"))
                .OfType<string>()
                .ToArray();
            Assert.Equal([implementation], packageReferences);
        }
    }

    [Fact]
    public void Compression_release_metadata_must_match_the_supported_Core_major()
    {
        foreach (string codec in new[] { "LZ4", "Snappy", "Zstandard" })
        {
            XDocument project = LoadProject($"src/core/Rowles.LeanCorpus.Compression.{codec}/Rowles.LeanCorpus.Compression.{codec}.csproj");
            Assert.Equal("2.0.0", GetProperty(project, "Version"));
            Assert.Equal("2.0.0.0", GetProperty(project, "AssemblyVersion"));
            Assert.Equal("2.0.0.0", GetProperty(project, "FileVersion"));
            Assert.Equal("true", GetProperty(project, "IncludeSymbols"));
            Assert.Equal("snupkg", GetProperty(project, "SymbolPackageFormat"));
            Assert.Contains(project.Descendants("Import"), import =>
                ((string?)import.Attribute("Project"))?.Replace('\\', '/') == "../OptionalCompression.Pack.targets");
        }
        XDocument target = XDocument.Load(Path.Combine(RepositoryPaths.Root, "src/core/OptionalCompression.Pack.targets"));
        Assert.Equal("[4.0.0,5.0.0)", Assert.Single(target.Descendants("ProjectVersion")).Value);
        Assert.Equal("4.5.0", GetProperty(LoadProject("src/core/Rowles.LeanCorpus/Rowles.LeanCorpus.csproj"), "Version"));
        Assert.Equal("2.2.0", GetProperty(LoadProject("src/core/Rowles.Text/Rowles.Text.csproj"), "Version"));
    }

    [Fact]
    public void Deliberately_AOT_compatible_projects_must_remain_so()
    {
        string[] projects =
        [
            "src/core/Rowles.LeanCorpus/Rowles.LeanCorpus.csproj",
            "src/core/Rowles.Text/Rowles.Text.csproj",
            "src/core/Rowles.LeanCorpus.Compression.LZ4/Rowles.LeanCorpus.Compression.LZ4.csproj",
            "src/core/Rowles.LeanCorpus.Compression.Snappy/Rowles.LeanCorpus.Compression.Snappy.csproj",
            "src/core/Rowles.LeanCorpus.Compression.Zstandard/Rowles.LeanCorpus.Compression.Zstandard.csproj",
            "src/core/Rowles.LeanCorpus.DI/Rowles.LeanCorpus.DI.csproj",
            "src/core/Rowles.LeanCorpus.Options/Rowles.LeanCorpus.Options.csproj",
            "src/server/Rowles.LeanCorpus.Server.Abstractions/Rowles.LeanCorpus.Server.Abstractions.csproj",
            "src/server/Rowles.LeanCorpus.Server.Core/Rowles.LeanCorpus.Server.Core.csproj",
        ];

        var failures = projects
            .Where(project => !string.Equals(GetProperty(LoadProject(project), "IsAotCompatible"), "true", StringComparison.OrdinalIgnoreCase));

        RuleAssert.Empty("These projects deliberately promise Native AOT compatibility:", failures);
    }

    [Fact]
    public void Project_wiring_must_keep_the_two_assemblies_independent()
    {
        string root = RepositoryPaths.Root;
        XDocument leanCorpus = LoadProject("src/core/Rowles.LeanCorpus/Rowles.LeanCorpus.csproj");
        XDocument rowlesText = LoadProject("src/core/Rowles.Text/Rowles.Text.csproj");

        Assert.False(
            Directory.Exists(Path.Combine(root, "src", "core", "Rowles.LeanCorpus", "Analysis")),
            "LeanCorpus must not retain a second Analysis source tree.");

        var leanCompileIncludes = leanCorpus.Descendants("Compile")
            .Select(static element => (string?)element.Attribute("Include"))
            .Where(static include => include is not null)
            .Select(static include => include!.Replace('\\', '/'))
            .ToArray();
        Assert.Contains(
            leanCompileIncludes,
            static include => include.EndsWith("../Rowles.Text/Analysis/**/*.cs", StringComparison.Ordinal));

        var leanProjectReferences = leanCorpus.Descendants("ProjectReference")
            .Select(static element => (string?)element.Attribute("Include"))
            .Where(static include => include is not null)
            .ToArray();
        Assert.DoesNotContain(
            leanProjectReferences,
            static include => include!.Contains("Rowles.Text", StringComparison.OrdinalIgnoreCase));

        var textProjectReferences = rowlesText.Descendants("ProjectReference")
            .Where(static reference => !IsPrivateAnalyserOnlyProjectReference(reference))
            .Select(static element => (string?)element.Attribute("Include"))
            .Where(static include => include is not null)
            .ToArray();
        Assert.DoesNotContain(
            textProjectReferences,
            static include => include!.Contains("Rowles.LeanCorpus", StringComparison.OrdinalIgnoreCase));

        string constants = string.Join(';', rowlesText.Descendants("DefineConstants").Select(static element => element.Value));
        Assert.Contains("ROWLES_TEXT", constants, StringComparison.Ordinal);
        // The include really brings the analysis code into Core.
        Assert.NotNull(typeof(Rowles.LeanCorpus.Index.Indexer.IndexWriter).Assembly.GetType("Rowles.LeanCorpus.Analysis.Analysers.StandardAnalyser"));
    }

    private static XDocument LoadProject(string relativePath) => XDocument.Load(Path.Combine(
        RepositoryPaths.Root, relativePath.Replace('/', Path.DirectorySeparatorChar)));

    private static string[] GetProjectReferences(string relativePath) => LoadProject(relativePath)
        .Descendants("ProjectReference")
        .Select(static element => (string?)element.Attribute("Include"))
        .OfType<string>()
        .Select(reference => ToRepositoryRelativePath(relativePath, reference))
        .ToArray();

    /// <summary>Every library under <c>src/core</c> and <c>src/server</c>, without the server's own tests.</summary>
    private static string[] ShippedLibraries()
    {
        string[] projects = new[] { "core", "server" }
            .SelectMany(static area => Directory.EnumerateFiles(RepositoryPaths.FromRoot("src", area), "*.csproj", SearchOption.AllDirectories))
            .Select(static path => Path.GetRelativePath(RepositoryPaths.Root, path).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(static path => !path.StartsWith("src/server/devops/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();
        // One known project from each group shows that the search still finds them all.
        Assert.Contains("src/core/Rowles.LeanCorpus.DI/Rowles.LeanCorpus.DI.csproj", projects);
        Assert.Contains("src/core/langs/Rowles.LeanCorpus.Korean/Rowles.LeanCorpus.Korean.csproj", projects);
        Assert.Contains("src/server/Rowles.LeanCorpus.OrchardCore.Search/Rowles.LeanCorpus.OrchardCore.Search.csproj", projects);
        return projects;
    }

    private static string? GetProperty(XDocument project, string name) => project.Descendants(name)
        .Select(static element => element.Value.Trim())
        .SingleOrDefault();

    private static bool IsTestOrDevelopmentProject(string projectPath, string reference)
    {
        string target = ToRepositoryRelativePath(projectPath, reference);
        string filename = Path.GetFileNameWithoutExtension(target);
        return target.StartsWith("src/devops/", StringComparison.OrdinalIgnoreCase) &&
                   !target.StartsWith("src/devops/dataforge/", StringComparison.OrdinalIgnoreCase) ||
               filename.Contains(".Tests", StringComparison.OrdinalIgnoreCase) ||
               filename.Contains(".Benchmarks", StringComparison.OrdinalIgnoreCase) ||
               filename.Contains(".Profiling", StringComparison.OrdinalIgnoreCase) ||
               target.StartsWith("src/examples/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPrivateAnalyserOnlyProjectReference(XElement reference) =>
        string.Equals(GetItemMetadata(reference, "OutputItemType"), "Analyzer", StringComparison.Ordinal) &&
        string.Equals(GetItemMetadata(reference, "ReferenceOutputAssembly"), "false", StringComparison.OrdinalIgnoreCase) &&
        string.Equals(GetItemMetadata(reference, "PrivateAssets"), "all", StringComparison.OrdinalIgnoreCase);

    private static bool IsRuntimePackageReference(XElement packageReference) =>
        !IsBuildOrAnalyserOnlyPackageReference(packageReference);

    private static bool IsBuildOrAnalyserOnlyPackageReference(XElement packageReference)
    {
        if (!string.Equals(GetItemMetadata(packageReference, "PrivateAssets"), "all", StringComparison.OrdinalIgnoreCase))
            return false;

        string? includeAssets = GetItemMetadata(packageReference, "IncludeAssets");
        if (string.IsNullOrWhiteSpace(includeAssets))
            return false;

        return includeAssets.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .All(static asset => asset.Equals("build", StringComparison.OrdinalIgnoreCase) ||
                                 asset.Equals("buildMultitargeting", StringComparison.OrdinalIgnoreCase) ||
                                 asset.Equals("buildTransitive", StringComparison.OrdinalIgnoreCase) ||
                                 asset.Equals("analyzers", StringComparison.OrdinalIgnoreCase));
    }

    private static string? GetItemMetadata(XElement item, string name) =>
        ((string?)item.Attribute(name) ?? item.Element(name)?.Value)?.Trim();

    private static string ToRepositoryRelativePath(string projectPath, string reference)
    {
        string projectDirectory = Path.GetDirectoryName(Path.Combine(RepositoryPaths.Root, projectPath))!;
        string normalisedReference = reference.Replace('\\', Path.DirectorySeparatorChar);
        string target = Path.GetFullPath(Path.Combine(projectDirectory, normalisedReference));
        return Path.GetRelativePath(RepositoryPaths.Root, target).Replace(Path.DirectorySeparatorChar, '/');
    }
}
