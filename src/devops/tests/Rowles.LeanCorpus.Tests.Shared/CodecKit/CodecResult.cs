namespace Rowles.LeanCorpus.Tests.Shared.CodecKit;

internal sealed record CodecResult(CodecOutcome Outcome, long Consumed, string? Failure);
