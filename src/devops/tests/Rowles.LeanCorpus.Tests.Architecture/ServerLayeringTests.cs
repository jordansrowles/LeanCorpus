using System.Text.RegularExpressions;
using System.Xml.Linq;
using Rowles.LeanCorpus.Tests.Architecture.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Architecture;

public sealed class ServerLayeringTests
{
    [Fact]
    public void Client_requires_neither_the_engine_nor_an_AspNetCore_host()
    {
        const string client = "Rowles.LeanCorpus.Server.Client";
        AssertDoesNotReference(client, "Rowles.LeanCorpus.Server.Core", "Rowles.LeanCorpus.Server.AspNetCore", "core/Rowles.LeanCorpus/");
        Assert.DoesNotContain(LoadProject(client).Descendants("FrameworkReference"),
            reference => (string?)reference.Attribute("Include") == "Microsoft.AspNetCore.App");
    }

    [Fact]
    public void Failure_codes_are_written_out_only_in_the_catalogue()
    {
        string server = RepositoryPaths.FromRoot("src", "server");
        string catalogue = Path.Combine(server, "Rowles.LeanCorpus.Server.Abstractions", "Contracts", "Common", "ApiFailureCodes.cs");
        string[] codes = [.. Regex.Matches(File.ReadAllText(catalogue), "const string \\w+ = (\"[a-z_]+\");", RegexOptions.None, TimeSpan.FromSeconds(5)).Select(static match => match.Groups[1].Value)];
        Assert.NotEmpty(codes);
        // The client does not reference the contracts, and the audit log names a file after who wrote to it.
        string[] allowed = ["ApiFailureCodes.cs", "LeanCorpusClient.cs", "AuditFileSet.cs"];

        var failures = Directory.EnumerateDirectories(server, "Rowles.LeanCorpus.Server.*")
            .SelectMany(static project => Directory.EnumerateFiles(project, "*", SearchOption.AllDirectories))
            .Where(static file => Path.GetExtension(file) is ".cs" or ".razor")
            .Where(file => !allowed.Contains(Path.GetFileName(file)))
            .Where(file => !Path.GetRelativePath(server, file).Split(Path.DirectorySeparatorChar).Any(static part => part is "obj" or "bin"))
            .SelectMany(file =>
            {
                string source = File.ReadAllText(file);
                return codes.Where(code => source.Contains(code, StringComparison.Ordinal)).Select(code => $"{Path.GetRelativePath(server, file)}: {code}");
            });

        RuleAssert.Empty("Use the ApiFailureCodes constant instead of writing out:", failures);
    }

    [Fact]
    public void Server_Abstractions_must_not_reference_concrete_layers() =>
        AssertDoesNotReference("Rowles.LeanCorpus.Server.Abstractions", "Rowles.LeanCorpus.Server.Core", "Rowles.LeanCorpus.Server.AspNetCore", "Rowles.LeanCorpus.Server.Grpc", "Rowles.LeanCorpus.Server.Studio", "Rowles.LeanCorpus.Server.Local");

    [Fact]
    public void Server_Core_must_not_reference_transports_or_composition_layers() =>
        AssertDoesNotReference("Rowles.LeanCorpus.Server.Core", "Rowles.LeanCorpus.Server.AspNetCore", "Rowles.LeanCorpus.Server.Grpc", "Rowles.LeanCorpus.Server.Studio", "Rowles.LeanCorpus.Server.Local");

