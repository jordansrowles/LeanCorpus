using System.CommandLine;
using System.CommandLine.Parsing;
using Rowles.LeanCorpus.DevOps.Commands;

namespace Rowles.LeanCorpus.DevOps;

internal static partial class Program
{
    public static int Main(string[] args)
        => CommandLineApplication.Run(args, Console.Out, Console.Error);

    internal static RootCommand BuildRootCommand(ICommandHandler handler)
    {
        var root = new RootCommand("LeanCorpus managed DevOps.");
        var repository = new Option<string?>("--repo")
        {
            Description = "Select a LeanCorpus checkout when caller and executable locations disagree.",
            Recursive = true
        };
        root.Add(repository);

        var build = BuildBuildCommand(handler, repository);
        var clean = BuildCleanCommand(handler, repository);
        var docs = BuildDocsCommand(handler, repository);
        var server = BuildServerCommand(handler, repository);
        var report = BuildReportCommand(handler, repository);
        var coverage = BuildCoverageCommand(handler, repository);
        var pack = BuildPackCommand(handler, repository);
        var distribute = BuildDistributeCommand(handler, repository);
        var data = BuildDataCommand(handler, repository);
        var fixtures = BuildFixturesCommand(handler, repository);
        var corpus = BuildCorpusCommand(handler, repository);
        var dataForge = BuildDataForgeCommand(handler, repository);
        var diagnostics = BuildDiagnosticsCommand(handler, repository);
        var benchmark = BuildBenchmarkCommand(handler, repository);
        var ui = BuildUiCommand(handler, repository);
        var config = BuildConfigCommand(handler, repository);
        var test = BuildTestCommand(handler, repository);
        var aot = BuildAotCommand(handler, repository);
        var snowball = BuildSnowballCommand(handler, repository);
        var lexicon = BuildLexiconCommand(handler, repository);
        root.Add(build);
        root.Add(clean);
        root.Add(docs);
        root.Add(server);
        root.Add(report);
        root.Add(coverage);
        root.Add(pack);
        root.Add(distribute);
        root.Add(data);
        root.Add(fixtures);
        root.Add(corpus);
        root.Add(dataForge);
        root.Add(diagnostics);
        root.Add(benchmark);
        root.Add(ui);
        root.Add(config);
        root.Add(test);
        root.Add(aot);
        root.Add(snowball);
        root.Add(BuildCiCommand(handler, repository));
        root.Add(BuildStrykerCommand(handler, repository));
        root.Add(lexicon);
        root.Add(BuildLabCommand(handler, repository));

        return root;
    }

    private static string FormatCommandLine(string command, IEnumerable<string> tokens)
        => string.Join(' ', new[] { command }.Concat(tokens.Select(QuoteCommandLineToken)));

    private static string QuoteCommandLineToken(string token)
        => token.Length > 0 && token.All(static character => !char.IsWhiteSpace(character) && character is not '"' and not '\'')
            ? token
            : $"\"{token.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"";

    private static Command BuildUiCommand(ICommandHandler handler, Option<string?> repository)
    {
        var command = new Command("ui", "Open the interactive LeanCorpus DevOps workbench.");
        command.SetAction(result => handler.Ui(new UiCommandOptions(result.GetValue(repository))));
        return command;
    }

    private static Command BuildBuildCommand(ICommandHandler handler, Option<string?> repository)
    {
        var configuration = new Option<string>("--configuration", ["-Configuration"])
        {
            Description = "Build configuration (default: Release).",
            DefaultValueFactory = _ => "Release"
        };
        var project = new Option<string?>("--project", ["-Project"])
        {
            Description = "Build one project instead of the solution."
        };
        var framework = new Option<string>("--framework", ["-Framework"])
        {
            Description = "Target framework for a project build (default: net11.0).",
            DefaultValueFactory = _ => "net11.0"
        };
        var command = new Command("build", "Build the LeanCorpus solution or one project.");
        command.Add(configuration);
        command.Add(project);
        command.Add(framework);
        command.SetAction(result => handler.Build(new BuildCommandOptions(
            result.GetValue(configuration) ?? "Release",
            result.GetValue(project),
            result.GetValue(project) is null ? null : result.GetValue(framework) ?? "net11.0",
            result.GetValue(repository))));
        return command;
    }

    private static Command BuildCleanCommand(ICommandHandler handler, Option<string?> repository)
    {
        var target = new Argument<string>("target")
        {
            Description = "Owned artefact set (default: default).",
            Arity = ArgumentArity.ZeroOrOne,
            DefaultValueFactory = _ => "default"
        };
        var command = new Command("clean", "Remove owned LeanCorpus artefacts.");
        command.Add(target);
        command.SetAction(result => handler.Clean(new CleanCommandOptions(result.GetValue(target) ?? "default", result.GetValue(repository))));
        return command;
    }

