using Rowles.LeanCorpus.Tests.Shared.Chaos.Execution;
using Rowles.LeanCorpus.Tests.Shared.Chaos.Replay;
using Rowles.LeanCorpus.Tests.Shared.Chaos.Shrinking;

namespace Rowles.LeanCorpus.Tests.Core.Foundation.Unit;

[Category(TestCategory.Unit)]
[Area(TestArea.Foundation)]
public sealed class ChaosInfrastructureTests
{
    [Fact]
    public void EvidenceIsDeferredAndCaptureErrorsPreserveTheOriginalFailure()
    {
        var captured = new Dictionary<string, string>(StringComparer.Ordinal);
        var evidence = new FailureEvidence(captured.Add);
        evidence.Add("broken", () => throw new IOException("snapshot failed"));
        evidence.Add("trace", () => "completed");
        evidence.Run(() => { });
        Assert.Empty(captured);
        var failure = new InvalidOperationException("original");
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => evidence.Run(() => throw failure)));
        Assert.Equal("completed", captured["trace"]);
        Assert.Contains("snapshot failed", captured["broken"], StringComparison.Ordinal);
    }

    [Fact]
    public void ShrinkingRetainsTheRequiredCommandAndFault()
    {
        var replay = new ChaosReplayEnvelope(1, new("storage", "marker", "shrinking"), [], [])
        {
            Kind = ChaosReplayKind.Storage,
            Commands = ["Add()", "Arm(PartialMarker, 8)", "Commit()"],
            Io = new(256, [new("Open", "Fail", ".unused"), new("Write", "PartialWrite", ".tmp", 4, 8)])
        };
        var minimal = ChaosShrinker.Minimise(replay, candidate =>
            candidate.Commands is { } commands && commands.Contains("Commit()") &&
            commands.Any(command => command.StartsWith("Arm(", StringComparison.Ordinal)) &&
            candidate.Io!.Rules.Any(rule => rule.Operation == "Write" && rule.Bytes >= 2));
        Assert.NotNull(minimal.Commands);
        Assert.Equal(["Arm(PartialMarker, 0)", "Commit()"], minimal.Commands);
        Assert.Equal(0L, minimal.Io!.Budget);
        Assert.Equal(new ChaosIoRule("Write", "PartialWrite", ".tmp", 1, 2), Assert.Single(minimal.Io.Rules));
    }
}
