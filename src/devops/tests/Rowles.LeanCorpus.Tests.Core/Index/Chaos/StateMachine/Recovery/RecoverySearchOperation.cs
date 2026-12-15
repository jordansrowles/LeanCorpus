using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Recovery;

internal sealed class RecoverySearchOperation(SearchSpec search) : IndexRecoveryOperation
{
    public override IndexRecoveryModel Run(IndexRecoveryModel model) => model;

    public override Property Check(IndexRecoveryHarness actual, IndexRecoveryModel model)
    {
        actual.AssertSearch(search, model.History.Latest.Documents);
        return Succeeds();
    }

    public override string ToString() => $"Search({search})";
}
