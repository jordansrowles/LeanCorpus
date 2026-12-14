using Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Recovery;

internal sealed record RecoveryCommand(string Name, string Text, RecoveryFaultKind Fault = default, int Prefix = 0, PowerLossMode Mode = default);
