using Spectre.Console;

namespace Rowles.LeanCorpus.DevOps.Commands;

internal sealed partial class DevOpsWorkbench
{
    private void RunBenchmark()
    {
        string action = Select("Benchmarks", [
            "Back", "Run a benchmark suite", "Run a sustained workload", "Remote benchmark",
            "Qualification summary", "Explore benchmark catalogue"]);
        switch (action)
        {
            case "Run a benchmark suite":
                RunBenchmarkSuite();
                break;
            case "Run a sustained workload":
                RunBenchmarkWorkload();
                break;
            case "Remote benchmark":
                RunRemoteBenchmark();
                break;
            case "Qualification summary":
                RunBenchmarkQualificationSummary();
                break;
            case "Explore benchmark catalogue":
                ExecuteWithConfirmation(["benchmark", "--list"], "List registered benchmark suites and groups");
                break;
        }
    }

    private void RunBenchmarkSuite()
    {
        var suites = ConfigurationData.BenchmarkSuites.Keys
            .Concat(["all", "core", "text"])
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Prepend("Back")
            .ToArray();
        var suite = Select("Select a benchmark suite", suites);
        if (suite == "Back")
        {
            return;
        }

        var strategies = ConfigurationData.BenchmarkStrategies.Keys
            .Order(StringComparer.OrdinalIgnoreCase)
            .Prepend("Back")
            .ToArray();
        var strategy = Select("Benchmark strategy", strategies);
        if (strategy == "Back")
        {
            return;
        }

        var framework = Select("Target framework", ["Back", "net10.0", "net11.0"]);
        if (framework == "Back")
        {
            return;
        }

        var configuredAreas = ConfigurationData.BenchmarkGroups.Values
            .Select(static group => group.Area)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var selectedArea = Select("Benchmark area", ["Back", "All areas", .. configuredAreas]);
        if (selectedArea == "Back")
        {
            return;
        }
        var area = selectedArea == "All areas" ? null : selectedArea;

        var configuredGroups = ConfigurationData.BenchmarkGroups
            .Where(pair => area is null || pair.Value.Area.Equals(area, StringComparison.OrdinalIgnoreCase))
            .Select(static pair => pair.Key)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var selectedGroup = Select("Benchmark group", ["Back", "All groups", .. configuredGroups]);
        if (selectedGroup == "Back")
        {
            return;
        }
        var group = selectedGroup == "All groups" ? null : selectedGroup;

        var dry = Select("Benchmark mode", ["Back", "Dry smoke", "Full selected strategy"]);
        if (dry == "Back")
        {
            return;
        }

        console.Write(new Text($"Suite: {suite}\nStrategy: {strategy}\nFramework: {framework}\nArea: {area ?? "all"}\nGroup: {group ?? "all"}\nMode: {dry}"));
        console.WriteLine();
        if (Select("Run this benchmark selection?", ["Back", "Run benchmark"]) != "Run benchmark")
        {
            return;
        }

        var arguments = new List<string> { "benchmark", "--suite", suite, "--strat", strategy, "--framework", framework };
        if (area is not null)
            arguments.AddRange(["--area", area]);
        if (group is not null)
            arguments.AddRange(["--group", group]);
        if (dry == "Dry smoke")
            arguments.Add("--dry");
        _lastExitCode = operations.RunCommand(arguments, _promptCancellationToken);
    }

    private void RunBenchmarkWorkload()
    {
        string scenario = Select("Sustained workload scenario", [
            "Back", "ingest-throughput", "search-readonly", "ingest-search-refresh"]);
        if (scenario == "Back") return;
        string engine = Select("Workload engine", ["Back", "both", "core", "text"]);
        if (engine == "Back") return;
        string framework = Select("Target framework", ["Back", "net10.0", "net11.0"]);
        if (framework == "Back") return;
        string dataset = ReadValue("Benchmark dataset ID", "leancorpus-search");
        string mode = Select("Workload mode", ["Back", "Dry smoke", "Bounded workload"]);
        if (mode == "Back") return;

        var arguments = new List<string>
        {
            "benchmark", "workload", scenario,
            "--engine", engine,
            "--framework", framework,
            "--dataset", dataset
        };
        if (mode == "Dry smoke") arguments.Add("--dry");
        ExecuteWithConfirmation(arguments, $"Sustained workload: {scenario}, {engine}, {framework}, {mode}");
    }

    private void RunRemoteBenchmark()
    {
        string action = Select("Remote benchmark", ["Back", "Start", "Check status", "Cancel"]);
        if (action == "Back") return;

        var arguments = new List<string> { "benchmark", "remote", action switch
        {
            "Start" => "start",
            "Check status" => "status",
            "Cancel" => "cancel",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        }};
        if (action == "Start")
        {
            AddOptionalPair(arguments, "--host", ReadOptionalValue("Remote host (user@host)"));
            AddOptionalPair(arguments, "--path", ReadOptionalValue("Remote checkout path"));
            AddOptionalPair(arguments, "--branch", ReadOptionalValue("Remote branch"));
            AddOptionalPair(arguments, "--session", ReadOptionalValue("Remote session name"));
            string[] benchmarkArguments = ReadTokenArguments("Benchmark argument");
            if (benchmarkArguments.Length > 0) arguments.AddRange(["--", .. benchmarkArguments]);
        }
        else
        {
            string runId = ReadValue("Remote benchmark run ID", "");
            if (runId.Length == 0) return;
            arguments.AddRange(["--run-id", runId]);
        }
        ExecuteWithConfirmation(arguments, $"Remote benchmark: {action}");
    }

    private void RunBenchmarkQualificationSummary()
    {
        string mode = Select("Qualification summary", ["Back", "Plan a summary", "Summarise collected runs"]);
        if (mode == "Back") return;
        string reports = ReadValue("Collected run reports path", "collected-run-reports.json");
        string output = ReadValue("Summary output path", "qualification-summary.json");
        var arguments = new List<string>
        {
            "benchmark", "qualification-summary", "--reports", reports, "--output", output
        };
        if (mode == "Plan a summary")
        {
            arguments.Add("--plan-only");
        }
        else
        {
            string expectedRunCount = ReadValue("Expected report count", "");
            if (expectedRunCount.Length == 0) return;
            arguments.AddRange(["--expected-run-count", expectedRunCount]);
        }
        ExecuteWithConfirmation(arguments, $"Benchmark qualification summary: {mode}");
    }
}
