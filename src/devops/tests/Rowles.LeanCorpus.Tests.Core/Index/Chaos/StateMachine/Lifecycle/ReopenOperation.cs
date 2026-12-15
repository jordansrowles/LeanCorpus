using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Lifecycle;

internal sealed class ReopenOperation : IndexLifecycleOperation
{
    public override IndexModel Run(IndexModel model) => model.Reopen();

    public override Property Check(IndexHarness actual, IndexModel model)
    {
        actual.Reopen();
        actual.AssertCommitted(model);
        return Succeeds();
    }

    public override string ToString() => "Reopen()";
}
