using System.CommandLine;
using Rowles.LeanCorpus.DevOps.Commands;

namespace Rowles.LeanCorpus.DevOps;

internal static partial class Program
{
    private static Command BuildLabCommand(ICommandHandler handler, Option<string?> repository)
    {
        var lab = new Command("lab", "Validate or execute a serial research playlist with retained evidence.");
        foreach (var action in new[] { "validate", "run" })
        {
            var command = new Command(action, action == "validate" ? "Validate the complete plan without execution or writes." : "Publish once and execute the complete serial plan.");
            var playlist = new Argument<string>("playlist") { Description = "Path to a schema-version 1 lab playlist." };
            var dry = new Option<bool>("--dry-run") { Description = "Print the resolved plan without publishing or launching workloads." };
            command.Add(playlist);
            if (action == "run") command.Add(dry);
            command.SetAction(result => handler.Lab(new LabCommandOptions(action, result.GetValue(playlist)!, action == "run" && result.GetValue(dry), result.GetValue(repository))));
            lab.Add(command);
        }
        return lab;
    }
}
