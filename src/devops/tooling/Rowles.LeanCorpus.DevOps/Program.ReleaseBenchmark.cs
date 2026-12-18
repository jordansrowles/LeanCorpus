using System.CommandLine;
using Rowles.LeanCorpus.DevOps.Commands;

namespace Rowles.LeanCorpus.DevOps;

internal static partial class Program
{
    private static Command BuildReleaseBenchmarkCommand(ICommandHandler handler, Option<string?> repository)
    {
        var versions = new Option<string>("--versions")
        {
            Description = "latest-minors, all, or a comma-separated list from release-matrix.json (default: latest-minors).",
            DefaultValueFactory = _ => "latest-minors"
        };
        var scenarios = new Option<string?>("--scenarios") { Description = "Comma-separated scenarios (default: all). Ingest always runs because it builds the index." };
        var corpus = new Option<string?>("--corpus") { Description = "DataForge reference directory (default: the 500k Wikipedia reference)." };
        var work = new Option<string?>("--work") { Description = "Directory for the indexes under test. Put it on the disk you want to measure." };
        var resume = new Option<Guid?>("--resume") { Description = "Run ID whose finished cells are reused when the harness, corpus and queries are the same." };
        var smoke = new Option<bool>("--smoke") { Description = "Check every cell with a small generated corpus. The timings mean nothing." };
        var dry = new Option<bool>("--dry") { Description = "Print the passes without building or running anything." };
        var command = new Command("release", "Run the same scenarios against published package versions, with Lucene.NET first and last.");
        command.Add(versions);
        command.Add(scenarios);
        command.Add(corpus);
        command.Add(work);
        command.Add(resume);
        command.Add(smoke);
        command.Add(dry);
        command.SetAction(result => handler.BenchmarkRelease(new ReleaseBenchmarkCommandOptions(
            result.GetValue(versions)!, result.GetValue(scenarios), result.GetValue(corpus), result.GetValue(work),
            result.GetValue(resume), result.GetValue(smoke), result.GetValue(dry), result.GetValue(repository))));
        return command;
    }
}
