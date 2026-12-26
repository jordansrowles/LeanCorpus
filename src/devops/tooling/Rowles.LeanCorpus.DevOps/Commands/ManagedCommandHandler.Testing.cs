using System.Diagnostics;
using Rowles.LeanCorpus.DevOps.Artifacts;
using Rowles.LeanCorpus.DevOps.Build;
using Rowles.LeanCorpus.DevOps.Configuration;
using Rowles.LeanCorpus.DevOps.Diagnostics;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Terminal;
using Rowles.LeanCorpus.DevOps.Testing;
using Spectre.Console;

namespace Rowles.LeanCorpus.DevOps.Commands;

internal sealed partial class ManagedCommandHandler
{
    public int Coverage(CoverageCommandOptions options)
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
            var configuration = new ConfigurationLoader(checkout.RepositoryRoot).Load();
            var result = new CoverageService(
                paths,
                new ArtifactRunStore(paths, runCategory: "coverage"),
                new CleanService(paths, new ArtifactRunStore(paths)),
                new TestRunPlanner(configuration, new AffectedSelectionService(processRunner)),
                new TestExecutor(
                    paths,
                    new ArtifactRunStore(paths, runCategory: "test"),
                    processRunner,
                    new DotNetSdkResolver(processRunner),
                    new GitRepositoryProvenanceReader(processRunner),
                    progress: progress => output.WriteLine($"{progress.Kind}: {progress.Message ?? progress.TargetKey ?? string.Empty}")),
                processRunner).RunAsync(new CoverageRequest(
                    checkout,
                    options.Suite,
                    options.Framework,
                    options.Configuration,
                    options.Clean,
                    options.IncludePerformance,
                    options.GenerateReport,
                    "./devops coverage",
                    ByTechnique: options.ByTechnique), cancellation.Token).GetAwaiter().GetResult();

