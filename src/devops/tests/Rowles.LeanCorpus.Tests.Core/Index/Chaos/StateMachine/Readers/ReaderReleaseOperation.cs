using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Readers;

internal sealed class ReaderReleaseOperation(int leaseId) : IndexReaderLifecycleOperation
{
    public override bool Pre(IndexReaderLifecycleModel model) => model.Leases.ContainsKey(leaseId);

    public override IndexReaderLifecycleModel Run(IndexReaderLifecycleModel model) => model.Release(leaseId);

    public override Property Check(IndexReaderLifecycleHarness actual, IndexReaderLifecycleModel model)
    {
        actual.Release(leaseId);
        actual.AssertDiagnostics(model);
        return Succeeds();
    }

    public override string ToString() => $"Release({leaseId})";
}
