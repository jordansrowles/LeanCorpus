using Rowles.LeanCorpus.DevOps.Artifacts;
using Rowles.LeanCorpus.DevOps.Benchmarks;
using Rowles.LeanCorpus.DevOps.Build;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Terminal;

namespace Rowles.LeanCorpus.DevOps.Commands;

internal sealed partial class ManagedCommandHandler
{
    public int Benchmark(BenchmarkCommandOptions options)
    {
        using var cancellation = CreateCancellationSource();
        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;
        try
        {
            var checkout = RepositoryPaths.Resolve(options.RepositoryPath, Environment.CurrentDirectory, Environment.ProcessPath);
            if (RejectStaleManagedHost(checkout) is { } staleExitCode)
            {
                return staleExitCode;
            }

            var paths = new ArtifactPaths(checkout.RepositoryRoot);
            var processRunner = new ProcessRunner();
            var result = new BenchmarkCommandService(
                paths,
                new ArtifactRunStore(paths, runCategory: "benchmark"),
                processRunner,
                new DotNetSdkResolver(processRunner),
                new GitRepositoryProvenanceReader(processRunner),
                progress: message => output.WriteLine(message),
                errorOutput: message => error.WriteLine(message)).RunAsync(
                    new BenchmarkCommandRequest(checkout, options), cancellation.Token).GetAwaiter().GetResult();
            return _renderer.Render(WithRunEvidence(result.CommandResult, result.RunDirectory, "Benchmark run completed"), output, error);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.Cancelled, "Benchmark run was cancelled."), output, error);
        }
        catch (InvalidOperationException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), output, error);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.InfrastructureFailure, "Could not run the managed benchmark command.", Details: exception.Message), output, error);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    public int BenchmarkRemote(BenchmarkRemoteCommandOptions options)
    {
        using var cancellation = CreateCancellationSource();
        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;
        try
        {
            var checkout = RepositoryPaths.Resolve(options.RepositoryPath, Environment.CurrentDirectory, Environment.ProcessPath);
            if (RejectStaleManagedHost(checkout) is { } staleExitCode)
                return staleExitCode;

            var paths = new ArtifactPaths(checkout.RepositoryRoot);
            var runner = new ProcessRunner();
            var service = new RemoteBenchmarkCommandService(
                paths,
                new ArtifactRunStore(paths, runCategory: "benchmark"),
                runner,
                new GitRepositoryProvenanceReader(runner),
                progress: message => output.WriteLine(message));
            var result = service.RunAsync(checkout, options, cancellation.Token).GetAwaiter().GetResult();
            return _renderer.Render(WithRunEvidence(result.CommandResult, result.RunDirectory, "Remote benchmark command completed"), output, error);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.Cancelled, "Remote benchmark command was cancelled; remote state may be unknown."), output, error);
        }
        catch (InvalidOperationException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), output, error);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.InfrastructureFailure, "Could not run the managed remote benchmark command.", Details: exception.Message), output, error);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    public int BenchmarkQualificationSummary(BenchmarkQualificationSummaryCommandOptions options)
    {
        using var cancellation = CreateCancellationSource();
        ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;
        try
        {
            var checkout = RepositoryPaths.Resolve(options.RepositoryPath, Environment.CurrentDirectory, Environment.ProcessPath);
            if (RejectStaleManagedHost(checkout) is { } staleExitCode)
                return staleExitCode;

            var paths = new ArtifactPaths(checkout.RepositoryRoot);
            var processRunner = new ProcessRunner();
            var service = new BenchmarkQualificationSummaryCommandService(
                paths,
                new ArtifactRunStore(paths, runCategory: "benchmark"),
                new GitRepositoryProvenanceReader(processRunner));
            var result = service.RunAsync(checkout, options, cancellationToken: cancellation.Token).GetAwaiter().GetResult();
            if (string.IsNullOrEmpty(result.RunDirectory))
                return _renderer.Render(result.CommandResult, output, error);
            return _renderer.Render(WithRunEvidence(result.CommandResult, result.RunDirectory,
                "Benchmark qualification summary completed"), output, error);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.Cancelled, "Benchmark qualification summary was cancelled."), output, error);
        }
        catch (InvalidOperationException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), output, error);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.InfrastructureFailure,
                "Could not run the benchmark qualification summary command.", Details: exception.Message), output, error);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }
}
