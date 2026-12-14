using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Recovery;

internal sealed class RecoveryTemporaryFilesOperation : IndexRecoveryOperation
{
    public override IndexRecoveryModel Run(IndexRecoveryModel model) => model.Reopen();

    public override Property Check(IndexRecoveryHarness actual, IndexRecoveryModel model)
    {
        actual.WriteTemporaryFilesAndReopen();
        actual.AssertCommitted(model.History.Latest.Documents);
        return Succeeds();
    }

    public override string ToString() => "RecoverTemporaryFiles()";
}
