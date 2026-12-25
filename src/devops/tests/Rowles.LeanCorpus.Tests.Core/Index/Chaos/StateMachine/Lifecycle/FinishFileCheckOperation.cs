using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Lifecycle;

/// <summary>Waits for the held searcher's file check, which must find no damage, and closes the searcher.</summary>
internal sealed class FinishFileCheckOperation : IndexLifecycleOperation
{
    public override IndexModel Run(IndexModel model) => model;

    public override Property Check(IndexHarness actual, IndexModel model)
    {
        actual.FinishFileCheck();
        return Succeeds();
    }

    public override string ToString() => "FinishFileCheck()";
}
