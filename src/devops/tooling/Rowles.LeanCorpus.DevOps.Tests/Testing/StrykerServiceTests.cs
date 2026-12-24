using System.Text.Json.Nodes;
using Rowles.LeanCorpus.DevOps.Commands;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Terminal;
using Rowles.LeanCorpus.DevOps.Testing;

namespace Rowles.LeanCorpus.DevOps.Tests.Testing;

public sealed class StrykerServiceTests
{
    private const string Target = "Index/CommitFileFormat.cs";
    private static string Root => RepositoryPaths.Resolve(null, Directory.GetCurrentDirectory(), AppContext.BaseDirectory).RepositoryRoot;

    [Theory]
    [InlineData(null, false)]
    [InlineData(Target, true)]
    [InlineData("**/*.cs", false)]
    [InlineData("../Index/CommitFileFormat.cs", false)]
    public async Task InvalidSelectionNeverStartsATool(string? file, bool all)
    {
        var runner = new RecordingRunner();
        var result = await new StrykerService(runner, TextWriter.Null).ExecuteAsync(Root,
            new(null, File: file, All: all), TestContext.Current.CancellationToken);
        Assert.Equal(OutcomeKind.ValidationFailure, result.Outcome);
        Assert.Null(runner.Request);
    }

    [Fact]
    public async Task InspectionDoesNotStartATool()
    {
        var runner = new RecordingRunner();
        var service = new StrykerService(runner, TextWriter.Null);
        var token = TestContext.Current.CancellationToken;
        var list = await service.ExecuteAsync(Root, new(null, List: true), token);
        Assert.Contains(Target, list.Message, StringComparison.Ordinal);
        var preview = await service.ExecuteAsync(Root, new(null, All: true, DryRun: true), token);
        Assert.Equal(OutcomeKind.Success, preview.Outcome);
        Assert.DoesNotContain("--mutate", preview.Message, StringComparison.Ordinal);
        Assert.Null(runner.Request);
    }

    [Fact]
    public async Task NarrowRunPreservesProfileAndPropagatesFailure()
    {
        var runner = new RecordingRunner();
        var result = await new StrykerService(runner, TextWriter.Null).ExecuteAsync(Root,
            new(null, File: Target, Serial: true), TestContext.Current.CancellationToken);
        Assert.Equal(OutcomeKind.CommandFailure, result.Outcome);
        Assert.Equal(7, result.RawChildExitCode);
        var request = Assert.IsType<ProcessRequest>(runner.Request);
        Assert.Equal("dotnet", request.ExecutablePath);
        Assert.True(File.Exists(Path.Combine(request.WorkingDirectory, "stryker-config.json")));
        Assert.Equal(new[] { "tool", "exec", "dotnet-stryker@5.2.0", "--", "--skip-version-check",
            "--mutate", "**/" + Target, "--concurrency", "1", "--output", Path.GetDirectoryName(request.StandardOutputLogPath)! },
            request.Arguments);
    }

    [Fact]
    public void AreasCoverEveryCoreFileOnceAndLeaveOutGeneratedCode()
    {
        string core = Path.Combine(Root, "src", "core", "Rowles.LeanCorpus");
        var expected = Directory.EnumerateFiles(core, "*.cs", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(core, path).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(static path => !path.StartsWith("bin/", StringComparison.Ordinal) && !path.StartsWith("obj/", StringComparison.Ordinal));
        var areas = StrykerArea.All.Where(static area => area.Project == "Rowles.LeanCorpus.csproj").ToArray();

        Assert.All(areas, area => Assert.NotEmpty(area.Files(Root)));
        Assert.Equal(expected.Order(StringComparer.Ordinal), areas.SelectMany(area => area.Files(Root)).Order(StringComparer.Ordinal));

        var text = Assert.Single(StrykerArea.All, static area => area.Name == "Text").Files(Root);
        Assert.Contains("Analysis/Filters/CommonGramsFilter.cs", text);
        Assert.DoesNotContain(text, static path => path.Contains("/Generated/", StringComparison.Ordinal));
    }

    [Fact]
    public void EverySkippedSlowTestStillExists()
    {
        foreach (var (tests, project) in new[] { (StrykerArea.SlowCoreTests, "Rowles.LeanCorpus.Tests.Core"), (StrykerArea.SlowTextTests, "Rowles.Text.Tests") })
        {
            string folder = Path.Combine(Root, "src", "devops", "tests", project);
            foreach (string test in tests)
            {
                string[] parts = test.Split('.');
                Assert.Contains(Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories), path =>
                {
                    string source = File.ReadAllText(path);
                    return source.Contains($"class {parts[0]}", StringComparison.Ordinal) && (parts.Length == 1 || source.Contains($" {parts[1]}(", StringComparison.Ordinal));
                });
            }
        }
    }

