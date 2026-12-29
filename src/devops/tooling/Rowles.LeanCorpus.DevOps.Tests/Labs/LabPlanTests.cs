using System.Text.Json;
using System.Text.Json.Nodes;
using Rowles.LeanCorpus.DevOps.Labs;
using Rowles.LeanCorpus.Labs;

namespace Rowles.LeanCorpus.DevOps.Tests.Labs;

public sealed class LabPlanTests : IDisposable
{
    private readonly string root = RepositoryTemporaryStorage.NewPath("devops-tests", "lab-");
    private readonly string playlist;
    private readonly string definition;
    public LabPlanTests()
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "worker.csproj"), "<Project />");
        playlist = Path.Combine(root, "playlist.json");
        definition = Path.Combine(root, "test.lab.json");
        File.WriteAllText(playlist, """{"schemaVersion":1,"name":"test","labs":[{"definition":"test.lab.json"}]}""");
        File.WriteAllText(definition, """
            {"schemaVersion":1,"name":"test","workload":{"project":"worker.csproj","framework":"net10.0","entrypoint":"worker.dll"},
             "scenarios":[{"id":"W00","timeoutSeconds":2,"parameters":{"seed":42,"nested":{"a":1}}}],
             "profiles":[{"id":"A","parameters":{"nested":{"b":2}}},{"id":"B","runtimeConfig":{"System.GC.Server":false}}],
             "repeatBlocks":2,"sequence":[{"scenario":"W00","profile":"A","label":"A1"},{"scenario":"W00","profile":"B"},{"scenario":"W00","profile":"B"},{"scenario":"W00","profile":"A","label":"A2"}]}
            """);
    }

    [Fact]
    public void ExpandsWholeBlocksAndReplacesNestedParametersWithoutWrites()
    {
        var files = Entries();
        var plan = Resolve();
        Assert.Equal(["A", "B", "B", "A", "A", "B", "B", "A"], plan.Runs.Select(r => r.Profile));
        Assert.Equal(Enumerable.Range(1, 8), plan.Runs.Select(r => r.Ordinal));
        Assert.Equal(16, plan.MaximumChildSeconds);
        Assert.Equal(42, plan.Runs[0].Parameters["seed"].GetInt32());
        Assert.Equal("{\"b\":2}", plan.Runs[0].Parameters["nested"].GetRawText());
        Assert.Equal(files, Entries());
    }

    [Theory]
    [InlineData("schemaVersion", "2")]
    [InlineData("repeatBlocks", "10001")]
    [InlineData("sequence", "[]")]
    [InlineData("profiles", "[{\"id\":\"A\"},{\"id\":\"A\"}]")]
    [InlineData("profiles", "[{\"id\":\"A\",\"runtimeConfig\":{\"System.GC.HeapHardLimitPercent\":50}}]")]
    [InlineData("profiles", "[{\"id\":\"A\",\"runtimeConfig\":{\"System.GC.Server\":1}}]")]
    [InlineData("scenarios", "[{\"id\":\"W00\",\"timeoutSeconds\":0}]")]
    [InlineData("sourceRevision", "\"different\"")]
    [InlineData("fixtures", "[\"missing.bin\"]")]
    [InlineData("profileCatalogue", "\"old.json\"")]
    public void RejectsInvalidOrRetiredContracts(string key, string json)
    {
        var document = JsonNode.Parse(File.ReadAllText(definition))!.AsObject();
        document[key] = JsonNode.Parse(json);
        Assert.NotNull(Resolve());
        File.WriteAllText(definition, document.ToJsonString());
        var exception = Assert.ThrowsAny<Exception>(() => Resolve());
        Assert.True(exception is InvalidDataException or JsonException or FileNotFoundException, exception.ToString());
    }

    [Theory]
    [InlineData("../outside.csproj")]
    [InlineData("/outside.csproj")]
    public void RejectsEscapingProjects(string project)
    {
        var document = JsonNode.Parse(File.ReadAllText(definition))!;
        document["workload"]!["project"] = project;
        File.WriteAllText(definition, document.ToJsonString());
        Assert.Throws<InvalidDataException>(() => Resolve());
    }

    [Theory]
    [InlineData("""{"schemaVersion":1,"schemaVersion":1,"name":"x","labs":[]}""", "schemaVersion")]
    [InlineData("""{"schemaVersion":1,"name":"test","labs":[{"definition":"test.lab.json","definition":"test.lab.json"}]}""", "definition")]
    public void RejectsDuplicateJsonKeys(string text, string key)
    {
        File.WriteAllText(playlist, text);
        Assert.Contains("Duplicate JSON property: " + key, Assert.Throws<InvalidDataException>(() => Resolve()).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsDuplicateJsonKeysDeepInADefinition()
    {
        string text = File.ReadAllText(definition);
        Assert.Contains("""{"a":1}""", text, StringComparison.Ordinal);
        File.WriteAllText(definition, text.Replace("""{"a":1}""", """{"a":1,"a":2}""", StringComparison.Ordinal));
        Assert.Contains("Duplicate JSON property: a", Assert.Throws<InvalidDataException>(() => Resolve()).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsEscapingSymbolicProject()
    {
        if (OperatingSystem.IsWindows()) return; // Creation privilege is not required for ordinary Windows validation.
        File.Delete(Path.Combine(root, "worker.csproj"));
        File.CreateSymbolicLink(Path.Combine(root, "worker.csproj"), "/etc/hosts");
        Assert.Throws<InvalidDataException>(() => Resolve());
    }

    [Fact]
    public void PreservesUnrelatedRuntimeOptionsAndSharedPublication()
    {
        var path = Path.Combine(root, "published.runtimeconfig.json");
        const string original = """{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"},"configProperties":{"unrelated":true,"System.GC.Server":true}}}""";
        File.WriteAllText(path, original);
        var config = LabRuntimePolicy.PrivateConfiguration(path, "net10.0", "10.0.14", new() { ["System.GC.Server"] = JsonSerializer.SerializeToElement(false) });
        using var actual = JsonDocument.Parse(config);
        Assert.True(actual.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties").GetProperty("unrelated").GetBoolean());
        Assert.False(actual.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties").GetProperty("System.GC.Server").GetBoolean());
        Assert.Equal(original, File.ReadAllText(path));
    }

    private string[] Entries() => Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
        .Select(static path => path + (File.Exists(path) ? File.ReadAllText(path) : "/")).ToArray();

    private LabPlan Resolve() => LabPlanner.Resolve(root, playlist, new string('a', 40), false, new string('b', 64));
    public void Dispose() => Directory.Delete(root, true);
}
