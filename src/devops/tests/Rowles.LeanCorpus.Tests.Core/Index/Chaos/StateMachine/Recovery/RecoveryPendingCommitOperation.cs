using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Recovery;

internal sealed class RecoveryPendingCommitOperation : IndexRecoveryOperation
{
    public override bool Pre(IndexRecoveryModel model) => !model.InvalidLatestCommitPresent;

    public override IndexRecoveryModel Run(IndexRecoveryModel model) => model.Commit();

    public override Property Check(IndexRecoveryHarness actual, IndexRecoveryModel model)
    {
        actual.PrepareCommitAndReopen();
        var recovery = actual.InspectRecovery();
        Assert.Equal(model.History.Latest.Generation, recovery.Generation);
        Assert.False(recovery.WasFallback);
        actual.AssertCommitted(model.History.Latest.Documents);
        return Succeeds();
    }

    public override string ToString() => "PrepareCommitAndRestart()";
}
