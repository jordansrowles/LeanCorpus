using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Lifecycle;

/// <summary>Opens a searcher that checks its files in the background, and keeps it open over later steps.</summary>
internal sealed class OpenCheckedSearcherOperation : IndexLifecycleOperation
{
    public override IndexModel Run(IndexModel model) => model;

    public override Property Check(IndexHarness actual, IndexModel model)
    {
        actual.OpenCheckedSearcher(model.Committed);
        return Succeeds();
    }

    public override string ToString() => "OpenCheckedSearcher()";
}
