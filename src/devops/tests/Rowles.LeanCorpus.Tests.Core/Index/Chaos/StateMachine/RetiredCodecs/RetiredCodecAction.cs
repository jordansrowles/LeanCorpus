namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.RetiredCodecs;

internal enum RetiredCodecAction
{
    Read,
    OpenWriter,
    Import,
    Merge,
    Migrate
}
