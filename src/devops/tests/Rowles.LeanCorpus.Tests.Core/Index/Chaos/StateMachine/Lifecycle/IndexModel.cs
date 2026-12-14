using System.Collections.Immutable;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine.Lifecycle;

internal sealed record IndexModel(
    ImmutableDictionary<string, ModelDocument> Working,
    ImmutableDictionary<string, ModelDocument> Committed,
    int NextId)
{
    public static IndexModel Empty { get; } = new(
        CreateDocumentMap(),
        CreateDocumentMap(),
        0);


    public IndexModel Add(ModelDocument document) => this with
    {
        Working = Working.Add(document.Id, document),
        NextId = NextId + 1
    };

    public IndexModel AddBatch(IReadOnlyList<ModelDocument> documents)
    {
        var working = Working;
        foreach (var document in documents)
            working = working.Add(document.Id, document);

        return this with
        {
            Working = working,
            NextId = NextId + documents.Count
        };
    }

    public IndexModel Delete(string id) => this with { Working = Working.Remove(id) };

    public IndexModel Update(ModelDocument replacement) => this with
    {
        Working = Working.SetItem(replacement.Id, replacement),
    };

    public IndexModel Commit() => this with { Committed = Working };

    public IndexModel Reopen() => this with { Working = Committed };

    private static ImmutableDictionary<string, ModelDocument> CreateDocumentMap() =>
        ImmutableDictionary.Create<string, ModelDocument>(StringComparer.Ordinal);

}
