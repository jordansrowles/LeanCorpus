using System.Text.Json;
using System.Xml.Linq;

namespace Rowles.LeanCorpus.DevOps.Packaging;

internal static class PackageProjectInspector
{
    public static PackageProjectMetadata ReadMetadata(string projectPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        var fullPath = Path.GetFullPath(projectPath);
        var project = LoadProject(fullPath);
        var properties = project.Root?.Elements().Where(static element => element.Name.LocalName == "PropertyGroup")
            .SelectMany(static group => group.Elements())
            .GroupBy(static element => element.Name.LocalName, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.Last().Value, StringComparer.Ordinal)
            ?? new Dictionary<string, string>(StringComparer.Ordinal);

        properties.TryGetValue("PackageId", out var packageId);
        properties.TryGetValue("Version", out var version);
        properties.TryGetValue("AssemblyName", out var assemblyName);
        properties.TryGetValue("PackageReadmeFile", out var readme);
        properties.TryGetValue("PackageLicenseFile", out var licenseFile);
        properties.TryGetValue("RepositoryUrl", out var repositoryUrl);

        return new PackageProjectMetadata(
            packageId ?? string.Empty,
            version ?? string.Empty,
            string.IsNullOrWhiteSpace(assemblyName) ? Path.GetFileNameWithoutExtension(fullPath) : assemblyName,
            NullIfWhiteSpace(readme),
            NullIfWhiteSpace(licenseFile),
            NullIfWhiteSpace(repositoryUrl));
    }

    public static IReadOnlyList<string> ReadDependencyIds(string projectPath, string repositoryRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot));
        var projectPathFull = Path.GetFullPath(projectPath);
        EnsureWithinRepository(projectPathFull, root);
        var project = LoadProject(projectPathFull);
        var dependencies = new HashSet<string>(StringComparer.Ordinal);

        foreach (var reference in project.Descendants().Where(static element => element.Name.LocalName == "PackageReference"))
        {
            var include = Attribute(reference, "Include");
            if (string.IsNullOrWhiteSpace(include))
            {
                include = Attribute(reference, "Update");
            }
            var privateAssets = Attribute(reference, "PrivateAssets") ?? ChildValue(reference, "PrivateAssets");
            var excludeAssets = Attribute(reference, "ExcludeAssets") ?? ChildValue(reference, "ExcludeAssets");
            if (string.IsNullOrWhiteSpace(include) || ContainsAll(privateAssets) || ContainsAll(excludeAssets))
            {
                continue;
            }
            foreach (var id in include.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                dependencies.Add(id);
            }
        }

        var projectDirectory = Path.GetDirectoryName(projectPathFull)!;
        foreach (var reference in project.Descendants().Where(static element => element.Name.LocalName == "ProjectReference"))
        {
            var include = Attribute(reference, "Include");
            var privateAssets = Attribute(reference, "PrivateAssets") ?? ChildValue(reference, "PrivateAssets");
            if (string.IsNullOrWhiteSpace(include) || ContainsAll(privateAssets))
            {
                continue;
            }
            foreach (var relativePath in include.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var referencedPath = Path.GetFullPath(Path.Combine(projectDirectory, relativePath.Replace('\\', Path.DirectorySeparatorChar)));
                EnsureWithinRepository(referencedPath, root);
                if (!File.Exists(referencedPath))
                {
                    throw new InvalidDataException($"Project reference is missing while validating dependencies: {referencedPath}");
                }
                var referenced = ReadMetadata(referencedPath);
                dependencies.Add(string.IsNullOrWhiteSpace(referenced.PackageId)
                    ? Path.GetFileNameWithoutExtension(referencedPath)
                    : referenced.PackageId);
            }
        }

        return dependencies.Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Reads, for each target framework, the package references NuGet prunes from the packed dependency group because
    /// that framework already supplies them. Restore records the framework's <c>packagesToPrune</c> ranges; a declared
    /// package dependency whose minimum version falls inside its range is left out of that framework's nuspec group.
    /// Without restore output, or when a version cannot be read, nothing is treated as pruned and validation stays strict.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlySet<string>> ReadPrunedPackageIds(string projectPath, string repositoryRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryRoot));
        var projectPathFull = Path.GetFullPath(projectPath);
        EnsureWithinRepository(projectPathFull, root);
        var result = new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase);

        // ArtifactsPath places restore output under artifacts/obj/<project name>.
        var assetsPath = Path.Combine(root, "artifacts", "obj", Path.GetFileNameWithoutExtension(projectPathFull), "project.assets.json");
        if (!File.Exists(assetsPath))
        {
            return result;
        }

        using var document = JsonDocument.Parse(File.ReadAllBytes(assetsPath));
        var assets = document.RootElement;
        if (!assets.TryGetProperty("project", out var project) || !project.TryGetProperty("frameworks", out var frameworks) ||
            frameworks.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (var framework in frameworks.EnumerateObject())
        {
            if (!framework.Value.TryGetProperty("packagesToPrune", out var prune) || prune.ValueKind != JsonValueKind.Object ||
                !framework.Value.TryGetProperty("dependencies", out var dependencies) || dependencies.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var pruned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dependency in dependencies.EnumerateObject())
            {
                if (prune.TryGetProperty(dependency.Name, out var range) &&
                    dependency.Value.TryGetProperty("version", out var version) &&
                    IsWithinPruneRange(version.GetString(), range.GetString()))
                {
                    pruned.Add(dependency.Name);
                }
            }

            if (pruned.Count > 0)
            {
                result[framework.Name] = pruned;
            }
        }

        return result;
    }

    // A prune range has the form "(,X]"; a dependency range such as "[10.0.0, )" is pruned when its minimum is at most X.
    private static bool IsWithinPruneRange(string? dependencyRange, string? pruneRange)
    {
        if (string.IsNullOrWhiteSpace(dependencyRange) || string.IsNullOrWhiteSpace(pruneRange) ||
            !pruneRange.StartsWith("(,", StringComparison.Ordinal) || !pruneRange.EndsWith(']'))
        {
            return false;
        }

        var minimum = dependencyRange.Trim().TrimStart('[', '(').Split(',', 2)[0].Trim();
        return TryParseVersion(minimum, out var dependencyMinimum) &&
            TryParseVersion(pruneRange[2..^1], out var pruneMaximum) &&
            dependencyMinimum <= pruneMaximum;
    }

    private static bool TryParseVersion(string value, out Version version)
        => Version.TryParse(value.Split('-', 2)[0].Trim(), out version!);

    private static XDocument LoadProject(string projectPath)
    {
        if (!File.Exists(projectPath))
        {
            throw new FileNotFoundException("Package project was not found.", projectPath);
        }
        try
        {
            return XDocument.Load(projectPath, LoadOptions.None);
        }
        catch (System.Xml.XmlException exception)
        {
            throw new InvalidDataException($"Package project is not valid XML: {projectPath}", exception);
        }
    }

    private static void EnsureWithinRepository(string path, string repositoryRoot)
    {
        var relative = Path.GetRelativePath(repositoryRoot, path);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Package project reference resolves outside the selected checkout: '{path}'.");
        }
    }

    private static string? Attribute(XElement element, string name)
        => element.Attributes().FirstOrDefault(attribute => attribute.Name.LocalName == name)?.Value;

    private static string? ChildValue(XElement element, string name)
        => element.Elements().FirstOrDefault(child => child.Name.LocalName == name)?.Value;

    private static bool ContainsAll(string? value)
        => value?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(static token => token.Equals("all", StringComparison.OrdinalIgnoreCase)) == true;

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value;
}
