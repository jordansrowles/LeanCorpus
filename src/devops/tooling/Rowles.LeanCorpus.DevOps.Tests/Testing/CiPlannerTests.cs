using System.Text.Json.Nodes;
using Rowles.LeanCorpus.DevOps.Configuration;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Testing;

namespace Rowles.LeanCorpus.DevOps.Tests.Testing;

public sealed class CiPlannerTests
{
    private static JsonObject Plan(string profile, params string[] paths)
    {
        var root = RepositoryPaths.Resolve(null, Directory.GetCurrentDirectory(), AppContext.BaseDirectory).RepositoryRoot;
        return CiPlanner.Create(new ConfigurationLoader(root).Load(), paths, profile);
    }

    private static string[] Items(JsonObject plan, string key) =>
        plan[key]!.AsArray().Select(node => node!.GetValue<string>()).ToArray();

    [Theory]
    [InlineData("src/core/Rowles.LeanCorpus/Store/IndexInput.cs")]
    [InlineData("src/core/Rowles.LeanCorpus/Index/Indexer/IndexWriter.cs")]
    [InlineData("src/core/Rowles.LeanCorpus/Codecs/CodecKit/CodecContext.cs")]
    public void StorageAndWriterChangesKeepWindows(string path)
    {
        var plan = Plan("pr", path);
        Assert.Equal("affected", plan["suite"]!.GetValue<string>());
        Assert.Contains("engine-browser-linux", Items(plan, "jobs"));
        Assert.Contains("windows-tests", Items(plan, "jobs"));
        Assert.Contains("linux-tests", Items(plan, "jobs"));
    }

    [Fact]
    public void TheVerifyJobWaitsForEveryJobAPlanCanChoose()
    {
        string root = RepositoryPaths.Resolve(null, Directory.GetCurrentDirectory(), AppContext.BaseDirectory).RepositoryRoot;
        string[] workflow = File.ReadAllLines(Path.Combine(root, ".github", "workflows", "build.yml"));
        const string needs = "    needs: [";
        string line = workflow.SkipWhile(static line => line != "  verify:").First(static line => line.StartsWith(needs, StringComparison.Ordinal));
        string[] awaited = line[needs.Length..].TrimEnd(']').Split(", ");

        // A change to a shared file chooses every job.
        string[] planned = Items(Plan("pr", "Directory.Packages.props"), "jobs");

        Assert.Contains("linux-tests", planned);
        Assert.Empty(planned.Except(awaited));
    }

    [Fact]
    public void SharedTextSourceSelectsBothConsumers()
    {
        var plan = Plan("pr", "src/core/Rowles.Text/Analysis/Filters/Example.cs");
        Assert.Contains("text:Filters", Items(plan, "targets"));
        Assert.Contains("core:TextIntegration", Items(plan, "targets"));
    }

    [Fact]
    public void DocumentationKeepsSiteChecksWithoutCollectingCoverage()
    {
        var plan = Plan("pr", "docs/content/contributors/testing/index.md");
        Assert.Contains("docs-site", Items(plan, "jobs"));
        Assert.DoesNotContain("coverage", Items(plan, "jobs"));
    }

    [Theory]
    [InlineData("Directory.Packages.props")]
    [InlineData("src/devops/tests/Rowles.LeanCorpus.Tests.Shared/Chaos/Example.cs")]
    [InlineData(".github/workflows/build.yml")]
    [InlineData("unknown/new.file")]
    public void UncertainChangesBroadenEvenAlongsideAMappedFile(string path)
    {
        var plan = Plan("pr", "src/core/Rowles.LeanCorpus/Search/A.cs", path);
        Assert.Equal("all", plan["suite"]!.GetValue<string>());
        Assert.Contains("package-consumer", Items(plan, "jobs"));
        Assert.Contains("orchard-browser-windows", Items(plan, "jobs"));
        Assert.Contains("docs-site", Items(plan, "jobs"));
        Assert.NotEmpty(Items(plan, "reasons"));
    }

    [Fact]
    public void EmptyDiffCannotProduceAnEmptyRun()
    {
        var plan = Plan("pr");
        Assert.Contains("linux-tests", Items(plan, "jobs"));
        Assert.Contains("windows-tests", Items(plan, "jobs"));
    }

    [Fact]
    public void ObserveKeepsProposedAndActualSelectionsSeparate()
    {
        const string path = "src/core/Rowles.LeanCorpus/Search/Example.cs";
        var plan = Plan("observe", path);
        Assert.Equal(Items(Plan("pr", path), "jobs"), Items(plan, "proposedJobs"));
        Assert.Contains("windows-tests", Items(plan, "jobs"));
        Assert.Equal("all", plan["suite"]!.GetValue<string>());
        Assert.Equal("affected", plan["proposedSuite"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("src/devops/tests/Rowles.NativeABI.Tests/RuntimeTests.cs", true)]
    [InlineData("src/native/Rowles.NativeABI/Runtime/NativeBuffer.cs", true)]
    [InlineData("src/devops/tests/Rowles.NativeABI.Tests/LineIndexExampleTests.cs", true)]
    [InlineData("src/native/Rowles.LeanCorpus.Native/tests/engine.py", true)]
    [InlineData("src/examples/Rowles.NativeABI.Example.LineIndex/lines.c", true)]
    [InlineData("src/core/Rowles.LeanCorpus/Search/Example.cs", true)]
    [InlineData("src/core/Rowles.Text/Analysis/Example.cs", true)]
    [InlineData("src/server/Rowles.LeanCorpus.Server.Core/Example.cs", false)]
    public void NativeLibraryChangesRunItsPublishedClients(string path, bool expected) =>
        Assert.Equal(expected, Items(Plan("pr", path), "jobs").Contains("native-abi"));

    [Fact]
    public void BrowserChangesRunOnDedicatedWorkers()
    {
        var plan = Plan("pr", "src/server/Rowles.LeanCorpus.OrchardCore.Search/Example.cs");
        Assert.Contains("orchard-browser-linux", Items(plan, "jobs"));
        Assert.Contains("orchard-browser-windows", Items(plan, "jobs"));
        Assert.Equal("all", plan["suite"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("src/server/Rowles.LeanCorpus.Server.Studio/Example.cs")]
    [InlineData("src/server/Rowles.LeanCorpus.Server.AdminUI/Example.cs")]
    public void StudioChangesRequireBrowserValidation(string path)
    {
        var plan = Plan("pr", path);
        Assert.Contains("server-studio-functional:Functional", Items(plan, "targets"));
        Assert.Contains("studio-browser-linux", Items(plan, "jobs"));
        Assert.Contains("windows-tests", Items(plan, "jobs"));
    }
}
