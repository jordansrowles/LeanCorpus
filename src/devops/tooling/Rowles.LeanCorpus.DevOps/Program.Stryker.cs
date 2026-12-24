using System.CommandLine;
using Rowles.LeanCorpus.DevOps.Commands;
using Rowles.LeanCorpus.DevOps.Testing;

namespace Rowles.LeanCorpus.DevOps;

internal static partial class Program
{
    private static Command BuildStrykerCommand(ICommandHandler handler, Option<string?> repository)
    {
        var command = new Command("stryker", "Inspect or run local mutation tests.");
        var list = new Command("list", "List the files in the critical profile without downloading Stryker.");
        list.SetAction(result => handler.Stryker(new(result.GetValue(repository), List: true)));
        var file = new Option<string?>("--file") { Description = "One Core path from 'stryker list'. With --area, any files or folders in that area, separated by commas." };
        var all = new Option<bool>("--all") { Description = "Run the entire critical profile. This can take over an hour." };
        var area = new Option<string?>("--area") { Description = $"Run every file in one area: {string.Join(", ", StrykerArea.Names)}. Large areas take many hours." };
        var concurrency = new Option<int?>("--concurrency") { Description = "Number of workers. The default is 2." };
        var chaos = new Option<bool>("--chaos") { Description = "With a Core --area, run its chaos tests too. Slower, and some use random input, so confirm a verdict before relying on it." };
        var serial = new Option<bool>("--serial") { Description = "Use a single worker to verify individual verdicts." };
        var dryRun = new Option<bool>("--dry-run") { Description = "Validate the selection and print the command without running it." };
        var run = new Command("run", "Run Stryker locally with --file, --all or --area.") { file, all, area, chaos, concurrency, serial, dryRun };
        run.SetAction(result => handler.Stryker(new(result.GetValue(repository), File: result.GetValue(file),
            All: result.GetValue(all), Serial: result.GetValue(serial), DryRun: result.GetValue(dryRun),
            Area: result.GetValue(area), Concurrency: result.GetValue(concurrency), Chaos: result.GetValue(chaos))));
        command.Add(list);
        command.Add(run);
        return command;
    }
}
