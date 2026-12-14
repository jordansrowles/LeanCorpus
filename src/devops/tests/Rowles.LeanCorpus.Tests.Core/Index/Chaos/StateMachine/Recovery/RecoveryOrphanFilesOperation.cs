using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Recovery;

internal sealed class RecoveryOrphanFilesOperation : IndexRecoveryOperation
{
    public override IndexRecoveryModel Run(IndexRecoveryModel model) => model.Reopen();

    public override Property Check(IndexRecoveryHarness actual, IndexRecoveryModel model)
    {
        actual.WriteOrphanFilesAndReopen();
        actual.AssertCommitted(model.History.Latest.Documents);
        return Succeeds();
    }

    public override string ToString() => "RecoverOrphanFiles()";
}
