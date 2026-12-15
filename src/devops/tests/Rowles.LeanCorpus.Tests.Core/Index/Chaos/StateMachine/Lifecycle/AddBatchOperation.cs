using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Lifecycle;

internal sealed class AddBatchOperation(IReadOnlyList<ModelDocument> documents) : IndexLifecycleOperation
{
    public override IndexModel Run(IndexModel model) => model.AddBatch(documents);

    public override Property Check(IndexHarness actual, IndexModel model)
    {
        actual.AddBatch(documents);
        actual.AssertCommitted(model);
        return Succeeds();
    }

    public override string ToString() => $"AddBatch([{string.Join(",", documents.Select(static document => document.Id))}])";
}
