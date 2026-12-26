using System.CommandLine;
using Rowles.LeanCorpus.DevOps.Commands;

namespace Rowles.LeanCorpus.DevOps;

internal static partial class Program
{
    private static Command BuildBenchmarkCommand(ICommandHandler handler, Option<string?> repository)
    {
        var suite = new Option<string>("--suite", ["-Suite"])
        {
            Description = "Benchmark suite (default: all).",
            DefaultValueFactory = _ => "all"
        };
        var strategy = new Option<string>("--strat", ["-Strat"])
        {
            Description = "Benchmark strategy (default: default).",
            DefaultValueFactory = _ => "default"
        };
        var framework = new Option<string>("--framework", ["-Framework"])
        {
            Description = "Benchmark target framework (default: net11.0).",
            DefaultValueFactory = _ => "net11.0"
        };
        var documentCount = new Option<int>("--doc-count", ["-DocCount"])
        {
            Description = "Override the strategy document count."
        };
        var timeoutMinutes = new Option<int?>("--timeout-minutes")
        {
            Description = "Override the configured aggregate benchmark timeout in minutes."
        };
        var dataset = new Option<string>("--dataset", ["-Dataset"])
        {
            Description = "Benchmark dataset ID (default: configured in benchmark-datasets.json).",
            DefaultValueFactory = _ => string.Empty
        };
        var referencePath = new Option<string?>("--reference-path", ["-ReferencePath"])
        {
            Description = "Frozen Wikipedia reference directory."
        };
        var area = new Option<string?>("--area", ["-Area"]);
        var group = new Option<string?>("--group", ["-Group"]);
        var profile = new Option<string?>("--profile") { Description = "Comma-separated DataForge dataset profiles from the semantic case manifest." };
        var selectedCase = new Option<string?>("--case") { Description = "Comma-separated semantic case-family IDs from benchmark-cases.json." };
        var engine = new Option<string?>("--engine") { Description = "Comma-separated engine IDs from the semantic case manifest." };
        var workloadId = new Option<string?>("--workload") { Description = "Comma-separated semantic workload IDs from the case manifest." };
        var maxCases = new Option<int>("--max-cases")
        {
            Description = "Maximum number of manifest cases in a bounded selection (default: 16, maximum: 64).",
            DefaultValueFactory = _ => 16
        };
        var sourceCommit = new Option<string?>("--source-commit", ["-SourceCommit"]);
        var sourceRef = new Option<string?>("--source-ref", ["-SourceRef"]);
        var sourceManifest = new Option<string?>("--source-manifest", ["-SourceManifest"]);
        var controlled = new Option<bool>("--controlled", ["-Controlled"]);
        var corpusOnly = new Option<bool>("--corpus-only", ["-CorpusOnly"]);
        var gcDump = new Option<bool>("--gc-dump", ["-GcDump"]);
        var prepareData = new Option<bool>("--prepare-data", ["-PrepareData"]);
        var bookCount = new Option<int>("--book-count", ["-BookCount"])
        {
            Description = "Gutenberg book count for data preparation (default: 200).",
            DefaultValueFactory = _ => 200
        };
        var dry = new Option<bool>("--dry", ["-Dry"]);
        var list = new Option<bool>("--list", ["-List"]);
        var arguments = new Argument<string[]>("arguments")
        {
            Description = "BenchmarkDotNet arguments following --.",
            Arity = ArgumentArity.ZeroOrMore
        };

        var command = new Command("benchmark", "Run selected BenchmarkDotNet suites and sustained workloads.");
        command.Add(BuildBenchmarkWorkloadCommand(handler, repository));
        command.Add(BuildReleaseBenchmarkCommand(handler, repository));
        command.Add(BuildBenchmarkQualificationSummaryCommand(handler, repository));
        command.Add(suite);
        command.Add(strategy);
        command.Add(framework);
        command.Add(documentCount);
        command.Add(timeoutMinutes);
        command.Add(dataset);
        command.Add(referencePath);
        command.Add(area);
        command.Add(group);
        command.Add(profile);
        command.Add(selectedCase);
        command.Add(engine);
        command.Add(workloadId);
        command.Add(maxCases);
        command.Add(sourceCommit);
        command.Add(sourceRef);
        command.Add(sourceManifest);
        command.Add(controlled);
        command.Add(corpusOnly);
        command.Add(gcDump);
        command.Add(prepareData);
        command.Add(bookCount);
        command.Add(dry);
        command.Add(list);
        command.Add(arguments);
        command.SetAction(result => handler.Benchmark(new BenchmarkCommandOptions(
            result.GetValue(suite) ?? "all",
            result.GetValue(strategy) ?? "default",
            result.GetValue(framework) ?? "net11.0",
            result.GetValue(documentCount),
            result.GetValue(dataset) ?? string.Empty,
            result.GetValue(referencePath),
            result.GetValue(area),
            result.GetValue(group),
            result.GetValue(sourceCommit),
            result.GetValue(sourceRef),
            result.GetValue(sourceManifest),
            result.GetValue(controlled),
            result.GetValue(corpusOnly),
            result.GetValue(gcDump),
            result.GetValue(prepareData),
            result.GetValue(bookCount),
            result.GetValue(dry),
            result.GetValue(list),
            result.GetValue(arguments) ?? [],
            result.GetValue(repository))
        {
            Profile = result.GetValue(profile),
            Case = result.GetValue(selectedCase),
            Engine = result.GetValue(engine),
            WorkloadId = result.GetValue(workloadId),
            MaxCases = result.GetValue(maxCases),
            TimeoutMinutes = result.GetValue(timeoutMinutes)
        }));
        return command;
    }

