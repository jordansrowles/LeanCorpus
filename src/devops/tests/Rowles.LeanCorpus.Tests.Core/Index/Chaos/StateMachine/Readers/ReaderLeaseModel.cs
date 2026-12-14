using System.Collections.Immutable;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Readers;

internal sealed record ReaderLeaseModel(
    int Generation,
    int ReaderVersion,
    ImmutableDictionary<string, ModelDocument> Documents);
