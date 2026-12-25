using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Rowles.LeanCorpus.Tests.Architecture.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Architecture;

public sealed class TelemetryRegistrationTests
{
    [Fact]
    public void Production_sites_match_the_registered_scopes_and_instruments()
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(
            RepositoryPaths.FromRoot(".config", "devops", "telemetry-contract.json")));
        var root = document.RootElement;
        var expected = new List<string>();
        foreach (var item in root.GetProperty("producers").EnumerateArray())
        {
            string? kind = item.GetProperty("kind").GetString();
            if (kind == "PrivateMeterFactoryRoute")
                kind = "Meter";
            expected.Add($"{item.GetProperty("path")} {kind}");
        }
        foreach (var item in root.GetProperty("instruments").EnumerateArray())
        {
            expected.Add($"{item.GetProperty("path")} {item.GetProperty("kind")} {item.GetProperty("name")}");
        }

        var actual = new List<string>();
        foreach (string file in Directory.EnumerateFiles(RepositoryPaths.FromRoot("src"), "*.cs", SearchOption.AllDirectories))
        {
            string path = Path.GetRelativePath(RepositoryPaths.Root, file).Replace('\\', '/');
            if (path.Split('/').Any(part => part is "obj" or "bin" or "tests" ||
                part.Contains(".Tests", StringComparison.Ordinal) || part.Contains("Benchmarks", StringComparison.Ordinal) ||
                part.EndsWith("FunctionalTests", StringComparison.Ordinal)))
                continue;
            string source = File.ReadAllText(file);
            if (source.Contains("Meter", StringComparison.Ordinal) || source.Contains("ActivitySource", StringComparison.Ordinal)
                || source.Contains("CreateCounter", StringComparison.Ordinal) || source.Contains("CreateHistogram", StringComparison.Ordinal))
                actual.AddRange(Sites(source).Select(site => $"{path} {site}"));
        }
        Assert.Equal(expected.Order(StringComparer.Ordinal).ToArray(), actual.Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Inventory_matches_the_branch_profile_and_schema()
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(
            RepositoryPaths.FromRoot(".config", "devops", "telemetry-contract.json")));
        using var schema = JsonDocument.Parse(File.ReadAllBytes(
            RepositoryPaths.FromRoot(".config", "devops", "telemetry-contract.schema.json")));
        var root = document.RootElement;
        var properties = schema.RootElement.GetProperty("properties");
        Assert.Equal(properties.GetProperty("schemaVersion").GetProperty("const").GetInt32(),
            root.GetProperty("schemaVersion").GetInt32());
        foreach (var key in schema.RootElement.GetProperty("required").EnumerateArray())
        {
            var entries = root.GetProperty(key.GetString()!);
            if (entries.ValueKind != JsonValueKind.Array)
                continue;
            var required = properties.GetProperty(key.GetString()!).GetProperty("items").GetProperty("required");
            foreach (var entry in entries.EnumerateArray())
                foreach (var field in required.EnumerateArray())
                    Assert.True(entry.TryGetProperty(field.GetString()!, out _), $"{key} missing {field}");
        }

        var instruments = root.GetProperty("instruments").EnumerateArray().ToArray();
        Assert.Distinct(instruments.Select(item => item.GetProperty("name").GetString()));
        foreach (var producer in root.GetProperty("producers").EnumerateArray())
        {
            Assert.True(File.Exists(RepositoryPaths.FromRoot(producer.GetProperty("project").GetString()!)));
            Assert.Equal("informational without build metadata", producer.GetProperty("version").GetString());
        }
        foreach (var span in root.GetProperty("delegatedActivities").EnumerateArray())
        {
            var source = File.ReadAllText(RepositoryPaths.FromRoot("src/server/Rowles.LeanCorpus.OrchardCore.Search/Diagnostics/OrchardTelemetryIdentity.cs"));
            Assert.Contains(span.GetProperty("name").GetString()!, source, StringComparison.Ordinal);
        }
        foreach (var item in instruments)
        {
            string tags = item.GetProperty("tags").GetString()!;
            Assert.DoesNotContain("index.legacy_segment_count", tags, StringComparison.Ordinal);
            Assert.DoesNotContain("index", tags.Split(',', StringSplitOptions.TrimEntries));
            Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("description").GetString()));
        }
        foreach (var item in root.GetProperty("privateProjections").EnumerateArray())
            Assert.DoesNotContain(instruments, i => i.GetProperty("name").GetString() == item.GetProperty("name").GetString());
        string mapping = File.ReadAllText(RepositoryPaths.FromRoot("src/server/Rowles.LeanCorpus.Server.Core/Diagnostics/ServerActivityNames.cs"));
        foreach (var operation in root.GetProperty("requestSpans").EnumerateObject())
            Assert.Contains($"OperationKind.{operation.Name} => \"{operation.Value}\"", mapping, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("using M = System.Diagnostics.Metrics.Meter; class A { M m = new(\"a\"); }", "Meter")]
    [InlineData("class A { object a = new System.Diagnostics.ActivitySource(\"a\"); }", "ActivitySource")]
    [InlineData("class A { void F(IMeterFactory factory) => factory.Create(\"a\"); }", "MeterFactoryRoute")]
    [InlineData("class A { void F() => m.CreateHistogram<int>(name); }", "Histogram <dynamic>")]
    public void Discovers_construction_forms(string source, string expected) =>
        Assert.Equal(expected, Assert.Single(Sites(source)));

    private static IEnumerable<string> Sites(string source)
    {
        var root = CSharpSyntaxTree.ParseText(source).GetCompilationUnitRoot();
        var aliases = root.Usings.Where(u => u.Alias is not null && u.Name is not null)
            .ToDictionary(u => u.Alias!.Name.Identifier.ValueText, u => u.Name!.ToString().Split('.').Last());
        var factories = root.DescendantNodes().OfType<ParameterSyntax>()
            .Where(p => p.Type?.ToString().TrimEnd('?').EndsWith("IMeterFactory", StringComparison.Ordinal) == true)
            .Select(p => p.Identifier.ValueText).ToHashSet(StringComparer.Ordinal);

        foreach (var creation in root.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
        {
            string? type = creation is ObjectCreationExpressionSyntax explicitCreation
                ? explicitCreation.Type.ToString()
                : creation.FirstAncestorOrSelf<VariableDeclarationSyntax>()?.Type.ToString();
            if (type is null)
                continue;
            string name = type.Split('.').Last();
            name = aliases.GetValueOrDefault(name, name);
            if (name is "Meter" or "ActivitySource")
                yield return name;
        }

        foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (call.Expression is not MemberAccessExpressionSyntax member)
                continue;
            string method = member.Name.Identifier.ValueText;
            if (method == "Create" && factories.Contains(member.Expression.ToString()))
                yield return "MeterFactoryRoute";
            if (method is "CreateCounter" or "CreateHistogram" or "CreateUpDownCounter" or "CreateObservableGauge"
                or "CreateObservableCounter" or "CreateObservableUpDownCounter" or "CreateGauge")
            {
                var argument = call.ArgumentList.Arguments.FirstOrDefault()?.Expression;
                string name = argument is LiteralExpressionSyntax literal ? literal.Token.ValueText : "<dynamic>";
                yield return $"{method[6..]} {name}";
            }
        }
    }
}
