using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Recovery;

internal sealed class RecoveryInspectOperation : IndexRecoveryOperation
{
    public override IndexRecoveryModel Run(IndexRecoveryModel model) => model;

    public override Property Check(IndexRecoveryHarness actual, IndexRecoveryModel model)
    {
        var recovery = actual.InspectRecovery();
        Assert.Equal(model.History.Latest.Generation, recovery.Generation);
        Assert.Equal(model.InvalidLatestCommitPresent, recovery.WasFallback);
        return Succeeds();
    }

    public override string ToString() => "InspectRecovery()";
}
