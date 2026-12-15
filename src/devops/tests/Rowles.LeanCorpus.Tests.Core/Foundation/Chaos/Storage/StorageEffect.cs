namespace Rowles.LeanCorpus.Tests.Core.Infrastructure.Chaos.Storage;

internal enum StorageEffect { Fail, Deny, Sharing, Locked, DeletePending, PartialWrite, ShortRead, Delay, Block, Shuffle, Corrupt, Truncate, Delete }
