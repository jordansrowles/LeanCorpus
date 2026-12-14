using FsCheck;
using FsCheck.Experimental;
using FsCheck.Fluent;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.RetiredCodecs;

internal sealed class RetiredCodecLifecycleMachine : Machine<RetiredCodecLifecycleHarness, RetiredCodecLifecycleModel>
{
    public RetiredCodecLifecycleMachine() : base(30) { }

    public override Arbitrary<Setup<RetiredCodecLifecycleHarness, RetiredCodecLifecycleModel>> Setup =>
        Arb.ToArbitrary(Gen.Fresh(static () =>
            (Setup<RetiredCodecLifecycleHarness, RetiredCodecLifecycleModel>)new RetiredCodecSetup()));

    public override Gen<Operation<RetiredCodecLifecycleHarness, RetiredCodecLifecycleModel>> Next(
        RetiredCodecLifecycleModel model)
        => Gen.Elements(Enum.GetValues<RetiredCodecAction>())
            .Select(static action => (Operation<RetiredCodecLifecycleHarness, RetiredCodecLifecycleModel>)
                new RetiredCodecOperation(action));

    public override TearDown<RetiredCodecLifecycleHarness> TearDown => new RetiredCodecTearDown();

    private sealed class RetiredCodecSetup : Setup<RetiredCodecLifecycleHarness, RetiredCodecLifecycleModel>
    {
        public override RetiredCodecLifecycleModel Model() => new();
        public override RetiredCodecLifecycleHarness Actual() => new();
    }

    private sealed class RetiredCodecTearDown : TearDown<RetiredCodecLifecycleHarness>
    {
        public override void Actual(RetiredCodecLifecycleHarness actual) => actual.Dispose();
    }
}
