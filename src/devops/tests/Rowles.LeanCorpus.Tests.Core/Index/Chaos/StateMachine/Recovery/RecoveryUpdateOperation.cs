using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Recovery;

internal sealed class RecoveryUpdateOperation(ModelDocument replacement) : IndexRecoveryOperation
{
    public override bool Pre(IndexRecoveryModel model) =>
        model.Working.ContainsKey(replacement.Id) && model.History.Latest.Contains(replacement.Id);

    public override IndexRecoveryModel Run(IndexRecoveryModel model) => model.Update(replacement);

    public override Property Check(IndexRecoveryHarness actual, IndexRecoveryModel model)
    {
        actual.Update(replacement);
        return Succeeds();
    }

    public override string ToString() => $"Update({replacement.Id})";
}
