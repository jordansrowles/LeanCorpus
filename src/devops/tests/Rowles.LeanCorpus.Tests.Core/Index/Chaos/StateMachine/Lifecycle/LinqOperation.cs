using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Lifecycle;

internal sealed class LinqOperation(LinqSpec query) : IndexLifecycleOperation
{
    public override IndexModel Run(IndexModel model) => model;

    public override Property Check(IndexHarness actual, IndexModel model)
    {
        actual.AssertLinq(query, model.Committed);
        return Succeeds();
    }

    public override string ToString() => $"Linq({query})";
}