    [Theory]
    [InlineData("Nowhere", null, false, null, false)]
    [InlineData("Index", "Store/IndexInput.cs", false, null, false)]
    [InlineData("Index", "../Store", false, null, false)]
    [InlineData("Index", "/", false, null, false)]
    [InlineData("Index", "Index/Index", false, null, false)]
    [InlineData("Index", "Index/Backup,Index/Nowhere", false, null, false)]
    [InlineData("Index", null, true, null, false)]
    [InlineData("Index", null, false, 0, false)]
    [InlineData("Index", null, false, 4, true)]
    public async Task InvalidAreaSelectionNeverStartsATool(string area, string? file, bool all, int? concurrency, bool serial)
    {
        var runner = new RecordingRunner();
        var result = await new StrykerService(runner, TextWriter.Null).ExecuteAsync(Root,
            new(null, File: file, All: all, Serial: serial, Area: area, Concurrency: concurrency), TestContext.Current.CancellationToken);
        Assert.Equal(OutcomeKind.ValidationFailure, result.Outcome);
        Assert.Null(runner.Request);
    }

    [Fact]
    public async Task AreaRunChangesOnlyTheScopeOfTheCriticalProfile()
    {
        var (request, settings) = await RunAreaAsync(new(null, File: "Index/Indexer", Area: "index", Concurrency: 4));

        Assert.EndsWith("Rowles.LeanCorpus.Tests.Core", request.WorkingDirectory, StringComparison.Ordinal);
        Assert.Equal(["--concurrency", "4"], request.Arguments.SkipWhile(static argument => argument != "--concurrency").Take(2));
        var mutate = settings["mutate"]!.AsArray().Select(static item => item!.GetValue<string>()).ToArray();
        Assert.Contains("**/Index/Indexer/CommitManager.cs", mutate);
        Assert.All(mutate, static pattern => Assert.StartsWith("**/Index/Indexer/", pattern, StringComparison.Ordinal));
        Assert.StartsWith("(Area=Index|Area=Store)&Category!=Chaos&FullyQualifiedName!~", settings["test-case-filter"]!.GetValue<string>(), StringComparison.Ordinal);

        var critical = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(request.WorkingDirectory, "stryker-config.json"),
            TestContext.Current.CancellationToken))!["stryker-config"]!.AsObject();
        foreach (var scope in new[] { critical, settings })
        {
            scope.Remove("mutate");
            scope.Remove("test-case-filter");
        }
        Assert.True(JsonNode.DeepEquals(critical, settings));
    }

    [Fact]
    public async Task ChaosAddsTheChaosTestsOfACoreAreaOnly()
    {
        var (_, without) = await RunAreaAsync(new(null, File: "Index/Backup", Area: "Index"));
        var (_, with) = await RunAreaAsync(new(null, File: "Index/Backup", Area: "Index", Chaos: true));

        string filter = without["test-case-filter"]!.GetValue<string>();
        Assert.Contains("&Category!=Chaos", filter, StringComparison.Ordinal);
        Assert.Equal(filter.Replace("&Category!=Chaos", "", StringComparison.Ordinal), with["test-case-filter"]!.GetValue<string>());

        var (_, store) = await RunAreaAsync(new(null, Area: "Store", Chaos: true));
        Assert.StartsWith("(Area=Index|Area=Store|Area=CodecKit)&FullyQualifiedName!~", store["test-case-filter"]!.GetValue<string>(), StringComparison.Ordinal);

        foreach (var options in new StrykerCommandOptions[] { new(null, Area: "Text", Chaos: true), new(null, All: true, Chaos: true) })
        {
            var runner = new RecordingRunner();
            var result = await new StrykerService(runner, TextWriter.Null).ExecuteAsync(Root, options, TestContext.Current.CancellationToken);
            Assert.Equal(OutcomeKind.ValidationFailure, result.Outcome);
            Assert.Null(runner.Request);
        }
    }

    [Fact]
    public async Task TextAreaMutatesTheAnalysisLibraryWithItsOwnTests()
    {
        var (request, settings) = await RunAreaAsync(new(null, File: "Analysis/Filters/CommonGramsFilter.cs", Area: "Text"));

        Assert.EndsWith("Rowles.Text.Tests", request.WorkingDirectory, StringComparison.Ordinal);
        Assert.Equal("Rowles.Text.csproj", settings["project"]!.GetValue<string>());
        Assert.Equal(string.Join('&', StrykerArea.SlowTextTests.Select(static test => "FullyQualifiedName!~" + test)),
            settings["test-case-filter"]!.GetValue<string>());
        Assert.Equal("**/Analysis/Filters/CommonGramsFilter.cs", Assert.Single(settings["mutate"]!.AsArray())!.GetValue<string>());
    }

    [Fact]
    public async Task AreaRunTakesSeveralPathsSeparatedByCommas()
    {
        var (_, settings) = await RunAreaAsync(new(null, File: "Index/Backup, Index/Format,Index/Backup/IndexBackup.cs", Area: "Index"));

        var mutate = settings["mutate"]!.AsArray().Select(static item => item!.GetValue<string>()).ToArray();
        Assert.Contains("**/Index/Backup/IndexBackup.cs", mutate);
        Assert.Contains(mutate, static pattern => pattern.StartsWith("**/Index/Format/", StringComparison.Ordinal));
        Assert.All(mutate, static pattern => Assert.Matches("^\\*\\*/Index/(Backup|Format)/", pattern));
        Assert.Equal(mutate.Length, mutate.Distinct(StringComparer.Ordinal).Count());
    }

    private static async Task<(ProcessRequest Request, JsonObject Settings)> RunAreaAsync(StrykerCommandOptions options)
    {
        var runner = new RecordingRunner();
        await new StrykerService(runner, TextWriter.Null).ExecuteAsync(Root, options, TestContext.Current.CancellationToken);
        var request = Assert.IsType<ProcessRequest>(runner.Request);
        string run = Path.GetDirectoryName(request.StandardOutputLogPath)!;
        try
        {
            string config = request.Arguments.SkipWhile(static argument => argument != "--config-file").ElementAt(1);
            string path = Path.GetFullPath(Path.Combine(request.WorkingDirectory, config));
            Assert.Equal(Path.Combine(run, "stryker-config.json"), path);
            return (request, JsonNode.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken))!["stryker-config"]!.AsObject());
        }
        finally { Directory.Delete(run, recursive: true); }
    }

    private sealed class RecordingRunner : IProcessRunner
    {
        internal ProcessRequest? Request { get; private set; }

        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            Request = request;
            return Task.FromResult(new ProcessResult(OutcomeKind.CommandFailure, 7, [], [], 0, 0,
                TimeSpan.Zero, request.StandardOutputLogPath, request.StandardErrorLogPath, null));
        }
    }
}