    private static Command BuildDocsCommand(ICommandHandler handler, Option<string?> repository)
    {
        var action = new Argument<string>("action")
        {
            Description = "Documentation action: prepare, metadata, build, test or serve (default: build).",
            Arity = ArgumentArity.ZeroOrOne,
            DefaultValueFactory = _ => "build"
        };
        var skipBenchmarks = new Option<bool>("--skip-benchmarks", ["-SkipBenchmarks"])
        {
            Description = "Do not scan retained benchmark runs or publish benchmark report pages."
        };
        var skipCoverage = new Option<bool>("--skip-coverage", ["-SkipCoverage"])
        {
            Description = "Do not prepare a current-commit coverage report."
        };
        var framework = new Option<string>("--framework", ["-Framework"])
        {
            Description = "Target framework for the docs-site test suite (default: net10.0).",
            DefaultValueFactory = _ => "net10.0"
        };
        var noRestore = new Option<bool>("--no-restore", ["-NoRestore"])
        {
            Description = "Run docs-site tests without restoring packages."
        };
        var skipStatistics = new Option<bool>("--skip-statistics")
        {
            Description = "Publish an unavailable repository statistics page instead of collecting report metrics."
        };
        var coverageRun = new Option<Guid?>("--coverage-run")
        {
            Description = "Include a retained coverage collection as explicitly labelled preview evidence."
        };
        var command = new Command("docs", "Prepare, build, validate or serve the documentation site.");
        command.Add(action);
        command.Add(skipBenchmarks);
        command.Add(skipCoverage);
        command.Add(coverageRun);
        command.Add(skipStatistics);
        command.Add(framework);
        command.Add(noRestore);
        command.SetAction(result => handler.Docs(new DocsCommandOptions(
            result.GetValue(action) ?? "build",
            result.GetValue(skipBenchmarks),
            result.GetValue(skipCoverage),
            result.GetValue(framework) ?? "net10.0",
            result.GetValue(noRestore),
            result.GetValue(repository),
            result.GetValue(coverageRun),
            result.GetValue(skipStatistics))));
        return command;
    }

    private static Command BuildServerCommand(ICommandHandler handler, Option<string?> repository)
    {
        var framework = new Option<string>("--framework", ["-Framework"])
        {
            Description = "Target framework (default: net11.0).",
            DefaultValueFactory = _ => "net11.0",
            Recursive = true
        };
        var configuration = new Option<string>("--configuration", ["-Configuration"])
        {
            Description = "Build configuration (default: Debug).",
            DefaultValueFactory = _ => "Debug",
            Recursive = true
        };
        var noBuild = new Option<bool>("--no-build", ["-NoBuild"]) { Description = "Skip the build performed by dotnet run.", Recursive = true };
        var noRestore = new Option<bool>("--no-restore", ["-NoRestore"]) { Description = "Skip restore performed by dotnet run.", Recursive = true };
        var external = new Option<bool>("--external", ["-External"]) { Description = "Listen on all IPv4 interfaces at port 5080 for browsers and REST, and 5081 for gRPC.", Recursive = true };

        ServerStartCommandOptions CreateOptions(ParseResult result, Argument<string[]>? applicationArguments)
        {
            var passthrough = applicationArguments is null ? [] : result.GetValue(applicationArguments) ?? [];
            return new ServerStartCommandOptions(
                result.GetValue(framework) ?? "net11.0",
                result.GetValue(configuration) ?? "Debug",
                result.GetValue(noBuild),
                result.GetValue(noRestore),
                result.GetValue(external),
                passthrough,
                result.GetValue(repository));
        }

        var server = new Command("server", "Community Server commands.");
        server.Add(framework);
        server.Add(configuration);
        server.Add(noBuild);
        server.Add(noRestore);
        server.Add(external);

        var startArguments = new Argument<string[]>("application-arguments")
        {
            Description = "Arguments passed to the application after --.",
            Arity = ArgumentArity.ZeroOrMore
        };
        var start = new Command("start", "Start the Community Server in the foreground.");
        start.Add(startArguments);
        start.SetAction(result =>
        {
            var passthrough = result.GetValue(startArguments) ?? [];
            if (passthrough.Length > 0 && !result.Tokens.Any(token => token.Type == TokenType.DoubleDash))
            {
                result.InvocationConfiguration.Error.WriteLine("Application arguments must follow the -- delimiter.");
                return 2;
            }

            return handler.StartServer(CreateOptions(result, startArguments));
        });
        server.Add(start);
        server.SetAction(result => handler.StartServer(CreateOptions(result, null)));
        return server;
    }

