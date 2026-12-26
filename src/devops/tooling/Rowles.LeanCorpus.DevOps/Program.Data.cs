using System.CommandLine;
using Rowles.LeanCorpus.DevOps.Commands;

namespace Rowles.LeanCorpus.DevOps;

internal static partial class Program
{
    private static Command BuildDataCommand(ICommandHandler handler, Option<string?> repository)
    {
        var dataset = new Argument<string>("dataset")
        {
            Description = "Dataset to prepare: gutenberg or the deprecated migration-fixtures-311 alias.",
            Arity = ArgumentArity.ZeroOrOne,
            DefaultValueFactory = _ => string.Empty
        };
        var bookCount = new Option<int>("--book-count", ["-BookCount"])
        {
            Description = "Number of Project Gutenberg books to prepare (default: 200).",
            DefaultValueFactory = _ => 200
        };
        var outputDirectory = new Option<string?>("--output-dir", ["-OutputDir"])
        {
            Description = "Output directory (dataset-specific default when omitted)."
        };
        var packageSource = new Option<string>("--package-source", ["-PackageSource"])
        {
            Description = "NuGet source used by the pinned 3.1.1 fixture generator.",
            DefaultValueFactory = _ => "https://api.nuget.org/v3/index.json"
        };
        var command = new Command("data", "Deprecated compatibility routes for corpus and historical fixtures; use 'corpus' or 'fixtures'.");
        command.Add(dataset);
        command.Add(bookCount);
        command.Add(outputDirectory);
        command.Add(packageSource);
        command.SetAction(result => handler.Data(new DataCommandOptions(
            result.GetValue(dataset) ?? string.Empty,
            result.GetValue(bookCount),
            result.GetValue(outputDirectory),
            result.GetValue(packageSource) ?? "https://api.nuget.org/v3/index.json",
            result.GetValue(repository),
            LegacyRoute: true)));

        var fixtureVersion = new Option<string?>("--version")
        {
            Description = "Pinned LeanCorpus package version from src/devops/tests/fixtures/historical/fixtures.json."
        };
        var fixtureScenario = new Option<string?>("--scenario")
        {
            Description = "Historical scenario to generate, such as sparse-hnsw or migration."
        };
        var fixtureList = new Option<bool>("--list")
        {
            Description = "List catalogued historical package versions and scenarios."
        };
        var fixturePackageSource = new Option<string>("--package-source")
        {
            Description = "Only NuGet source used to restore the exact historical package.",
            DefaultValueFactory = _ => "https://api.nuget.org/v3/index.json"
        };
        var fixtureOutputDirectory = new Option<string?>("--output-dir")
        {
            Description = "New output directory for generated archives and manifests."
        };
        var fixtures = new Command("fixtures", "Deprecated compatibility route; use 'fixtures list' or 'fixtures generate'.");
        fixtures.Add(fixtureVersion);
        fixtures.Add(fixtureScenario);
        fixtures.Add(fixtureList);
        fixtures.Add(fixturePackageSource);
        fixtures.Add(fixtureOutputDirectory);
        fixtures.SetAction(result => handler.DataFixtures(new HistoricalFixturesCommandOptions(
            result.GetValue(fixtureVersion),
            result.GetValue(fixtureScenario),
            result.GetValue(fixtureList),
            result.GetValue(fixturePackageSource) ?? "https://api.nuget.org/v3/index.json",
            result.GetValue(fixtureOutputDirectory),
            result.GetValue(repository),
            LegacyRoute: true)));
        command.Add(fixtures);
        return command;
    }

    private static Command BuildLexiconCommand(ICommandHandler handler, Option<string?> repository)
    {
        var lexicon = new Command("lexicon", "Build the language pack data from pinned upstream sources.");
        var pack = new Option<string[]>("--pack")
        {
            Description = "Build only this pack, such as Rowles.LeanCorpus.Chinese (repeatable; default: all packs)."
        };
        var build = new Command("build",
            "Download each pinned source (verifying its SHA-256), compile the MeCab dictionaries, and write the pack data under artifacts/lexicons/packs.");
        build.Add(pack);
        build.SetAction(result => handler.Lexicon(new LexiconCommandOptions(
            "build", result.GetValue(pack) ?? [], result.GetValue(repository))));
        lexicon.Add(build);
        return lexicon;
    }

