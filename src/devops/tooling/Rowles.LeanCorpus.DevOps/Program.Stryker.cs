using System.CommandLine;
using Rowles.LeanCorpus.DevOps.Commands;

namespace Rowles.LeanCorpus.DevOps;

internal static partial class Program
{
    private static Command BuildStrykerCommand(ICommandHandler handler, Option<string?> repository)
    {
        var command = new Command("stryker", "Inspect or run the local Core mutation profile.");
        var list = new Command("list", "List the files in the critical profile without downloading Stryker.");
        list.SetAction(result => handler.Stryker(new(result.GetValue(repository), List: true)));
        var file = new Option<string?>("--file") { Description = "One Core path from 'stryker list'." };
        var all = new Option<bool>("--all") { Description = "Run the entire critical profile. This can take over an hour." };
        var serial = new Option<bool>("--serial") { Description = "Use a single worker to verify individual verdicts." };
        var dryRun = new Option<bool>("--dry-run") { Description = "Validate the selection and print the command without running it." };
        var run = new Command("run", "Run Stryker locally with either --file or --all.") { file, all, serial, dryRun };
        run.SetAction(result => handler.Stryker(new(result.GetValue(repository), File: result.GetValue(file),
            All: result.GetValue(all), Serial: result.GetValue(serial), DryRun: result.GetValue(dryRun))));
        command.Add(list);
        command.Add(run);
        return command;
    }
}