    private static Command BuildBenchmarkQualificationSummaryCommand(ICommandHandler handler, Option<string?> repository)
    {
        var reports = new Option<string>("--reports")
        {
            Description = "Collected run-report JSON array (default: collected-run-reports.json).",
            DefaultValueFactory = _ => "collected-run-reports.json"
        };
        var output = new Option<string>("--output")
        {
            Description = "Qualification summary JSON output (default: qualification-summary.json).",
            DefaultValueFactory = _ => "qualification-summary.json"
        };
        var expectedRunCount = new Option<int?>("--expected-run-count")
        {
            Description = "Expected report count including the smoke run and all planned benchmark shards. Required unless --plan-only is set."
        };
        var planOnly = new Option<bool>("--plan-only")
        {
            Description = "Write the schema-v1 summary without requiring completed runs or shard exit codes."
        };
        var command = new Command("qualification-summary", "Summarise collected benchmark run qualification and shard outcomes.");
        command.Add(reports);
        command.Add(output);
        command.Add(expectedRunCount);
        command.Add(planOnly);
        command.SetAction(result => handler.BenchmarkQualificationSummary(new BenchmarkQualificationSummaryCommandOptions(
            result.GetValue(reports) ?? "collected-run-reports.json",
            result.GetValue(output) ?? "qualification-summary.json",
            result.GetValue(planOnly),
            result.GetValue(expectedRunCount),
            result.GetValue(repository))));
        return command;
    }

    private static Command BuildBenchmarkWorkloadCommand(ICommandHandler handler, Option<string?> repository)
    {
        var scenario = new Argument<string>("scenario")
        {
            Description = "ingest-throughput, search-readonly or ingest-search-refresh.",
            Arity = ArgumentArity.ZeroOrOne,
            DefaultValueFactory = _ => "ingest-throughput"
        };
        var engine = new Option<string>("--engine") { DefaultValueFactory = _ => "both" };
        var framework = new Option<string>("--framework") { DefaultValueFactory = _ => "net11.0" };
        var dataset = new Option<string>("--dataset") { DefaultValueFactory = _ => "leancorpus-search" };
        var seed = new Option<ulong>("--seed") { DefaultValueFactory = _ => 42UL };
        var documents = new Option<int>("--doc-count") { DefaultValueFactory = _ => 128 };
        var searches = new Option<int>("--search-operations") { DefaultValueFactory = _ => -1 };
        var concurrency = new Option<int>("--concurrency") { DefaultValueFactory = _ => 2 };
        var queue = new Option<int>("--queue-capacity") { DefaultValueFactory = _ => 16 };
        var refresh = new Option<int>("--refresh-every") { DefaultValueFactory = _ => 16 };
        var duration = new Option<int>("--duration-seconds") { DefaultValueFactory = _ => 10 };
        var memory = new Option<int>("--memory-mib") { DefaultValueFactory = _ => 512 };
        var durability = new Option<string>("--durability") { DefaultValueFactory = _ => "explicit-commit" };
        var noRestore = new Option<bool>("--no-restore");
        var dry = new Option<bool>("--dry");
        var list = new Option<bool>("--list");
        var command = new Command("workload", "Run a bounded, deterministic sustained workload child.");
        command.Add(scenario);
        command.Add(engine);
        command.Add(framework);
        command.Add(dataset);
        command.Add(seed);
        command.Add(documents);
        command.Add(searches);
        command.Add(concurrency);
        command.Add(queue);
        command.Add(refresh);
        command.Add(duration);
        command.Add(memory);
        command.Add(durability);
        command.Add(noRestore);
        command.Add(dry);
        command.Add(list);
        command.SetAction(result => handler.Benchmark(BenchmarkCommandOptions.ForWorkload(new BenchmarkWorkloadOptions(
            result.GetValue(scenario) ?? "ingest-throughput",
            result.GetValue(engine) ?? "both",
            result.GetValue(framework) ?? "net11.0",
            result.GetValue(dataset) ?? "leancorpus-search",
            result.GetValue(seed),
            result.GetValue(documents),
            result.GetValue(searches),
            result.GetValue(concurrency),
            result.GetValue(queue),
            result.GetValue(refresh),
            result.GetValue(duration),
            result.GetValue(memory),
            result.GetValue(durability) ?? "explicit-commit",
            result.GetValue(noRestore),
            result.GetValue(dry),
            result.GetValue(list)), result.GetValue(repository))));
        return command;
    }
}