    private static Command BuildSnowballCommand(ICommandHandler handler, Option<string?> repository)
    {
        var snowball = new Command("snowball", "Generate, verify or fetch the data for the Snowball stemmer ports.");

        var equivalent = new Option<string[]>("--equivalent")
        {
            Description = "Keep a language's identity although its generated code changed (needs --reason)."
        };
        var reason = new Option<string?>("--reason")
        {
            Description = "Why the --equivalent languages' output is unchanged; recorded in analysis-versions.json."
        };
        var rebaseline = new Option<string[]>("--rebaseline")
        {
            Description = "Assign the next +rN revision to a Snowball language whose output changed."
        };
        var bump = new Option<string[]>("--bump")
        {
            Description = "Bump a Rowles-owned language whose output changed, as <code>=minor or <code>=patch."
        };
        var acceptFingerprints = new Option<bool>("--accept-fingerprints")
        {
            Description = "Record the pipeline fingerprints written by the analysis identity tests."
        };
        var codeOnly = new Option<bool>("--code-only")
        {
            Description = "Write only the generated algorithms, leaving the identities unchanged, so the identity tests can fingerprint changed code."
        };
        var generate = new Command("generate", "Regenerate the production Snowball algorithms and analysis identities.");
        generate.Add(equivalent);
        generate.Add(reason);
        generate.Add(rebaseline);
        generate.Add(bump);
        generate.Add(acceptFingerprints);
        generate.Add(codeOnly);
        generate.SetAction(result => handler.Snowball(new SnowballCommandOptions(
            "generate",
            result.GetValue(equivalent) ?? [],
            result.GetValue(reason),
            result.GetValue(rebaseline) ?? [],
            result.GetValue(bump) ?? [],
            result.GetValue(acceptFingerprints),
            result.GetValue(repository),
            result.GetValue(codeOnly))));

        var verify = new Command("verify", "Fail if the committed Snowball algorithms or identities differ from a fresh generation.");
        verify.SetAction(result => handler.Snowball(new SnowballCommandOptions(
            "verify", [], null, [], [], false, result.GetValue(repository))));

        var fetchData = new Command("fetch-data", "Download the pinned word lists that are not committed, verifying each SHA-256.");
        fetchData.SetAction(result => handler.Snowball(new SnowballCommandOptions(
            "fetch-data", [], null, [], [], false, result.GetValue(repository))));

        snowball.Add(generate);
        snowball.Add(verify);
        snowball.Add(fetchData);
        return snowball;
    }

    private static Command BuildFixturesCommand(ICommandHandler handler, Option<string?> repository)
    {
        var fixtures = new Command("fixtures", "List or generate pinned historical index fixtures.");

        var listVersion = new Option<string?>("--version")
        {
            Description = "Limit the listing to one pinned LeanCorpus package version."
        };
        var list = new Command("list", "List catalogued historical package versions and scenarios.");
        list.Add(listVersion);
        list.SetAction(result => handler.DataFixtures(new HistoricalFixturesCommandOptions(
            result.GetValue(listVersion), null, true,
            "https://api.nuget.org/v3/index.json", null, result.GetValue(repository))));

        var version = new Option<string?>("--version")
        {
            Description = "Pinned LeanCorpus package version from the historical fixture catalogue."
        };
        var scenario = new Option<string?>("--scenario")
        {
            Description = "Historical scenario to generate, such as sparse-hnsw or migration."
        };
        var packageSource = new Option<string>("--package-source", ["-PackageSource"])
        {
            Description = "Only NuGet source used to restore the exact historical package.",
            DefaultValueFactory = _ => "https://api.nuget.org/v3/index.json"
        };
        var outputDirectory = new Option<string?>("--output-dir", ["-OutputDir"])
        {
            Description = "New output directory for generated archives and manifests."
        };
        var generate = new Command("generate", "Generate pinned historical index fixtures.");
        generate.Add(version);
        generate.Add(scenario);
        generate.Add(packageSource);
        generate.Add(outputDirectory);
        generate.SetAction(result => handler.DataFixtures(new HistoricalFixturesCommandOptions(
            result.GetValue(version), result.GetValue(scenario), false,
            result.GetValue(packageSource) ?? "https://api.nuget.org/v3/index.json",
            result.GetValue(outputDirectory), result.GetValue(repository))));

        fixtures.Add(list);
        fixtures.Add(generate);
        return fixtures;
    }

    private static Command BuildCorpusCommand(ICommandHandler handler, Option<string?> repository)
    {
        var corpus = new Command("corpus", "Prepare benchmark corpora.");
        var bookCount = new Option<int>("--book-count", ["-BookCount"])
        {
            Description = "Number of Project Gutenberg books to prepare (default: 200).",
            DefaultValueFactory = _ => 200
        };
        var outputDirectory = new Option<string?>("--output-dir", ["-OutputDir"])
        {
            Description = "Output directory (dataset-specific default when omitted)."
        };
        var gutenberg = new Command("gutenberg", "Download and prepare the Project Gutenberg corpus.");
        gutenberg.Add(bookCount);
        gutenberg.Add(outputDirectory);
        gutenberg.SetAction(result => handler.Data(new DataCommandOptions(
            "gutenberg", result.GetValue(bookCount), result.GetValue(outputDirectory),
            "https://api.nuget.org/v3/index.json", result.GetValue(repository))));
        corpus.Add(gutenberg);
        return corpus;
    }

    private static Command BuildDataForgeCommand(ICommandHandler handler, Option<string?> repository)
    {
        var arguments = new Argument<string[]>("arguments")
        {
            Description = "DataForge tool command and arguments.",
            Arity = ArgumentArity.ZeroOrMore
        };
        var command = new Command("dataforge", "Run the DataForge generation and reference tool.");
        command.Add(arguments);
        command.SetAction(result => handler.DataForge(new DataForgeCommandOptions(
            result.GetValue(arguments) ?? [], result.GetValue(repository))));
        return command;
    }
}
