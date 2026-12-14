using Rowles.LeanCorpus.Diagnostics;

namespace Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;

internal sealed record StorageRule(FileOperation Operation, StorageEffect Effect, string Suffix,
    int Occurrence = 1, int Bytes = 0, StoreCheckpoint? After = null, string? RelativePath = null,
    long? Start = null, long? End = null);
