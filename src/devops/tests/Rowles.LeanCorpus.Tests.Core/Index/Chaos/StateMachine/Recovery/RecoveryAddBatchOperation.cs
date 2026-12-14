using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Recovery;

internal sealed class RecoveryAddBatchOperation(IReadOnlyList<ModelDocument> documents) : IndexRecoveryOperation
{
    public override IndexRecoveryModel Run(IndexRecoveryModel model) => model.AddBatch(documents);

    public override Property Check(IndexRecoveryHarness actual, IndexRecoveryModel model)
    {
        actual.AddBatch(documents);
        return Succeeds();
    }

    public override string ToString() => $"AddBatch([{string.Join(",", documents.Select(static document => document.Id))}])";
}
