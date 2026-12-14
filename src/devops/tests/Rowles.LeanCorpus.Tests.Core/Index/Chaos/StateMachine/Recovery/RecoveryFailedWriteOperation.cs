using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Recovery;

internal sealed class RecoveryFailedWriteOperation : IndexRecoveryOperation
{
    public override bool Pre(IndexRecoveryModel model) => !model.InvalidLatestCommitPresent;
    public override IndexRecoveryModel Run(IndexRecoveryModel model) => model.Reopen();

    public override Property Check(IndexRecoveryHarness actual, IndexRecoveryModel model)
    {
        actual.FailMarkerWriteAndRestart();
        actual.AssertCommitted(model.History.Latest.Documents);
        return Succeeds();
    }

    public override string ToString() => "ArmIOFault(PartialWrite, .tmp, 1), PrepareCommit(), ClearIOFaults(), Restart()";
}
