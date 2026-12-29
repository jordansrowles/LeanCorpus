using Rowles.LeanCorpus.DevOps.Artifacts;
using Rowles.LeanCorpus.DevOps.Build;
using Rowles.LeanCorpus.DevOps.Configuration;
using Rowles.LeanCorpus.DevOps.Data;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Snowball;
using Rowles.LeanCorpus.DevOps.Terminal;

namespace Rowles.LeanCorpus.DevOps.Commands;

internal sealed partial class ManagedCommandHandler
{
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
}
