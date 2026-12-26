using System.Text.Json;
using System.Xml.Linq;
using Rowles.LeanCorpus.Tests.Architecture.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Architecture;

/// <summary>
/// Language packs hold data only (ADR056): they reference nothing, neither library references them,
/// and each carries its upstream licences and exactly the resources the manifest builds.
/// </summary>
public sealed class LanguagePackBoundaryTests
{
    private static readonly string LangsRoot = Path.Combine(RepositoryPaths.Root, "src", "core", "langs");

    private static string[] PackProjects => Directory.GetDirectories(LangsRoot)
        .Select(static directory => Path.Combine(directory, Path.GetFileName(directory) + ".csproj"))
        .Where(File.Exists)
        .Order(StringComparer.Ordinal)
        .ToArray();

    [Fact]
    public void Pack_identities_are_runtime_properties()
    {
        (Type Pack, string[] Names)[] packs =
        [
            (typeof(Rowles.LeanCorpus.Chinese.ChineseLexiconPack), ["Identity"]),
            (typeof(Rowles.LeanCorpus.Japanese.JapaneseLexiconPack), ["Identity"]),
            (typeof(Rowles.LeanCorpus.Korean.KoreanLexiconPack), ["Identity"]),
            (typeof(Rowles.LeanCorpus.SouthEastAsian.SouthEastAsianLexiconPack),
                ["ThaiIdentity", "LaoIdentity", "BurmeseIdentity", "KhmerIdentity"]),
        ];
        foreach (var (pack, names) in packs)
        {
            foreach (string name in names)
            {
                Assert.False(pack.GetField(name)?.IsLiteral ?? false, $"{pack.Name}.{name} must not be inlined into consumers.");
                var property = pack.GetProperty(name);
                Assert.NotNull(property);
                Assert.True(property.GetMethod!.IsStatic);
                Assert.Null(property.SetMethod);
                // The data's name and version, then the start of its SHA-256.
                Assert.Matches("^[a-z-]+/[0-9a-z.-]+\\+sha256:[0-9a-f]{16}$", (string)property.GetValue(null)!);
            }
        }
    }

    [Fact]
    public void Language_packs_reference_nothing()
    {
        Assert.Equal(4, PackProjects.Length);
        var failures = new List<string>();
        foreach (string path in PackProjects)
        {
            var project = XDocument.Load(path);
            string name = Path.GetFileNameWithoutExtension(path);
            if (project.Descendants("ProjectReference").Any() || project.Descendants("PackageReference").Any())
                failures.Add($"{name} has a project or package reference.");

            var imports = project.Descendants("Import").Select(static import => ((string?)import.Attribute("Project"))?.Replace('\\', '/')).ToArray();
            if (!imports.Contains("../LanguagePack.props") || !imports.Contains("../LanguagePack.targets"))
                failures.Add($"{name} does not import the shared language pack props and targets.");
        }

        var shared = XDocument.Load(Path.Combine(LangsRoot, "LanguagePack.props"));
        if (shared.Descendants("ProjectReference").Any() || shared.Descendants("PackageReference").Any())
            failures.Add("LanguagePack.props adds a reference.");
        var targets = XDocument.Load(Path.Combine(LangsRoot, "LanguagePack.targets"));
        if (targets.Descendants("ProjectReference").Any() || targets.Descendants("PackageReference").Any())
            failures.Add("LanguagePack.targets adds a reference.");

        RuleAssert.Empty("Language packs must hold data only:", failures);
    }