    private static Command BuildReportCommand(ICommandHandler handler, Option<string?> repository)
    {
        var group = new Argument<string>("group")
        {
            Description = "Report group: all, git, files or code (default: all).",
            Arity = ArgumentArity.ZeroOrOne,
            DefaultValueFactory = _ => "all"
        };
        var top = new Option<int>("--top", ["-Top"])
        {
            Description = "Maximum rows in ranked report lists (default: 10).",
            DefaultValueFactory = _ => 10
        };
        var path = new Option<string?>("--path", ["-Path"])
        {
            Description = "Restrict file and code scans to a glob."
        };
        var strict = new Option<bool>("--strict", ["-Strict"])
        {
            Description = "Return failure when strict report checks find violations."
        };
        var json = new Option<bool>("--json", ["-Json"])
        {
            Description = "Write one versioned JSON result document to stdout."
        };
        var command = new Command("report", "Report on repository history, tracked files and code health.");
        command.Add(group);
        command.Add(top);
        command.Add(path);
        command.Add(strict);
        command.Add(json);
        command.SetAction(result => handler.Report(new ReportCommandOptions(
            result.GetValue(group) ?? "all",
            result.GetValue(top),
            result.GetValue(path),
            result.GetValue(strict),
            result.GetValue(json),
            result.GetValue(repository))));
        return command;
    }

    private static Command BuildPackCommand(ICommandHandler handler, Option<string?> repository)
    {
        var configuration = new Option<string>("--configuration", ["-Configuration"])
        {
            Description = "Package configuration (default: Release).",
            DefaultValueFactory = _ => "Release"
        };
        var compressionOnly = new Option<bool>("--compression-only", ["-CompressionOnly"])
        {
            Description = "Pack the package set defined by the compression contract."
        };
        var noBuild = new Option<bool>("--no-build", ["-NoBuild"])
        {
            Description = "Pack existing builds without rebuilding projects."
        };
        var clean = new Option<bool>("--clean", ["-Clean"])
        {
            Description = "Remove the owned package output directory before packing."
        };
        var validatePackages = new Option<bool>("--validate-packages", ["-ValidatePackages"])
        {
            Description = "Build and run isolated consumers for every shipping package."
        };
        var validateCompression = new Option<bool>("--validate-compression", ["-ValidateCompression"])
        {
            Description = "Build and run the isolated compression consumer matrix."
        };
        var command = new Command("pack", "Pack and validate LeanCorpus NuGet packages.");
        command.Add(configuration);
        command.Add(compressionOnly);
        command.Add(noBuild);
        command.Add(clean);
        command.Add(validatePackages);
        command.Add(validateCompression);
        command.SetAction(result => handler.Pack(new PackCommandOptions(
            result.GetValue(configuration) ?? "Release",
            result.GetValue(compressionOnly),
            result.GetValue(noBuild),
            result.GetValue(clean),
            result.GetValue(validatePackages),
            result.GetValue(validateCompression),
            result.GetValue(repository))));
        return command;
    }

    private static Command BuildDistributeCommand(ICommandHandler handler, Option<string?> repository)
    {
        var runtimeIdentifier = new Option<string>("--rid")
        {
            Description = "Qualified release target: win-x64, linux-x64, osx-arm64 or linux-arm64.",
            DefaultValueFactory = _ => string.Empty
        };
        var configuration = new Option<string>("--configuration", ["-Configuration"])
        {
            Description = "Build configuration (default: Release).",
            DefaultValueFactory = _ => "Release"
        };
        var selfContained = new Option<bool>("--self-contained")
        {
            Description = "Bundle the .NET runtime in the single-file release archive."
        };
        var command = new Command("distribute", "Build a checksummed DevOps release archive for one qualified runtime target.");
        command.Add(runtimeIdentifier);
        command.Add(configuration);
        command.Add(selfContained);
        command.SetAction(result => handler.Distribute(new DistributeCommandOptions(
            result.GetValue(runtimeIdentifier) ?? string.Empty,
            result.GetValue(configuration) ?? "Release",
            result.GetValue(selfContained),
            result.GetValue(repository))));
        return command;
    }

    private static Command BuildDiagnosticsCommand(ICommandHandler handler, Option<string?> repository)
    {
        var arguments = new Argument<string[]>("arguments")
        {
            Description = "Diagnostics subcommand and tool arguments.",
            Arity = ArgumentArity.ZeroOrMore
        };
        var command = new Command("diagnostics", "Attach standard .NET diagnostics to a process.");
        command.Add(repository);
        command.Add(arguments);
        command.SetAction(result => handler.Diagnostics(new DiagnosticsCommandOptions(
            result.GetValue(arguments) ?? [], result.GetValue(repository))));
        return command;
    }

    private static Command BuildConfigCommand(ICommandHandler handler, Option<string?> repository)
    {
        var deep = new Option<bool>("--deep")
        {
            Description = "Compare configuration with already-built benchmark host manifests without running workloads."
        };
        var solutionInventory = new Option<bool>("--solution-inventory")
        {
            Description = "Compare Git-tracked source projects with the master solution and all solution filters."
        };
        var validate = new Command("validate", "Validate managed DevOps configuration.");
        validate.Add(deep);
        validate.Add(solutionInventory);
        validate.SetAction(result => handler.ValidateConfiguration(new ConfigValidateCommandOptions(
            result.GetValue(repository), result.GetValue(deep), result.GetValue(solutionInventory))));

        var command = new Command("config", "Inspect managed DevOps configuration.");
        command.SetAction(result => handler.ShowConfiguration(new ConfigSummaryCommandOptions(result.GetValue(repository))));
        command.Add(validate);
        return command;
    }
}
