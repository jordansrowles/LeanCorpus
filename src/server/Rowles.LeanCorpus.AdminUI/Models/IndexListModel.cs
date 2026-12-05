namespace Rowles.LeanCorpus.AdminUI.Models;

/// <summary>Index list view model. <see cref="DetailsUrl"/> lets each host supply its own routes.</summary>
public sealed record IndexListModel(IReadOnlyList<IndexRow> Rows, string? Error, Func<string, string> DetailsUrl);