    [Fact]
    public void Analysis_libraries_reference_no_language_pack()
    {
        string[] libraries =
        [
            "src/core/Rowles.LeanCorpus/Rowles.LeanCorpus.csproj",
            "src/core/Rowles.Text/Rowles.Text.csproj",
        ];

        var failures = libraries
            .SelectMany(static library => XDocument.Load(Path.Combine(RepositoryPaths.Root, library))
                .Descendants()
                .Where(static item => item.Name.LocalName is "ProjectReference" or "PackageReference")
                .Select(static reference => (string?)reference.Attribute("Include"))
                .OfType<string>()
                .Where(static include => include.Replace('\\', '/').Contains("/langs/", StringComparison.Ordinal)
                    || PackProjects.Any(pack => include.EndsWith(Path.GetFileNameWithoutExtension(pack)["Rowles.".Length..], StringComparison.OrdinalIgnoreCase)))
                .Select(include => $"{library} references {include}"))
            .Concat(ArchitectureContext.CoreAssembly.GetReferencedAssemblies()
                .Where(static assembly => assembly.Name is "Rowles.LeanCorpus.Chinese" or "Rowles.LeanCorpus.Japanese"
                    or "Rowles.LeanCorpus.Korean" or "Rowles.LeanCorpus.SouthEastAsian")
                .Select(static assembly => $"LeanCorpus references {assembly.Name}"));

        RuleAssert.Empty("LeanCorpus and Rowles.Text must not reference a language pack:", failures);
    }

    [Fact]
    public void Language_packs_promise_AOT_and_both_frameworks()
    {
        var props = XDocument.Load(Path.Combine(LangsRoot, "LanguagePack.props"));

        Assert.Equal("true", props.Descendants("IsAotCompatible").Single().Value.Trim());
        Assert.Equal("net10.0;net11.0", props.Descendants("TargetFrameworks").Single().Value.Trim());
        // No pack sets them again for itself.
        Assert.Equal(4, PackProjects.Length);
        Assert.All(PackProjects, static path => Assert.DoesNotContain(XDocument.Load(path).Descendants(), static element =>
            element.Name.LocalName is "IsAotCompatible" or "TargetFramework" or "TargetFrameworks"));
    }

    [Fact]
    public void Language_packs_carry_their_licences_and_manifest_resources()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(LangsRoot, "lexicons.json")));
        var expected = manifest.RootElement.GetProperty("packs").EnumerateArray().ToDictionary(
            static pack => pack.GetProperty("id").GetString()!,
            static pack => pack.GetProperty("resources").EnumerateArray()
                .Select(static resource => resource.GetProperty("resource").GetString()!)
                .Order(StringComparer.Ordinal)
                .ToArray(),
            StringComparer.Ordinal);

        var failures = new List<string>();
        foreach (string path in PackProjects)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            string directory = Path.GetDirectoryName(path)!;
            string licences = Path.Combine(directory, "licences");
            if (!Directory.Exists(licences) || !Directory.EnumerateFiles(licences).Any(static file => new FileInfo(file).Length > 0))
                failures.Add($"{name} has no upstream licence files.");
            if (!File.Exists(Path.Combine(directory, "README.md")))
                failures.Add($"{name} has no README.md.");

            var resources = XDocument.Load(path).Descendants("LexiconResource")
                .Select(static item => (string?)item.Attribute("Include"))
                .OfType<string>()
                .Order(StringComparer.Ordinal)
                .ToArray();
            if (!expected.TryGetValue(name, out var manifestResources) || !resources.SequenceEqual(manifestResources, StringComparer.Ordinal))
                failures.Add($"{name} embeds [{string.Join(", ", resources)}], which does not match lexicons.json.");
        }

        RuleAssert.Empty("Language packs must ship their licences and the manifest's resources:", failures);
        // The data is built, not checked in, so a pack without it must not reach a package.
        var required = Assert.Single(XDocument.Load(Path.Combine(LangsRoot, "LanguagePack.targets")).Descendants("Target"),
            static target => (string?)target.Attribute("Name") == "RequireLexiconDataForPack");
        Assert.Equal("GenerateNuspec", (string?)required.Attribute("BeforeTargets"));
        Assert.Null(required.Attribute("Condition"));
        Assert.Equal("!Exists('$(LexiconDataDirectory)%(LexiconResource.Identity)')", (string?)Assert.Single(required.Elements("Error")).Attribute("Condition"));
    }
}
