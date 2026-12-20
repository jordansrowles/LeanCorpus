using System.Text.Json;
using Rowles.LeanCorpus.DevOps.Artifacts;
using Rowles.LeanCorpus.DevOps.Benchmarks;
using Rowles.LeanCorpus.DevOps.Build;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Terminal;

namespace Rowles.LeanCorpus.DevOps.Commands;

internal sealed partial class ManagedCommandHandler
{
    public int BenchmarkRelease(ReleaseBenchmarkCommandOptions options)
    {
        using var cancellation = CreateCancellationSource();
        ConsoleCancelEventHandler cancelHandler = (_, args) => { args.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancelHandler;
        try
        {
            var checkout = RepositoryPaths.Resolve(options.RepositoryPath, Environment.CurrentDirectory, Environment.ProcessPath);
            if (RejectStaleManagedHost(checkout) is { } stale) return stale;
            var paths = new ArtifactPaths(checkout.RepositoryRoot);
            var processRunner = new ProcessRunner();
            var result = new ReleaseBenchmarkCommandService(paths, new ArtifactRunStore(paths, runCategory: "benchmark"), processRunner,
                new DotNetSdkResolver(processRunner), new GitRepositoryProvenanceReader(processRunner), output.WriteLine, "dotnet")
                .RunAsync(checkout, options, cancellation.Token).GetAwaiter().GetResult();
            return _renderer.Render(result.RunDirectory is null ? result.CommandResult
                : WithRunEvidence(result.CommandResult, result.RunDirectory, "Release benchmark completed"), output, error);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        { return _renderer.Render(new(OutcomeKind.Cancelled, "Release benchmark cancelled."), output, error); }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or InvalidDataException or JsonException)
        { return _renderer.Render(new(OutcomeKind.ValidationFailure, ex.Message), output, error); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        { return _renderer.Render(new(OutcomeKind.InfrastructureFailure, ex.Message), output, error); }
        finally { Console.CancelKeyPress -= cancelHandler; }
    }
}
