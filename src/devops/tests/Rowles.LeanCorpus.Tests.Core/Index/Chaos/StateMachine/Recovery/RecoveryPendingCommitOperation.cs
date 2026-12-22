using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Recovery;

internal sealed class RecoveryPendingCommitOperation : IndexRecoveryOperation
{
    public override bool Pre(IndexRecoveryModel model) => !model.InvalidLatestCommitPresent;

    // Closing the writer abandons the prepared commit, so the index reopens at the last commit.
    public override IndexRecoveryModel Run(IndexRecoveryModel model) => model.Reopen();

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
