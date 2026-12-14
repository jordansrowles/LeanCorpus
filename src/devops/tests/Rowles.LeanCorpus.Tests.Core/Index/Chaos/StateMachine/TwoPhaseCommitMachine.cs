using FsCheck.Experimental;
using FsCheck.Fluent;
using FsCheck;
using Rowles.LeanCorpus.Tests.Core.Infrastructure;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine;

internal sealed class TwoPhaseCommitMachine : Machine<TwoPhaseCommitHarness, TwoPhaseCommitModel>
{
    public TwoPhaseCommitMachine() : base(30) { }

    public override Arbitrary<Setup<TwoPhaseCommitHarness, TwoPhaseCommitModel>> Setup =>
        Arb.ToArbitrary(Gen.Fresh(static () => (Setup<TwoPhaseCommitHarness, TwoPhaseCommitModel>)new TwoPhaseSetup()));

    public override Gen<Operation<TwoPhaseCommitHarness, TwoPhaseCommitModel>> Next(TwoPhaseCommitModel model)
    {
        var choices = new List<(int, Gen<Operation<TwoPhaseCommitHarness, TwoPhaseCommitModel>>)>
        {
            (15, Constant(new TwoPhasePublishOperation())),
            (10, Constant(new TwoPhaseRestartOperation()))
        };
        if (!model.HasPreparedCommit)
        {
            choices.Add((25, Constant(new TwoPhaseAddOperation(ModelDocument.Create(model.NextId)))));
            choices.Add((15, Constant(new TwoPhasePrepareOperation())));
            if (model.Working.Count > 0)
                choices.Add((15, Gen.Elements(model.Working.Keys.Select(id => (Operation<TwoPhaseCommitHarness, TwoPhaseCommitModel>)new TwoPhaseDeleteOperation(id)).ToArray())));
        }
        else
        {
            choices.Add((20, Constant(new TwoPhaseRollbackOperation())));
            choices.Add((5, Constant(new FailedPublicationOperation())));
        }
        return Gen.Frequency(choices.ToArray());
    }

    public override TearDown<TwoPhaseCommitHarness> TearDown => new TwoPhaseTearDown();

    private static Gen<Operation<TwoPhaseCommitHarness, TwoPhaseCommitModel>> Constant(TwoPhaseCommitOperation operation) => Gen.Constant<Operation<TwoPhaseCommitHarness, TwoPhaseCommitModel>>(operation);
    private sealed class TwoPhaseSetup : Setup<TwoPhaseCommitHarness, TwoPhaseCommitModel> { public override TwoPhaseCommitModel Model() => TwoPhaseCommitModel.Empty; public override TwoPhaseCommitHarness Actual() => new(); }
    private sealed class TwoPhaseTearDown : TearDown<TwoPhaseCommitHarness> { public override void Actual(TwoPhaseCommitHarness actual) => actual.Dispose(); }
}
