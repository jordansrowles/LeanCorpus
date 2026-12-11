using System.Diagnostics;
using Rowles.LeanCorpus.DevOps.Artifacts;
using Rowles.LeanCorpus.DevOps.Benchmarks;
using Rowles.LeanCorpus.DevOps.Build;
using Rowles.LeanCorpus.DevOps.Configuration;
using Rowles.LeanCorpus.DevOps.Data;
using Rowles.LeanCorpus.DevOps.Diagnostics;
using Rowles.LeanCorpus.DevOps.Distribution;
using Rowles.LeanCorpus.DevOps.Documentation;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Packaging;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Reporting;
using Rowles.LeanCorpus.DevOps.Server;
using Rowles.LeanCorpus.DevOps.Snowball;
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

    public int Snowball(SnowballCommandOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        try
        {
            var checkout = RepositoryPaths.Resolve(options.RepositoryPath, Environment.CurrentDirectory, Environment.ProcessPath);
            if (RejectStaleManagedHost(checkout) is { } staleExitCode)
                return staleExitCode;

            var workspace = new SnowballWorkspace(checkout.RepositoryRoot);
            switch (options.Action)
            {
                case "verify":
                {
                    var problems = workspace.Verify();
                    if (problems.Count == 0)
                        return _renderer.Render(new CommandResult(OutcomeKind.Success, "Snowball ports and analysis identities are current."), output, error);
                    return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure,
                        "Snowball ports or analysis identities are not current.", Details: string.Join(Environment.NewLine, problems)), output, error);
                }
                case "fetch-data":
                {
                    using var cancellation = CreateCancellationSource();
                    using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
                    var lines = workspace.FetchDataAsync(client, cancellation.Token).GetAwaiter().GetResult();
                    return _renderer.Render(new CommandResult(OutcomeKind.Success,
                        "Snowball word lists are present and verified.", Details: string.Join(Environment.NewLine, lines)), output, error);
                }
                case "generate" when options.CodeOnly:
                {
                    if (options.Equivalent.Count > 0 || options.Rebaseline.Count > 0 || options.Bump.Count > 0 || options.AcceptFingerprints)
                        throw new ArgumentException("--code-only records no identity decision; run generate again with the decision after the identity tests.");
                    var written = workspace.WriteCodeOnly();
                    return _renderer.Render(new CommandResult(OutcomeKind.Success,
                        $"Wrote {written.Count} generated Snowball algorithms; analysis identities are unchanged. Run the analysis identity tests with LEANCORPUS_UPDATE_ANALYSIS_FINGERPRINTS=1, then generate with the identity decision.",
                        Details: string.Join(Environment.NewLine, written)), output, error);
                }
                case "generate":
                {
                    var requests = SnowballCommandRequests.Parse(options, workspace);
                    var generation = workspace.Plan(requests);
                    workspace.Write(generation);
                    string summary = generation.Changes.Count == 0
                        ? "No identity changes."
                        : string.Join(Environment.NewLine, generation.Changes);
                    return _renderer.Render(new CommandResult(OutcomeKind.Success,
                        $"Generated {generation.Files.Count} Snowball files in {workspace.GeneratedRoot}.", Details: summary), output, error);
                }
                default:
                    return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure,
                        $"Unknown snowball action '{options.Action}'."), output, error);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or InvalidDataException
            or SnowballTransformException or IOException or HttpRequestException or ArgumentException)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), output, error);
        }
    }

    public int Lexicon(LexiconCommandOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var checkout = RepositoryPaths.Resolve(options.RepositoryPath, Environment.CurrentDirectory, Environment.ProcessPath);
        if (RejectStaleManagedHost(checkout) is { } staleExitCode)
            return staleExitCode;
        if (options.Action != "build")
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, $"Unknown lexicon action '{options.Action}'."), output, error);

        string root = checkout.RepositoryRoot;
        string logs = Path.Combine(root, "artifacts", "lexicons", "logs");
        Directory.CreateDirectory(logs);
        var arguments = new List<string>
        {
            "run", "--project", Path.Combine(root, "src", "devops", "tooling", "Rowles.LeanCorpus.LexiconTool", "Rowles.LeanCorpus.LexiconTool.csproj"),
            "--configuration", "Release", "--", "build", "--repository", root,
        };
        foreach (var pack in options.Packs)
        {
            arguments.Add("--pack");
            arguments.Add(pack);
        }

        using var cancellation = CreateCancellationSource();
        var result = _dataForgeProcessRunnerFactory().RunAsync(new ProcessRequest
        {
            ExecutablePath = "dotnet",
            Arguments = arguments,
            WorkingDirectory = root,
            StandardOutputLogPath = Path.Combine(logs, "build.stdout.log"),
            StandardErrorLogPath = Path.Combine(logs, "build.stderr.log"),
        }, cancellation.Token).GetAwaiter().GetResult();

        string details = string.Join(Environment.NewLine, result.StandardOutputTail.Concat(result.StandardErrorTail));
        return result.Outcome == OutcomeKind.Success
            ? _renderer.Render(new CommandResult(OutcomeKind.Success,
                "Language pack data is built and verified under artifacts/lexicons/packs.", Details: details), output, error)
            : _renderer.Render(new CommandResult(result.Outcome,
                "Could not build the language pack data.", Details: result.Failure is null ? details : result.Failure + Environment.NewLine + details), output, error);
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

    public int Data(DataCommandOptions options)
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
            if (options.LegacyRoute && options.Dataset.Equals("gutenberg", StringComparison.OrdinalIgnoreCase))
                output.WriteLine("Deprecated command: use 'corpus gutenberg'.");

            if (!options.Dataset.Equals("gutenberg", StringComparison.OrdinalIgnoreCase) &&
                !options.Dataset.Equals("migration-fixtures-311", StringComparison.OrdinalIgnoreCase))
            {
                return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure,
                    $"Unknown data set '{options.Dataset}'. Valid data set: gutenberg. Historical fixtures use 'data fixtures'."), output, error);
            }

            var checkout = RepositoryPaths.Resolve(options.RepositoryPath, Environment.CurrentDirectory, Environment.ProcessPath);
            if (RejectStaleManagedHost(checkout) is { } staleExitCode)
            {
                return staleExitCode;
            }

            if (options.Dataset.Equals("migration-fixtures-311", StringComparison.OrdinalIgnoreCase))
            {
                output.WriteLine("Deprecated alias: use 'fixtures generate --version 3.1.1 --scenario migration'.");
                return GenerateHistoricalFixtures(checkout, "3.1.1", "migration", options.PackageSource,
                    options.OutputDirectory, cancellation.Token);
            }

            if (options.BookCount < 1)
                return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, "Gutenberg -BookCount must be a positive integer."), output, error);

            using var httpClient = new HttpClient();
            var result = new GutenbergDownloadService(httpClient, message => output.WriteLine(message))
                .DownloadAsync(new GutenbergDownloadRequest
                {
                    RepositoryRoot = checkout.RepositoryRoot,
                    BookCount = options.BookCount,
                    OutputDirectory = options.OutputDirectory
                }, cancellation.Token).GetAwaiter().GetResult();
            return _renderer.Render(result.CommandResult, output, error);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.Cancelled, "Gutenberg data preparation was cancelled."), output, error);
        }
        catch (InvalidOperationException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), output, error);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.InfrastructureFailure, "Could not run the managed data command.", Details: exception.Message), output, error);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    public int DataFixtures(HistoricalFixturesCommandOptions options)
    {
        try
        {
            if (options.LegacyRoute)
                output.WriteLine("Deprecated command: use 'fixtures list' or 'fixtures generate'.");

            var checkout = RepositoryPaths.Resolve(options.RepositoryPath, Environment.CurrentDirectory, Environment.ProcessPath);
            if (RejectStaleManagedHost(checkout) is { } staleExitCode)
                return staleExitCode;

            if (options.List)
            {
                HistoricalFixtureCatalog catalog = HistoricalFixtureCatalog.Load(checkout.RepositoryRoot);
                IEnumerable<HistoricalFixtureVersion> versions = options.Version is null
                    ? catalog.Versions
                    : [catalog.GetVersion(options.Version)];
                foreach (HistoricalFixtureVersion version in versions.OrderBy(static item => item.Version, StringComparer.Ordinal))
                {
                    output.WriteLine($"{version.Version} ({version.PackageId} {version.PackageVersion}; {version.TargetFramework}; SDK {version.SdkVersion})");
                    foreach (HistoricalFixtureScenario scenario in version.Scenarios.OrderBy(static item => item.Id, StringComparer.Ordinal))
                        output.WriteLine($"  {scenario.Id}");
                }
                return 0;
            }

            if (string.IsNullOrWhiteSpace(options.Version) || string.IsNullOrWhiteSpace(options.Scenario))
                return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure,
                    "Supply --version and --scenario, or use --list."), output, error);

            using var cancellation = CreateCancellationSource();
            ConsoleCancelEventHandler cancelHandler = (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                cancellation.Cancel();
            };
            Console.CancelKeyPress += cancelHandler;
            try
            {
                return GenerateHistoricalFixtures(checkout, options.Version, options.Scenario,
                    options.PackageSource, options.OutputDirectory, cancellation.Token);
            }
            finally
            {
                Console.CancelKeyPress -= cancelHandler;
            }
        }
        catch (InvalidOperationException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), output, error);
        }
        catch (KeyNotFoundException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), output, error);
        }
        catch (OperationCanceledException)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.Cancelled, "Historical fixture generation was cancelled."), output, error);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception or System.Text.Json.JsonException)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.InfrastructureFailure,
                "Could not load or run historical fixture generation.", Details: exception.Message), output, error);
        }
    }

    private int GenerateHistoricalFixtures(
        CheckoutIdentity checkout,
        string version,
        string scenario,
        string packageSource,
        string? outputDirectory,
        CancellationToken cancellationToken)
    {
        var paths = new ArtifactPaths(checkout.RepositoryRoot);
        var processRunner = new ProcessRunner();
        HistoricalFixtureGenerationResult result = new HistoricalFixtureGenerationService(
            paths,
            new ArtifactRunStore(paths, runCategory: "data"),
            processRunner,
            new GitRepositoryProvenanceReader(processRunner),
            message => output.WriteLine(message))
            .GenerateAsync(new HistoricalFixtureGenerationRequest(
                checkout, version, scenario, packageSource, outputDirectory), cancellationToken).GetAwaiter().GetResult();
        CommandResult commandResult = result.CommandResult with
        {
            Message = result.CommandResult.Outcome == OutcomeKind.Success
                ? $"{result.CommandResult.Message} Run evidence: {result.RunDirectory}"
                : result.CommandResult.Message,
            Details = JoinDetails(result.RunDirectory, result.CommandResult.Details)
        };
        return _renderer.Render(commandResult, output, error);
    }

    public int DataForge(DataForgeCommandOptions options)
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
            var processRunner = _dataForgeProcessRunnerFactory();
            if (options.Arguments.FirstOrDefault()?.Equals("qualify", StringComparison.OrdinalIgnoreCase) is true)
            {
                var configuration = new ConfigurationLoader(checkout.RepositoryRoot).Load();
                var parsed = DataForgeQualificationArgumentParser.Parse(options.Arguments.Skip(1).ToArray(), checkout.RepositoryRoot);
                if (!parsed.Success || parsed.Options is null)
                {
                    return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure,
                        parsed.Failure ?? "Invalid DataForge qualification arguments."), output, error);
                }

                var qualification = new DataForgeQualificationService(
                    paths,
                    new AtomicFileWriter(),
                    new DataForgeQualificationStepRunner(paths, processRunner, new DotNetSdkResolver(processRunner),
                        new GitRepositoryProvenanceReader(processRunner),
                        configuration.TestSuites,
                        progress: message => output.WriteLine(message),
                        errorOutput: message => error.WriteLine(message)),
                    configuration,
                    new GitRepositoryProvenanceReader(processRunner),
                    new DotNetSdkResolver(processRunner),
                    progress: message => output.WriteLine(message),
                    errorOutput: message => error.WriteLine(message));
                var qualificationResult = qualification.RunAsync(checkout, parsed.Options, cancellation.Token).GetAwaiter().GetResult();
                var qualificationCommandResult = qualificationResult.CommandResult with
                {
                    Details = JoinDetails(qualificationResult.QualificationDirectory, qualificationResult.CommandResult.Details)
                };
                return _renderer.Render(qualificationCommandResult, output, error);
            }

            var result = new DataForgeCommandService(
                paths,
                new ArtifactRunStore(paths, runCategory: "dataforge"),
                processRunner,
                new DotNetSdkResolver(processRunner),
                new GitRepositoryProvenanceReader(processRunner),
                outputProgress: message => output.WriteLine(message),
                errorOutput: message => error.WriteLine(message)).RunAsync(new DataForgeCommandRequest(checkout, options.Arguments),
                cancellation.Token).GetAwaiter().GetResult();
            var commandResult = result.CommandResult with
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
            return _renderer.Render(new CommandResult(OutcomeKind.Cancelled, "DataForge was cancelled."), output, error);
        }
        catch (InvalidOperationException exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.ValidationFailure, exception.Message), output, error);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            return _renderer.Render(new CommandResult(OutcomeKind.InfrastructureFailure, "Could not run the managed DataForge command.", Details: exception.Message), output, error);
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