    [Fact]
    public void Reusable_Server_layers_must_not_reference_Studio()
    {
        AssertDoesNotReference("Rowles.LeanCorpus.Server.Abstractions", "Rowles.LeanCorpus.Server.Studio");
        AssertDoesNotReference("Rowles.LeanCorpus.Server.Core", "Rowles.LeanCorpus.Server.Studio");
        AssertDoesNotReference("Rowles.LeanCorpus.Server.AspNetCore", "Rowles.LeanCorpus.Server.Studio");
        AssertDoesNotReference("Rowles.LeanCorpus.Server.Grpc", "Rowles.LeanCorpus.Server.Studio");
    }
    [Fact]
    public void Admin_UI_must_reference_only_the_service_contracts() =>
        AssertDoesNotReference("Rowles.LeanCorpus.Server.AdminUI", "Rowles.LeanCorpus.Server.Core", "Rowles.LeanCorpus.Server.AspNetCore", "Rowles.LeanCorpus.Server.Grpc", "Rowles.LeanCorpus.Server.Studio", "Rowles.LeanCorpus.Server.Local", "Rowles.LeanCorpus.DI", "core/Rowles.LeanCorpus/");

    [Fact]
    public void Admin_UI_DI_adapter_must_not_reference_the_server_runtime_or_transports() =>
        AssertDoesNotReference("Rowles.LeanCorpus.Server.AdminUI.DI", "Rowles.LeanCorpus.Server.Core", "Rowles.LeanCorpus.Server.AspNetCore", "Rowles.LeanCorpus.Server.Grpc", "Rowles.LeanCorpus.Server.Studio", "Rowles.LeanCorpus.Server.Local");

    [Theory]
    [InlineData("core", "Rowles.LeanCorpus")]
    [InlineData("core", "Rowles.LeanCorpus.DI")]
    [InlineData("core", "Rowles.LeanCorpus.Options")]
    [InlineData("server", "Rowles.LeanCorpus.Server.Client")]
    [InlineData("server", "Rowles.LeanCorpus.Server.Abstractions")]
    [InlineData("server", "Rowles.LeanCorpus.Server.Core")]
    [InlineData("server", "Rowles.LeanCorpus.Server.AspNetCore")]
    [InlineData("server", "Rowles.LeanCorpus.Server.Grpc")]
    [InlineData("server", "Rowles.LeanCorpus.Server.Security")]
    [InlineData("server", "Rowles.LeanCorpus.Server.AdminUI.DI")]
    public void Fluent_UI_stays_in_the_UI_packages(string area, string project)
    {
        // Only the Admin UI and Studio render UI; the engine, client, hosting and adapter packages stay free of it.
        string[] packages = XDocument.Load(RepositoryPaths.FromRoot("src", area, project, $"{project}.csproj"))
            .Descendants("PackageReference")
            .Select(static reference => (string?)reference.Attribute("Include"))
            .OfType<string>()
            .ToArray();
        Assert.DoesNotContain(packages, static package => package.StartsWith("Microsoft.FluentUI.", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(GetProjectReferencesFrom(area, project), static reference =>
            reference.Contains("Rowles.LeanCorpus.Server.AdminUI.csproj", StringComparison.OrdinalIgnoreCase) ||
            reference.Contains("Rowles.LeanCorpus.Server.Studio.csproj", StringComparison.OrdinalIgnoreCase));
    }

    private static string[] GetProjectReferencesFrom(string area, string project) => XDocument.Load(RepositoryPaths.FromRoot("src", area, project, $"{project}.csproj"))
        .Descendants("ProjectReference")
        .Select(static reference => (string?)reference.Attribute("Include"))
        .OfType<string>()
        .ToArray();

    private static void AssertDoesNotReference(string project, params string[] forbiddenProjects)
    {
        string[] references = GetProjectReferences(project);
        foreach (string forbidden in forbiddenProjects)
            Assert.DoesNotContain(references, reference => reference.Contains(forbidden["Rowles.".Length..], StringComparison.OrdinalIgnoreCase));
    }

    private static string[] GetProjectReferences(string project) => LoadProject(project)
        .Descendants()
        .Where(static element => element.Name.LocalName is "ProjectReference" or "PackageReference" or "Reference")
        .Select(static reference => (string?)reference.Attribute("Include"))
        .OfType<string>()
        .ToArray();

    private static XDocument LoadProject(string project) => XDocument.Load(RepositoryPaths.FromRoot(
        "src", "server", project, $"{project}.csproj"));
}
