using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Readers;

internal sealed class ReaderSearchOperation(int leaseId, SearchSpec search) : IndexReaderLifecycleOperation
{
    public override bool Pre(IndexReaderLifecycleModel model) => model.Leases.ContainsKey(leaseId);

    public override IndexReaderLifecycleModel Run(IndexReaderLifecycleModel model) => model;

    public override Property Check(IndexReaderLifecycleHarness actual, IndexReaderLifecycleModel model)
    {
        actual.AssertSearch(leaseId, search, model.Leases[leaseId].Documents);
        return Succeeds();
    }

    public override string ToString() => $"Search(lease={leaseId},{search})";
}
