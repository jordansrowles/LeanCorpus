using FsCheck;
using FsCheck.Experimental;
using FsCheck.Fluent;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Lifecycle;

internal sealed class IndexLifecycleMachine : Machine<IndexHarness, IndexModel>
{
    private const int MaxTraceLength = 30;

    private static readonly IReadOnlyList<Operation<IndexHarness, IndexModel>> SearchOperations =
        SearchSpec.Cases
            .Select(static search => (Operation<IndexHarness, IndexModel>)new SearchOperation(search))
            .ToArray();

    private readonly bool _mergeAndCheckFiles;
    private readonly bool _linq;
    private readonly bool _queries;

    // The extra steps are opt in, because they would change what the recorded replay seeds generate.
    public IndexLifecycleMachine(bool mergeAndCheckFiles = false, bool linq = false, bool queries = false) : base(MaxTraceLength)
    {
        _mergeAndCheckFiles = mergeAndCheckFiles;
        _linq = linq;
        _queries = queries;
    }

    public override Arbitrary<Setup<IndexHarness, IndexModel>> Setup =>
        Arb.ToArbitrary(Gen.Fresh(static () => (Setup<IndexHarness, IndexModel>)new IndexLifecycleSetup()));

    public override Gen<Operation<IndexHarness, IndexModel>> Next(IndexModel model)
    {
        var choices = new List<(int, Gen<Operation<IndexHarness, IndexModel>>)>
        {
            (25, Constant(new AddOperation(ModelDocument.Create(model.NextId)))),
            (15, Constant(new AddBatchOperation(CreateBatch(model.NextId)))),
            (15, Constant(new AddAsyncOperation(ModelDocument.Create(model.NextId)))),
            (10, Constant(new AddBatchAsyncOperation(CreateBatch(model.NextId)))),
            (2, Constant(new ObserveCommitOperation())),
            (15, Constant(new CommitOperation())),
            (20, Gen.Elements(SearchOperations.ToArray())),
            (5, Constant(new ReopenOperation()))
        };

        if (_mergeAndCheckFiles)
        {
            choices.Add((15, Constant(new OpenCheckedSearcherOperation())));
            choices.Add((15, Constant(new FinishFileCheckOperation())));
            choices.Add((10, Gen.Select(Gen.Choose(0, 100_000), static choice =>
                (Operation<IndexHarness, IndexModel>)new CheckDamagedCopyOperation(choice))));
            choices.Add((10, Constant(new ForceMergeOperation())));
        }

        if (_linq)
        {
            choices.Add((60, LinqSpec.Generator.Select(static query =>
                (Operation<IndexHarness, IndexModel>)new LinqOperation(query))));
            choices.Add((10, Constant(new ForceMergeOperation())));
        }

        if (_queries)
        {
            choices.Add((60, QuerySpec.Generator.Select(static query =>
                (Operation<IndexHarness, IndexModel>)new QueryOperation(query))));
            choices.Add((10, Constant(new ForceMergeOperation())));
        }

        if (model.Working.Count > 0)
        {
            var deletes = model.Working.Keys
                .OrderBy(static id => id, StringComparer.Ordinal)
                .Select(static id => (Operation<IndexHarness, IndexModel>)new DeleteOperation(id))
                .ToArray();
            choices.Add((10, Gen.Elements(deletes)));
        }

        var updates = model.Working.Values
            .Where(document => model.Committed.ContainsKey(document.Id))
            .OrderBy(static document => document.Id, StringComparer.Ordinal)
            .Select(static document => (Operation<IndexHarness, IndexModel>)new UpdateOperation(document.Replacement()))
            .ToArray();
        if (updates.Length > 0)
            choices.Add((10, Gen.Elements(updates)));


        return Gen.Frequency(choices.ToArray());
    }

    public override TearDown<IndexHarness> TearDown => new IndexLifecycleTearDown();

    private static Gen<Operation<IndexHarness, IndexModel>> Constant(IndexLifecycleOperation operation) =>
        Gen.Constant<Operation<IndexHarness, IndexModel>>(operation);

    private static ModelDocument[] CreateBatch(int firstNumber)
    {
        int count = 1 + firstNumber % 3;
        return Enumerable.Range(firstNumber, count)
            .Select(ModelDocument.Create)
            .ToArray();
    }

    private sealed class IndexLifecycleSetup : Setup<IndexHarness, IndexModel>
    {
        public override IndexModel Model() => IndexModel.Empty;
        public override IndexHarness Actual() => new();
    }

    private sealed class IndexLifecycleTearDown : TearDown<IndexHarness>
    {
        public override void Actual(IndexHarness actual)
        {
            using (actual)
                actual.CommitTheRest();
        }
    }
}
