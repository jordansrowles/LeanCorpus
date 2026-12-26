using FsCheck;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Lifecycle;

internal sealed class QueryOperation(QuerySpec query) : IndexLifecycleOperation
{
    public override IndexModel Run(IndexModel model) => model;

    public override Property Check(IndexHarness actual, IndexModel model)
    {
        actual.AssertQuery(query, model.Committed);
        return Succeeds();
    }

    public override string ToString() => $"Query({query})";
}
