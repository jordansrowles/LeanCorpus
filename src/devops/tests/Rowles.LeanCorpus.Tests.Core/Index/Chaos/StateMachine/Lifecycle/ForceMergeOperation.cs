using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Lifecycle;

/// <summary>Commits, then merges the index into one segment.</summary>
internal sealed class ForceMergeOperation : IndexLifecycleOperation
{
    public override IndexModel Run(IndexModel model) => model.Commit();

    public override Property Check(IndexHarness actual, IndexModel model)
    {
        actual.ForceMerge();
        actual.AssertCommitted(model);
        return Succeeds();
    }

    public override string ToString() => "ForceMerge()";
}
