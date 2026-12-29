using Rowles.LeanCorpus.DevOps.Commands;

namespace Rowles.LeanCorpus.DevOps;

internal sealed class UnimplementedCommandHandler(TextWriter error) : ICommandHandler
{
    public int Lab(LabCommandOptions options) => Missing("lab");
    public int BenchmarkRelease(ReleaseBenchmarkCommandOptions options) => Missing("benchmark release");
    public int Build(BuildCommandOptions options) => Missing("build");

    public int Clean(CleanCommandOptions options) => Missing("clean");

    public int Docs(DocsCommandOptions options) => Missing("docs");

    public int StartServer(ServerStartCommandOptions options) => Missing("server");

    public int Report(ReportCommandOptions options) => Missing("report");

    public int Coverage(CoverageCommandOptions options) => Missing("coverage");

    public int Pack(PackCommandOptions options) => Missing("pack");

    public int Distribute(DistributeCommandOptions options) => Missing("distribute");

    public int Data(DataCommandOptions options) => Missing("data");

    public int DataFixtures(HistoricalFixturesCommandOptions options) => Missing("data fixtures");

    public int DataForge(DataForgeCommandOptions options) => Missing("dataforge");

    public int Diagnostics(DiagnosticsCommandOptions options) => Missing("diagnostics");

    public int Benchmark(BenchmarkCommandOptions options) => Missing("benchmark");

    public int BenchmarkRemote(BenchmarkRemoteCommandOptions options) => Missing("benchmark remote");

    public int BenchmarkQualificationSummary(BenchmarkQualificationSummaryCommandOptions options) => Missing("benchmark qualification-summary");

    public int Ui(UiCommandOptions options) => Missing("ui");

    public int ShowConfiguration(ConfigSummaryCommandOptions options) => Missing("config");

    public int ValidateConfiguration(ConfigValidateCommandOptions options) => Missing("config validate");

    public int Test(TestCommandOptions options) => Missing("test");

    public int BackupRestoreMatrix(BackupRestoreMatrixCommandOptions options) => Missing("test backup-restore-matrix");

    public int Snowball(SnowballCommandOptions options) => Missing("snowball");

    public int CiPlan(CiPlanOptions options) => Missing("ci plan");
    public int Stryker(StrykerCommandOptions options) => Missing("stryker");
    public int Lexicon(LexiconCommandOptions options) => Missing("lexicon");

    private int Missing(string command)
    {
        error.WriteLine($"The managed '{command}' service has not been implemented.");
        return 1;
    }
}
