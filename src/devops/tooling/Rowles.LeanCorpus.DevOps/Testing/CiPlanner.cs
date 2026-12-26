using System.Text.Json.Nodes;
using Rowles.LeanCorpus.DevOps.Configuration;

namespace Rowles.LeanCorpus.DevOps.Testing;

internal static class CiPlanner
{
    internal static JsonObject Create(DevOpsConfiguration configuration, IReadOnlyList<string> paths, string profile)
    {
        if (profile is not ("pr" or "observe"))
            throw new ArgumentException("Select pr or observe.", nameof(profile));

        bool studio = configuration.TestSuites.ContainsKey("server-studio-functional");
        bool docs = paths.Any(IsDocumentation);
        bool docsOnly = docs && paths.All(IsDocumentation);
        var reasons = new List<string>();
        AffectedTestSelection? selection = null;
        try
        {
            selection = AffectedSelectionService.MapChangedPaths(configuration.TestSuites, configuration.CodeAreas, paths);
        }
        catch (InvalidOperationException ex)
        {
            reasons.Add(ex.Message);
        }

        bool shared = paths.Any(IsSharedInput);
        if (shared) reasons.Add("A shared build, workflow or source input can affect multiple consumers.");
        bool broad = shared || selection is null && !docsOnly;
        bool browser = selection?.AreasBySuite.Keys.Any(key => configuration.TestSuites[key].RequiresBrowser) == true;
        if (browser) reasons.Add("Browser suites run in dedicated jobs. Run the complete non-browser suites separately.");

        bool Target(string area) => selection?.Targets.Contains(area, StringComparer.OrdinalIgnoreCase) == true;
        bool Suite(string name) => selection?.AreasBySuite.ContainsKey(name) == true;
        bool windows = Target("core:Store") || Target("core:Index") || Target("core:CodecKit") ||
            paths.Any(p => p.StartsWith("src/server/", StringComparison.Ordinal) ||
                           p.Contains("Windows", StringComparison.OrdinalIgnoreCase));
        bool packages = Suite("sourcegen") || paths.Any(p => p.StartsWith("src/core/Rowles.LeanCorpus.Compression.", StringComparison.Ordinal));
        bool orchard = Suite("server-orchard") || Suite("server-orchard-functional") || Suite("server-abstractions");
        bool serverUi = Suite("server-studio-functional") || Suite("server-abstractions") ||
            paths.Any(p => p.Contains("Studio", StringComparison.OrdinalIgnoreCase));
        var all = new List<string>();
        var requested = new List<string>();
        void Include(string job, bool required)
        {
            all.Add(job);
            if (broad || required) requested.Add(job);
        }

        Include("linux-tests", selection is not null);
        Include("windows-tests", windows);
        Include("engine-browser-linux", Suite("browser") || Suite("text") ||
            paths.Any(p => p.StartsWith("src/core/Rowles.LeanCorpus/", StringComparison.Ordinal) ||
                           p.StartsWith("src/core/langs/", StringComparison.Ordinal)));
        Include("coverage", paths.Any(p => p.Contains("Coverage", StringComparison.OrdinalIgnoreCase)));
        Include("docs-site", docs || Suite("docs-site"));
        Include("package-validation", packages);
        Include("package-consumer", packages);
        Include("native-abi", Suite("abi") || paths.Any(p => p.StartsWith("src/native/", StringComparison.Ordinal) ||
                           p.StartsWith("src/core/Rowles.LeanCorpus/", StringComparison.Ordinal) ||
                           p.StartsWith("src/core/Rowles.Text/", StringComparison.Ordinal) ||
                           p.StartsWith("src/examples/Rowles.NativeABI.", StringComparison.Ordinal) ||
                           p.StartsWith("src/devops/tests/Rowles.NativeABI.", StringComparison.Ordinal)));
        Include("orchard-browser-linux", orchard);
        Include("orchard-browser-windows", orchard);
        if (studio) Include("studio-browser-linux", serverUi);

        string proposedSuite = !broad && !browser && selection is not null
            ? "affected" : requested.Contains("linux-tests") ? "all" : "none";
        bool observe = profile == "observe";
        if (docsOnly && selection is null) reasons.Add("Documentation is validated by the site job.");
        return new JsonObject
        {
            ["schemaVersion"] = 1,
            ["profile"] = profile,
            ["paths"] = Strings(paths),
            ["targets"] = Strings(selection?.Targets ?? []),
            ["reasons"] = Strings(reasons),
            ["proposedJobs"] = Strings(requested),
            ["proposedSuite"] = proposedSuite,
            ["jobs"] = Strings(observe ? all : requested),
            ["suite"] = observe ? "all" : proposedSuite,
            ["frameworks"] = Strings(["net10.0", "net11.0"]),
            ["always"] = Strings(["bootstrap", "architecture", "platform-smoke", "linux-x64-aot"])
        };
    }

    private static JsonArray Strings(IEnumerable<string> values) =>
        new(values.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());

    private static bool IsDocumentation(string path) =>
        path.StartsWith("docs/", StringComparison.Ordinal) || path.StartsWith("changelog/", StringComparison.Ordinal) ||
        path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("src/devops/tests/Rowles.LeanCorpus.Tests.Docs/", StringComparison.Ordinal);

    private static bool IsSharedInput(string path) =>
        path.StartsWith(".github/", StringComparison.Ordinal) || path.StartsWith(".config/", StringComparison.Ordinal) ||
        path.StartsWith("src/devops/tooling/", StringComparison.Ordinal) ||
        path.Contains("Tests.Shared/", StringComparison.Ordinal) || path.Contains("Tests.Core/Foundation/", StringComparison.Ordinal) ||
        path.EndsWith(".props", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".targets", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ||
        path is "global.json" or "devops.ps1" or "NuGet.config";
}
