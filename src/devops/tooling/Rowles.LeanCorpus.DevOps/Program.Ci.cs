using System.CommandLine;
using Rowles.LeanCorpus.DevOps.Commands;

namespace Rowles.LeanCorpus.DevOps;

internal static partial class Program
{
    private static Command BuildCiCommand(ICommandHandler handler, Option<string?> repository)
    {
        var parent = new Command("ci", "Inspect the validation required for a change.");
        var basis = new Option<string>("--base") { Required = true, Description = "Immediate target branch commit." };
        var head = new Option<string>("--head") { Required = true, Description = "Source branch commit." };
        var profile = new Option<string>("--profile") { DefaultValueFactory = _ => "pr" };
        profile.AcceptOnlyFromAmong("pr", "observe");
        var plan = new Command("plan", "Print a JSON plan for the merge-base diff without running tests.") { basis, head, profile };
        plan.SetAction(result => handler.CiPlan(new(result.GetValue(repository), result.GetValue(basis)!,
            result.GetValue(head)!, result.GetValue(profile)!)));
        parent.Add(plan);
        return parent;
    }
}
