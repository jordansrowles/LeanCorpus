using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Lifecycle;

internal sealed class SearchOperation(SearchSpec search) : IndexLifecycleOperation
{
    public override IndexModel Run(IndexModel model) => model;

    public override Property Check(IndexHarness actual, IndexModel model)
    {
        actual.AssertSearch(search, model.Committed);
        return Succeeds();
    }

    public override string ToString() => $"Search({search})";
}
