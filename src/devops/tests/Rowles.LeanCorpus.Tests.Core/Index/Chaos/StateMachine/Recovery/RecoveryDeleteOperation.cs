using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Recovery;

internal sealed class RecoveryDeleteOperation(string id) : IndexRecoveryOperation
{
    public override bool Pre(IndexRecoveryModel model) => model.Working.ContainsKey(id);

    public override IndexRecoveryModel Run(IndexRecoveryModel model) => model.Delete(id);

    public override Property Check(IndexRecoveryHarness actual, IndexRecoveryModel model)
    {
        actual.Delete(id);
        return Succeeds();
    }

    public override string ToString() => $"Delete({id})";
}
