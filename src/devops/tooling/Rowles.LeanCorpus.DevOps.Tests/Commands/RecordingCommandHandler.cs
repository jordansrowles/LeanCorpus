using System.CommandLine;
using System.CommandLine.Invocation;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rowles.LeanCorpus.DevOps.Commands;
using Rowles.LeanCorpus.DevOps.Repository;
using Rowles.LeanCorpus.DevOps.Testing;

namespace Rowles.LeanCorpus.DevOps.Tests.Commands;

/// <summary>Records the options of every command and reports success.</summary>
internal sealed class RecordingCommandHandler : ICommandHandler
{
    public List<object> Calls { get; } = [];

    public int Lab(LabCommandOptions options) => Record(options);
    public int BenchmarkRelease(ReleaseBenchmarkCommandOptions options) => Record(options);
    public int Build(BuildCommandOptions options) => Record(options);
    public int Clean(CleanCommandOptions options) => Record(options);
    public int Docs(DocsCommandOptions options) => Record(options);
    public int StartServer(ServerStartCommandOptions options) => Record(options);
    public int Report(ReportCommandOptions options) => Record(options);
    public int Coverage(CoverageCommandOptions options) => Record(options);
    public int Pack(PackCommandOptions options) => Record(options);
    public int Distribute(DistributeCommandOptions options) => Record(options);
    public int Data(DataCommandOptions options) => Record(options);
    public int DataFixtures(HistoricalFixturesCommandOptions options) => Record(options);
    public int DataForge(DataForgeCommandOptions options) => Record(options);
    public int Diagnostics(DiagnosticsCommandOptions options) => Record(options);
    public int Benchmark(BenchmarkCommandOptions options) => Record(options);
    public int BenchmarkRemote(BenchmarkRemoteCommandOptions options) => Record(options);
    public int BenchmarkQualificationSummary(BenchmarkQualificationSummaryCommandOptions options) => Record(options);
    public int Ui(UiCommandOptions options) => Record(options);
    public int ShowConfiguration(ConfigSummaryCommandOptions options) => Record(options);
    public int ValidateConfiguration(ConfigValidateCommandOptions options) => Record(options);
    public int Test(TestCommandOptions options) => Record(options);
    public int BackupRestoreMatrix(BackupRestoreMatrixCommandOptions options) => Record(options);
    public int Snowball(SnowballCommandOptions options) => Record(options);
    public int CiPlan(CiPlanOptions options) => Record(options);
    public int Stryker(StrykerCommandOptions options) => Record(options);
    public int Lexicon(LexiconCommandOptions options) => Record(options);

    private int Record(object options)
    {
        Calls.Add(options);
        return 0;
    }
}
