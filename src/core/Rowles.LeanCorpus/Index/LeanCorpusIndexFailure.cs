namespace Rowles.LeanCorpus.Index;

/// <summary>The most recent failure recorded by a <see cref="LeanCorpusIndexHandle"/>.</summary>
/// <param name="Component">The component that failed, for example <c>commit</c>, <c>refresh</c>, <c>writer</c> or <c>close</c>.</param>
/// <param name="Exception">The failure.</param>
/// <param name="OccurredAt">When the failure was recorded.</param>
public sealed record LeanCorpusIndexFailure(string Component, Exception Exception, DateTimeOffset OccurredAt);
