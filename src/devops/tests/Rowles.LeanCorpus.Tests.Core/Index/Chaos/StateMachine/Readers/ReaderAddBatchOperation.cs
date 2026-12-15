using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Readers;

internal sealed class ReaderAddBatchOperation(IReadOnlyList<ModelDocument> documents) : IndexReaderLifecycleOperation
{
    public override IndexReaderLifecycleModel Run(IndexReaderLifecycleModel model) => model.AddBatch(documents);

    public override Property Check(IndexReaderLifecycleHarness actual, IndexReaderLifecycleModel model)
    {
        actual.AddBatch(documents);
        return Succeeds();
    }

    public override string ToString() => $"AddBatch([{string.Join(",", documents.Select(static document => document.Id))}])";
}
