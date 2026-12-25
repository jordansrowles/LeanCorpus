using Rowles.LeanCorpus.Server.Core.Execution;
using Rowles.LeanCorpus.Server.Core.Storage;

namespace Rowles.LeanCorpus.Server.Core.Runtime;

internal readonly record struct ServerSyncContext(
    object Owner, ServerSyncPoint Point, LocalCommitReceipt? Receipt = null,
    string? Name = null, ServerRegistry? Registry = null);
