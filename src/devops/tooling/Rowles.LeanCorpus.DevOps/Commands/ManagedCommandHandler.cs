using Rowles.LeanCorpus.DevOps.Artifacts;
using Rowles.LeanCorpus.DevOps.Build;
using Rowles.LeanCorpus.DevOps.Configuration;
using Rowles.LeanCorpus.DevOps.Distribution;
using Rowles.LeanCorpus.DevOps.Documentation;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Packaging;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Reporting;
using Rowles.LeanCorpus.DevOps.Server;
using Rowles.LeanCorpus.DevOps.Terminal;
using Rowles.LeanCorpus.DevOps.Testing;
using Spectre.Console;

namespace Rowles.LeanCorpus.DevOps.Commands;

internal sealed partial class ManagedCommandHandler(
    TextWriter output,
    TextWriter error,
    CancellationToken operationCancellationToken = default,
    Func<IProcessRunner>? dataForgeProcessRunnerFactory = null) : ICommandHandler
{
    private readonly CancellationToken _operationCancellationToken = operationCancellationToken;
    private readonly Func<IProcessRunner> _dataForgeProcessRunnerFactory = dataForgeProcessRunnerFactory ?? (() => new ProcessRunner());
    private readonly CommandResultRenderer _renderer = new();

    public int Build(BuildCommandOptions options)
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
            var service = new BuildService(
                paths,
                new ArtifactRunStore(paths),
                processRunner,
                new DotNetSdkResolver(processRunner),
                new GitRepositoryProvenanceReader(processRunner),
                projectInspector: new DotNetProjectInspector(processRunner));
            var result = service.BuildAsync(new BuildRequest
            {
                Checkout = checkout,
                ProjectPath = options.Project,
                Configuration = options.Configuration,
                Framework = options.Framework
            }, cancellation.Token).GetAwaiter().GetResult();
            var commandResult = result.RunDirectory is null
                ? result.CommandResult
                : result.CommandResult with
                {
                    Message = result.CommandResult.Outcome == OutcomeKind.Success
                        ? $"Build succeeded. Run evidence: {result.RunDirectory}"
                        : result.CommandResult.Message,
                    Details = result.CommandResult.Details is null
                        ? result.RunDirectory
                        : result.CommandResult.Details + Environment.NewLine + result.RunDirectory
                };
            return _renderer.Render(commandResult, output, error);
        }
        catch (InvalidOperationException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), output, error);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.InfrastructureFailure, "Could not run the managed build command.", Details: exception.Message), output, error);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    public int Clean(CleanCommandOptions options)
    {
        try
        {
            var checkout = RepositoryPaths.Resolve(options.RepositoryPath, Environment.CurrentDirectory, Environment.ProcessPath);
            if (RejectStaleManagedHost(checkout) is { } staleExitCode)
            {
                return staleExitCode;
            }

            var paths = new ArtifactPaths(checkout.RepositoryRoot);
            var result = new CleanService(paths, new ArtifactRunStore(paths))
                .CleanAsync(new CleanRequest { Checkout = checkout, Target = options.Target }, _operationCancellationToken)
                .GetAwaiter().GetResult();
            var commandResult = result.RunDirectory is null
                ? result.CommandResult
                : result.CommandResult with
                {
                    Message = result.CommandResult.Outcome == OutcomeKind.Success
                        ? $"{result.CommandResult.Message} Run evidence: {result.RunDirectory}"
                        : result.CommandResult.Message,
                    Details = result.CommandResult.Details is null
                        ? result.RunDirectory
                        : result.CommandResult.Details + Environment.NewLine + result.RunDirectory
                };
            return _renderer.Render(commandResult, output, error);
        }
        catch (InvalidOperationException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), output, error);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.InfrastructureFailure, "Could not run the managed clean command.", Details: exception.Message), output, error);
        }
    }

    public int StartServer(ServerStartCommandOptions options)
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
            if (options.External)
            {
                error.WriteLine("Warning: external listening is unencrypted. Use only on a trusted network and protect the host with the deployment environment.");
            }

            var checkout = RepositoryPaths.Resolve(options.RepositoryPath, Environment.CurrentDirectory, Environment.ProcessPath);
            if (RejectStaleManagedHost(checkout) is { } staleExitCode)
            {
                return staleExitCode;
            }

            var paths = new ArtifactPaths(checkout.RepositoryRoot);
            var processRunner = new ProcessRunner();
            var service = new ServerService(
                paths,
                new ArtifactRunStore(paths),
                processRunner,
                new DotNetSdkResolver(processRunner),
                new GitRepositoryProvenanceReader(processRunner));
            var result = service.StartAsync(new ServerStartRequest
            {
                Checkout = checkout,
                Framework = options.Framework,
                Configuration = options.Configuration,
                NoBuild = options.NoBuild,
                NoRestore = options.NoRestore,
                External = options.External,
                ApplicationArguments = options.ApplicationArguments
            }, cancellation.Token).GetAwaiter().GetResult();
            var commandResult = result.RunDirectory is null
                ? result.CommandResult
                : result.CommandResult with
                {
                    Message = result.CommandResult.Outcome == OutcomeKind.Success
                        ? $"{result.CommandResult.Message} Run evidence: {result.RunDirectory}"
                        : result.CommandResult.Message,
                    Details = result.CommandResult.Details is null
                        ? result.RunDirectory
                        : result.CommandResult.Details + Environment.NewLine + result.RunDirectory
                };
            return _renderer.Render(commandResult, output, error);
        }
        catch (InvalidOperationException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), output, error);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.InfrastructureFailure, "Could not start the managed server command.", Details: exception.Message), output, error);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    public int Report(ReportCommandOptions options)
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

            var result = new ReportService(new ProcessRunner(), message => error.WriteLine(message)).GenerateAsync(new ReportRequest
            {
                Checkout = checkout,
                Group = options.Group,
                Top = options.Top,
                Path = options.Path,
                Strict = options.Strict
            }, cancellation.Token).GetAwaiter().GetResult();
            if (options.Json)
            {
                output.WriteLine(result.Document?.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) ?? "{}");
                return result.CommandResult.ExitCode;
            }
            if (result.Document is not null)
            {
                ReportTextRenderer.Render(result.Document, output);
                return result.CommandResult.ExitCode;
            }
            return _renderer.Render(result.CommandResult, output, error);
        }
        catch (InvalidOperationException exception)
        {
            if (options.Json)
            {
                output.WriteLine(new System.Text.Json.Nodes.JsonObject
                {
                    ["contractVersion"] = 1,
                    ["command"] = "report",
                    ["state"] = "failed",
                    ["outcome"] = OutcomeKind.ValidationFailure.ToString(),
                    ["errors"] = new System.Text.Json.Nodes.JsonArray(System.Text.Json.Nodes.JsonValue.Create(exception.Message))
                }.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                return new CommandResult(OutcomeKind.ValidationFailure, exception.Message).ExitCode;
            }
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), output, error);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            var commandResult = new CommandResult(OutcomeKind.InfrastructureFailure, "Could not run the managed report command.", Details: exception.Message);
            if (!options.Json)
            {
                return _renderer.Render(commandResult, output, error);
            }
            output.WriteLine(new System.Text.Json.Nodes.JsonObject
            {
                ["contractVersion"] = 1,
                ["command"] = "report",
                ["state"] = "failed",
                ["outcome"] = commandResult.Outcome.ToString(),
                ["errors"] = new System.Text.Json.Nodes.JsonArray(System.Text.Json.Nodes.JsonValue.Create(commandResult.Message), System.Text.Json.Nodes.JsonValue.Create(exception.Message))
            }.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            return commandResult.ExitCode;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    public int Pack(PackCommandOptions options)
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
            if (options.ValidatePackages && options.CompressionOnly)
            {
                return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure,
                    "Package validation requires the complete shipping package set and cannot be combined with compression-only packing."), output, error);
            }

            var checkout = RepositoryPaths.Resolve(options.RepositoryPath, Environment.CurrentDirectory, Environment.ProcessPath);
            if (RejectStaleManagedHost(checkout) is { } staleExitCode)
            {
                return staleExitCode;
            }

            var paths = new ArtifactPaths(checkout.RepositoryRoot);
            var processRunner = new ProcessRunner();
            var provenanceReader = new GitRepositoryProvenanceReader(processRunner);
            var packResult = new PackageBuildService(
                paths,
                new ArtifactRunStore(paths, runCategory: "package"),
                processRunner,
                new DotNetSdkResolver(processRunner),
                provenanceReader).PackAsync(new PackageBuildRequest
                {
                    Checkout = checkout,
                    Configuration = options.Configuration,
                    CompressionOnly = options.CompressionOnly,
                    NoBuild = options.NoBuild,
                    Clean = options.Clean
                }, cancellation.Token).GetAwaiter().GetResult();

            if (packResult.CommandResult.Outcome != OutcomeKind.Success || !options.ValidatePackages && !options.ValidateCompression)
            {
                var packageCommandResult = WithRunEvidence(packResult.CommandResult, packResult.RunDirectory, "Packages written");
                return _renderer.Render(packageCommandResult, output, error);
            }

            var consumerResult = new PackageConsumerValidationService(
                paths,
                new ArtifactRunStore(paths, runCategory: "test"),
                processRunner,
                provenanceReader,
                progress: message => output.WriteLine(message)).ValidateAsync(new PackageConsumerValidationRequest
                {
                    Checkout = checkout,
                    PackageDirectory = Path.Combine(paths.ArtifactRoot, "package", "release"),
                    Scope = options.ValidatePackages ? "all" : "compression"
                }, cancellation.Token).GetAwaiter().GetResult();

            var result = consumerResult.CommandResult with
            {
                Message = consumerResult.CommandResult.Outcome == OutcomeKind.Success
                    ? $"Package consumer validation passed. Package output: {Path.Combine(paths.ArtifactRoot, "package", "release")}."
                    : consumerResult.CommandResult.Message,
                Details = JoinDetails(packResult.RunDirectory, consumerResult.AcceptancePath,
                    consumerResult.CommandResult.Details)
            };
            return _renderer.Render(result, output, error);
        }
        catch (InvalidOperationException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), output, error);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.InfrastructureFailure, "Could not run the managed package command.", Details: exception.Message), output, error);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    public int Distribute(DistributeCommandOptions options)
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
            var result = new ReleaseDistributionService(
                paths,
                new ArtifactRunStore(paths, runCategory: "distribution"),
                processRunner,
                new DotNetSdkResolver(processRunner),
                new GitRepositoryProvenanceReader(processRunner)).BuildAsync(new ReleaseDistributionRequest
                {
                    Checkout = checkout,
                    RuntimeIdentifier = options.RuntimeIdentifier,
                    Configuration = options.Configuration,
                    SelfContained = options.SelfContained
                }, cancellation.Token).GetAwaiter().GetResult();

            var commandResult = result.RunDirectory is null
                ? result.CommandResult
                : result.CommandResult with
                {
                    Message = result.CommandResult.Outcome == OutcomeKind.Success
                        ? $"Release archive created. Run evidence: {result.RunDirectory}"
                        : result.CommandResult.Message,
                    Details = string.Join(Environment.NewLine, new[] { result.CommandResult.Details, result.RunDirectory }
                        .Where(static value => !string.IsNullOrWhiteSpace(value)))
                };
            return _renderer.Render(commandResult, output, error);
        }
        catch (InvalidOperationException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), output, error);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.InfrastructureFailure, "Could not build a DevOps release distribution.", Details: exception.Message), output, error);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    public int Docs(DocsCommandOptions options)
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
            var provenanceReader = new GitRepositoryProvenanceReader(processRunner);
            var configuration = new ConfigurationLoader(checkout.RepositoryRoot).Load();
            var service = new DocumentationCommandService(
                paths,
                new ArtifactRunStore(paths, runCategory: "docs"),
                processRunner,
                provenanceReader,
                new DocumentationSiteMetadataWriter(processRunner),
                new TestRunPlanner(configuration, new AffectedSelectionService(processRunner)),
                new TestExecutor(
                    paths,
                    new ArtifactRunStore(paths, runCategory: "test"),
                    processRunner,
                    new DotNetSdkResolver(processRunner),
                    provenanceReader,
                    progress: progress => output.WriteLine($"{progress.Kind}: {progress.Message ?? progress.TargetKey ?? string.Empty}")),
                configuration,
                progress: output.WriteLine);
            var commandLine = new List<string> { "./devops", "docs", options.Action };
            if (options.SkipBenchmarks) commandLine.Add("--skip-benchmarks");
            if (options.SkipCoverage) commandLine.Add("--skip-coverage");
            if (options.SkipStatistics) commandLine.Add("--skip-statistics");
            if (options.CoverageRun is { } coverageRun) commandLine.AddRange(["--coverage-run", coverageRun.ToString("D")]);
            if (options.Action.Equals("test", StringComparison.OrdinalIgnoreCase))
            {
                commandLine.AddRange(["--framework", options.Framework]);
                if (options.NoRestore) commandLine.Add("--no-restore");
            }
            var result = service.RunAsync(new DocumentationCommandRequest
            {
                Checkout = checkout,
                Action = options.Action,
                SkipBenchmarks = options.SkipBenchmarks,
                SkipCoverage = options.SkipCoverage,
                SkipStatistics = options.SkipStatistics,
                CoverageRun = options.CoverageRun,
                Framework = options.Framework,
                NoRestore = options.NoRestore,
                CommandLine = string.Join(' ', commandLine)
            }, cancellation.Token).GetAwaiter().GetResult();
            return _renderer.Render(result.CommandResult, output, error);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.Cancelled, "Managed docs command was cancelled."), output, error);
        }
        catch (InvalidOperationException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), output, error);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.InfrastructureFailure,
                "Could not run managed documentation.", Details: exception.Message), output, error);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    public int Ui(UiCommandOptions options)
    {
        try
        {
            var checkout = RepositoryPaths.Resolve(options.RepositoryPath, Environment.CurrentDirectory, Environment.ProcessPath);
            if (RejectStaleManagedHost(checkout) is { } staleExitCode)
            {
                return staleExitCode;
            }

            return new DevOpsWorkbench(
                AnsiConsole.Console,
                () => new ConfigurationLoader(checkout.RepositoryRoot).Load(),
                checkout.RepositoryRoot,
                new ManagedWorkbenchOperations(
                    cancellationToken => new ManagedCommandHandler(output, error, cancellationToken),
                    checkout, output, error)).Run();
        }
        catch (InvalidOperationException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), output, error);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.InfrastructureFailure,
                "Could not start the managed DevOps workbench.", Details: exception.Message), output, error);
        }
    }

    internal static string FormatRepositoryRelativeDisplayPath(string path) => path.Replace('\\', '/');

    public int ShowConfiguration(ConfigSummaryCommandOptions options)
    {
        try
        {
            var checkout = RepositoryPaths.Resolve(options.RepositoryPath, Environment.CurrentDirectory, Environment.ProcessPath);
            var configurationRoot = Path.Combine(checkout.RepositoryRoot, ".config", "devops");
            var files = Directory.EnumerateFiles(configurationRoot, "*.json", SearchOption.TopDirectoryOnly)
                .Select(static file => Path.GetFileName(file) ?? string.Empty)
                .Order(StringComparer.Ordinal)
                .ToArray();
            var configuration = new ConfigurationLoader(checkout.RepositoryRoot).Load();
            var frameworks = configuration.TestSuites.Values.SelectMany(static suite => suite.Frameworks)
                .Concat(configuration.BenchmarkProjects.Values.SelectMany(static project => project.Frameworks))
                .Concat(configuration.BenchmarkSuites.Values.SelectMany(static suite => suite.Frameworks))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray();

            output.WriteLine("LeanCorpus DevOps configuration");
            output.WriteLine($"Checkout: {checkout.RepositoryRoot}");
            var relativeConfigurationPath = FormatRepositoryRelativeDisplayPath(
                Path.GetRelativePath(checkout.RepositoryRoot, configurationRoot));
            output.WriteLine($"Configuration: {relativeConfigurationPath}");
            output.WriteLine($"Files: {(files.Length == 0 ? "none" : string.Join(", ", files))}");
            output.WriteLine($"Test suites: {configuration.TestSuites.Count}");
            output.WriteLine($"Benchmark suites: {configuration.BenchmarkSuites.Count}");
            output.WriteLine($"Benchmark projects: {configuration.BenchmarkProjects.Count}");
            output.WriteLine($"Benchmark strategies: {configuration.BenchmarkStrategies.Count}");
            output.WriteLine($"Default dataset: {configuration.DefaultBenchmarkDataset}");
            output.WriteLine($"Frameworks: {(frameworks.Length == 0 ? "none" : string.Join(", ", frameworks))}");
            return 0;
        }
        catch (InvalidOperationException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure,
                "Could not summarise DevOps configuration. Check the checkout or pass --repo <path>.",
                Details: exception.Message), output, error);
        }
        catch (InvalidDataException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure,
                "DevOps configuration is invalid. Check the checkout or pass --repo <path>.",
                Details: exception.Message), output, error);
        }
        catch (FileNotFoundException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure,
                "DevOps configuration is incomplete. Check the checkout or pass --repo <path>.",
                Details: exception.Message), output, error);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.InfrastructureFailure,
                "Could not read DevOps configuration. Check the checkout or pass --repo <path>.",
                Details: exception.Message), output, error);
        }
    }

    public int ValidateConfiguration(ConfigValidateCommandOptions options)
    {
        try
        {
            var checkout = RepositoryPaths.Resolve(options.RepositoryPath, Environment.CurrentDirectory, Environment.ProcessPath);
            var configuration = new ConfigurationLoader(checkout.RepositoryRoot).Load();
            if (options.Deep)
            {
                BenchmarkManifestValidator.ValidateBuiltHostsAsync(configuration, checkout.RepositoryRoot, new ProcessRunner(), _operationCancellationToken)
                    .GetAwaiter().GetResult();
            }
            SolutionInventoryValidationResult? solutionInventory = null;
            if (options.SolutionInventory)
            {
                solutionInventory = new SolutionInventoryValidator().ValidateAsync(checkout, _operationCancellationToken).GetAwaiter().GetResult();
                if (!solutionInventory.IsValid)
                {
                    return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure,
                        "The solution project inventory is invalid.", Details: string.Join(Environment.NewLine, solutionInventory.Diagnostics)),
                        output, error);
                }
            }

            var validationMessage = options.Deep
                ? "Managed DevOps configuration and benchmark host manifests are valid"
                : "Managed DevOps configuration is valid";
            if (solutionInventory is not null)
            {
                validationMessage += $"; solution inventory is valid ({solutionInventory.TrackedProjectCount} tracked project(s), " +
                    $"{solutionInventory.MasterProjectCount} master entries, {solutionInventory.FilterCount} filter(s))";
            }
            return _renderer.Render(new CommandResult(OutcomeKind.Success,
                $"{validationMessage}: {configuration.BenchmarkProjects.Count} benchmark project(s), {configuration.BenchmarkSuites.Count} benchmark suite(s)."),
                output, error);
        }
        catch (OperationCanceledException exception) when (_operationCancellationToken.IsCancellationRequested)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.Cancelled,
                "Managed DevOps configuration validation was cancelled.", Details: exception.Message), output, error);
        }
        catch (InvalidOperationException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), output, error);
        }
        catch (InvalidDataException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure,
                "Managed DevOps configuration is invalid.", Details: exception.Message), output, error);
        }
        catch (FileNotFoundException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure,
                "Managed DevOps configuration is incomplete.", Details: exception.Message), output, error);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.InfrastructureFailure,
                "Could not validate managed DevOps configuration.", Details: exception.Message), output, error);
        }
    }

    private int? RejectStaleManagedHost(CheckoutIdentity checkout)
    {
        var failure = ManagedHostFingerprint.Validate(checkout.RepositoryRoot, Environment.ProcessPath);
        return failure is null
            ? null
            : _renderer.Render(new CommandResult(OutcomeKind.InfrastructureFailure, "The managed DevOps apphost is missing valid promotion evidence.", Details: failure), output, error);
    }

    private static CommandResult WithRunEvidence(CommandResult result, string? runDirectory, string successPrefix)
        => runDirectory is null
            ? result
            : result with
            {
                Message = result.Outcome == OutcomeKind.Success ? $"{successPrefix}. Run evidence: {runDirectory}" : result.Message,
                Details = JoinDetails(runDirectory, result.Details)
            };

    private static string? JoinDetails(params string?[] values)
    {
        var present = values.Where(static value => !string.IsNullOrWhiteSpace(value)).ToArray();
        return present.Length == 0 ? null : string.Join(Environment.NewLine, present);
    }

    private CancellationTokenSource CreateCancellationSource()
        => _operationCancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(_operationCancellationToken)
            : new CancellationTokenSource();
}