            var commandResult = result.CommandResult with
            {
                Message = result.CommandResult.Outcome == OutcomeKind.Success
                    ? $"Coverage run completed with {result.CoverageFileCount} Cobertura file(s). Evidence: {result.RunDirectory}"
                    : result.CommandResult.Message,
                Details = JoinDetails(result.RunDirectory, result.CommandResult.Details)
            };
            return _renderer.Render(commandResult, output, error);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.Cancelled, "Coverage was cancelled."), output, error);
        }
        catch (InvalidOperationException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), output, error);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.InfrastructureFailure,
                "Could not run managed coverage.", Details: exception.Message), output, error);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    public int Test(TestCommandOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.RunOptions);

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
            var provenanceReader = new GitRepositoryProvenanceReader(processRunner);
            var configuration = new ConfigurationLoader(checkout.RepositoryRoot).Load();
            var planner = new TestRunPlanner(configuration, new AffectedSelectionService(processRunner));
            if (options.List)
            {
                WriteTestSuiteList(configuration, output);
                return 0;
            }

            if (options.ExplainAffected)
            {
                var selection = planner.ResolveSelectionAsync(checkout, options.RunOptions.Selection,
                    options.RunOptions.Commit, options.RunOptions.Range, cancellation.Token).GetAwaiter().GetResult();
                var affected = selection.AffectedSelection
                    ?? throw new InvalidOperationException("-ExplainAffected is valid only for the affected suite.");
                var source = affected.SuppliedCommit + affected.SuppliedRange;
                output.WriteLine($"Affected source: {affected.Mode}{(source.Length == 0 ? string.Empty : $" {source}")}");
                output.WriteLine($"Changed files: {affected.Paths.Count}");
                output.WriteLine($"Selected targets: {string.Join(", ", selection.Targets.Select(static target => target.Key))}");
                return 0;
            }

            var request = planner.PlanAsync(checkout, options.RunOptions, cancellation.Token).GetAwaiter().GetResult();
            var result = new TestExecutor(
                paths,
                new ArtifactRunStore(paths, runCategory: "test"),
                processRunner,
                new DotNetSdkResolver(processRunner),
                provenanceReader,
                progress: progress => output.WriteLine($"{progress.Kind}: {progress.Message ?? progress.TargetKey ?? string.Empty}"))
                .RunAsync(request, cancellation.Token).GetAwaiter().GetResult();
            var commandResult = result.RunDirectory.Length == 0
                ? result.CommandResult
                : result.CommandResult with
                {
                    Message = result.CommandResult.Outcome == OutcomeKind.Success
                        ? $"Test run completed. Evidence: {result.RunDirectory}"
                        : result.CommandResult.Message,
                    Details = JoinDetails(result.RunDirectory, result.CommandResult.Details)
                };
            return _renderer.Render(commandResult, output, error);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.Cancelled, "Test run was cancelled."), output, error);
        }
        catch (InvalidOperationException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), output, error);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.InfrastructureFailure,
                "Could not run the managed test command.", Details: exception.Message), output, error);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    public int BackupRestoreMatrix(BackupRestoreMatrixCommandOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.MatrixOptions);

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
            var configuration = new ConfigurationLoader(checkout.RepositoryRoot).Load();
            var provenanceReader = new GitRepositoryProvenanceReader(processRunner);
            var result = new BackupRestoreMatrixService(
                configuration,
                paths,
                processRunner,
                new DotNetSdkResolver(processRunner),
                provenanceReader).RunAsync(checkout, options.MatrixOptions, cancellation.Token).GetAwaiter().GetResult();
            var commandResult = result.RunDirectory.Length == 0
                ? result.CommandResult
                : WithRunEvidence(result.CommandResult, result.RunDirectory, "Backup/restore matrix completed");
            return _renderer.Render(commandResult, output, error);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.Cancelled, "Backup/restore matrix was cancelled."), output, error);
        }
        catch (InvalidOperationException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), output, error);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.InfrastructureFailure,
                "Could not run the managed backup/restore matrix.", Details: exception.Message), output, error);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    public int Diagnostics(DiagnosticsCommandOptions options)
    {
        var parsed = DiagnosticsArgumentParser.Parse(options.Arguments, Environment.CurrentDirectory);
        if (!parsed.Success || parsed.Request is null)
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, parsed.Failure ?? "Invalid diagnostics arguments."), output, error);
        if (parsed.Request.Operation == DiagnosticsOperation.Help)
        {
            ShowDiagnosticsHelp();
            return 0;
        }
        if (parsed.Request.Operation == DiagnosticsOperation.ProcessList)
            return ListProcesses();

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
            var paths = new ArtifactPaths(checkout.RepositoryRoot);
            var processRunner = new ProcessRunner();
            var service = new DiagnosticsCommandService(
                paths,
                new ArtifactRunStore(paths, runCategory: "diagnostics"),
                processRunner,
                new DotNetSdkResolver(processRunner),
                new GitRepositoryProvenanceReader(processRunner),
                progress: message => output.WriteLine(message),
                errorOutput: message => error.WriteLine(message));
            var result = service.RunAsync(new DiagnosticsCommandRequest(checkout, parsed.Request), cancellation.Token)
                .GetAwaiter().GetResult();
            var commandResult = result.RunDirectory is null
                ? result.CommandResult
                : result.CommandResult with
                {
                    Message = result.CommandResult.Outcome == OutcomeKind.Success
                        ? $"{result.CommandResult.Message} Run evidence: {result.RunDirectory}"
                        : result.CommandResult.Message,
                    Details = JoinDetails(result.RunDirectory, result.CommandResult.Details)
                };
            return _renderer.Render(commandResult, output, error);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.Cancelled, "Diagnostics were cancelled."), output, error);
        }
        catch (InvalidOperationException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), output, error);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.InfrastructureFailure, "Could not run managed diagnostics.", Details: exception.Message), output, error);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private void ShowDiagnosticsHelp()
    {
        output.WriteLine();
        output.WriteLine("  Diagnostics commands:");
        output.WriteLine();
        output.WriteLine("    ./devops diagnostics ps");
        output.WriteLine("    ./devops diagnostics counters --pid <pid> [-- <tool arguments>]");
        output.WriteLine("    ./devops diagnostics trace --pid <pid> [-- <tool arguments>]");
        output.WriteLine("    ./devops diagnostics gcdump --pid <pid> [-- <tool arguments>]");
        output.WriteLine("    ./devops diagnostics dump --pid <pid> [--type Mini|Heap|Full|Triage]");
        output.WriteLine("    ./devops diagnostics symbols <artifact> [-- <tool arguments>]");
        output.WriteLine("    ./devops diagnostics capture --pid <pid> [--duration 5s]");
        output.WriteLine();
        output.WriteLine("  Trace, GC dump, dump and capture output is written under artifacts/diagnostics/runs.");
        output.WriteLine("  Dumps may contain sensitive application memory.");
        output.WriteLine();
    }

    private int ListProcesses()
    {
        output.WriteLine("Id\tProcessName");
        foreach (var process in Process.GetProcesses().OrderBy(static process => process.Id))
        {
            using (process)
            {
                try
                {
                    output.WriteLine($"{process.Id}\t{process.ProcessName}");
                }
                catch (InvalidOperationException)
                {
                }
                catch (System.ComponentModel.Win32Exception)
                {
                }
            }
        }
        return 0;
    }

    private static void WriteTestSuiteList(DevOpsConfiguration configuration, TextWriter output)
    {
        var resolver = new TestTargetResolver(configuration.TestSuites);
        output.WriteLine();
        output.WriteLine("  Available test suites (-Suite):");
        output.WriteLine();
        foreach (var key in resolver.GetOrderedSuiteKeys(includeExplicitOnly: true))
        {
            var suite = configuration.TestSuites[key];
            var frameworks = string.Join(", ", suite.Frameworks.Order(StringComparer.Ordinal));
            var scope = suite.IncludeInAll == false ? "explicit only" : "all";
            output.WriteLine($"    {key,-20} {suite.Name} ({suite.Runner}; {frameworks}; {scope})");
        }
        output.WriteLine("    all                  All test suites");
        output.WriteLine("    affected             Test suites for selected source areas");
        output.WriteLine();
    }
}
