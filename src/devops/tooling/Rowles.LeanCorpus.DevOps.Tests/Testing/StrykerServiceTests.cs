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
