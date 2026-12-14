using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Recovery;

internal sealed class RecoveryDeleteLatestOperation : IndexRecoveryOperation
{
    public override bool Pre(IndexRecoveryModel model) => model.History.Commits.Count > 1;

    public override IndexRecoveryModel Run(IndexRecoveryModel model) => model.Fallback(invalidLatestCommitPresent: false);

    public override Property Check(IndexRecoveryHarness actual, IndexRecoveryModel model)
    {
        var recovery = actual.DeleteLatestCommitAndReopen();
        Assert.Equal(model.History.Latest.Generation, recovery.Generation);
        Assert.Equal(model.InvalidLatestCommitPresent, recovery.WasFallback);
        actual.AssertCommitted(model.History.Latest.Documents);
        return Succeeds();
    }

    public override string ToString() => "DeleteLatestCommitAndRecover()";
}
