using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Recovery;

internal sealed class RecoveryAddOperation(ModelDocument document) : IndexRecoveryOperation
{
    public override IndexRecoveryModel Run(IndexRecoveryModel model) => model.Add(document);

    public override Property Check(IndexRecoveryHarness actual, IndexRecoveryModel model)
    {
        actual.Add(document);
        return Succeeds();
    }

    public override string ToString() => $"Add({document.Id})";
}
