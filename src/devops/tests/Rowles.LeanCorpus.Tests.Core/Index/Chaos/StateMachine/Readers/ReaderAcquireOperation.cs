using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Readers;

internal sealed class ReaderAcquireOperation(int leaseId) : IndexReaderLifecycleOperation
{
    public override bool Pre(IndexReaderLifecycleModel model) => !model.Leases.ContainsKey(leaseId);

    public override IndexReaderLifecycleModel Run(IndexReaderLifecycleModel model) => model.Acquire(leaseId);

    public override Property Check(IndexReaderLifecycleHarness actual, IndexReaderLifecycleModel model)
    {
        actual.Acquire(leaseId);
        actual.AssertLease(leaseId, model.Leases[leaseId]);
        actual.AssertDiagnostics(model);
        return Succeeds();
    }

    public override string ToString() => $"Acquire({leaseId})";
}
