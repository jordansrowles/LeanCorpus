using System.Text.Json;
using Rowles.LeanCorpus.DevOps.Infrastructure;
using Rowles.LeanCorpus.DevOps.Labs;
using Rowles.LeanCorpus.DevOps.Terminal;
using Rowles.LeanCorpus.Lab.Workload;
using Rowles.LeanCorpus.Labs;

namespace Rowles.LeanCorpus.DevOps.Tests.Labs;

public sealed class LabEvidenceTests : IDisposable
{
    private readonly string root = RepositoryTemporaryStorage.NewPath("devops-tests", "lab-evidence-");
    private readonly LabInput input = new()
    {
        SchemaVersion = 1, RunId = "0001", Scenario = "W00", Profile = "A", SourceCommit = new('a', 40),
        PlanSha256 = new('b', 64), OutputDirectory = "unused", RuntimeVersion = "10.0.14", Parameters = [], Fixtures = [],
        RuntimeConfig = new() { ["System.GC.Server"] = JsonSerializer.SerializeToElement(false) }
    };
    private LabEvidence Evidence => new()
    {
        SchemaVersion = 1, RunId = "0001", Scenario = "W00", Profile = "A", InputSha256 = new('c', 64),
        Correctness = new("passed", new('d', 64)), Configuration = new("verified", input.RuntimeConfig),
        Runtime = new(".NET 10.0.14", "10.0.14", 1234), Metrics = new() { ["operations"] = 1 }
    };

    public LabEvidenceTests() => Directory.CreateDirectory(root);

    [Fact]
    public void RequiresTerminalIdentityRuntimeCorrectnessAndEffectiveConfiguration()
    {
        Assert.Equal("valid", Assess(Evidence).Measurement);
        foreach (var evidence in new[]
        {
            Evidence with { RunId = "wrong" }, Evidence with { InputSha256 = new('f', 64) },
            Evidence with { Runtime = new("other", "11.0.0", 1) },
            Evidence with { Correctness = new("failed", new('d', 64)) },
            Evidence with { Configuration = new("unverified", []) },
            Evidence with { Configuration = new("verified", []) },
            Evidence with { Configuration = new("verified", new() { ["System.GC.Server"] = JsonSerializer.SerializeToElement(true) }) },
            Evidence with { Correctness = new("passed", "not a hash") },
            Evidence with { Metrics = [] }
        }) Assert.Equal("invalid", Assess(evidence).Measurement);
    }

    [Theory]
    [InlineData("CommandFailure", 1)]
    [InlineData("CommandFailure", 0)]
    [InlineData("ValidationFailure", 0)]
    [InlineData("Success", 1)]
    [InlineData("Success", null)]
    [InlineData("Timeout", null)]
    [InlineData("Cancelled", null)]
    [InlineData("InfrastructureFailure", null)]
    public void NonSuccessfulProcessCannotBePromotedByValidEvidence(string outcome, int? exit)
        => Assert.Equal("invalid", Assess(Evidence, Enum.Parse<OutcomeKind>(outcome), exit).Measurement);

    [Fact]
    public void ZeroExitWithoutResultIsInvalid()
    {
        var record = LabCommandService.Assess(Record, input, new('c', 64), Process(OutcomeKind.Success, 0), Path.Combine(root, "missing.json"));
        Assert.Equal("invalid", record.Measurement);
    }

    [Fact]
    public void IndependentOracleHandlesKnownCosinesTiesAndInvalidResults()
    {
        Assert.Equal(1d, VectorOracle.Cosine([1, 0], [2, 0]));
        Assert.Equal(0d, VectorOracle.Cosine([1, 0], [0, 1]));
        Assert.Equal(-1d, VectorOracle.Cosine([1, 0], [-2, 0]));
        Assert.Equal(0d, VectorOracle.Cosine([0, 0], [2, 0]));
        Assert.Equal(Math.Sqrt(0.5), VectorOracle.Cosine([1, 1], [1, 0]), 12);
        float[][] corpus = [[1, 0], [0, 1], [0, 1], [-1, 0]];
        var truth = VectorOracle.Search(corpus, [1, 0], 2);
        Assert.Equal([0, 1], truth.Select(p => p.Id));
        Assert.Equal(1, VectorOracle.Recall(corpus, [1, 0], truth, [0, 2]));
        Assert.Equal(0.5, VectorOracle.Recall(corpus, [1, 0], truth, [1, 2]));
        foreach (int[] invalid in new int[][] { [0, 0], [0, 4], [0, -1], [0, 1, 2] })
            Assert.Throws<InvalidDataException>(() => VectorOracle.Recall(corpus, [1, 0], truth, invalid));
    }

    private LabChildRecord Assess(LabEvidence evidence, OutcomeKind outcome = OutcomeKind.Success, int? exit = 0)
    {
        var path = Path.Combine(root, "results.json");
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(evidence, LabProtocol.Json));
        return LabCommandService.Assess(Record, input, new('c', 64), Process(outcome, exit), path);
    }
    private static LabChildRecord Record => new(1, "test", "W00", "A", null, "running", "not-assessed", "not-assessed");
    private ProcessResult Process(OutcomeKind outcome, int? exit) => new(outcome, exit, [], [], 0, 0, TimeSpan.FromSeconds(1), Path.Combine(root, "stdout.log"), Path.Combine(root, "stderr.log"), null);
    public void Dispose() => Directory.Delete(root, true);
}
