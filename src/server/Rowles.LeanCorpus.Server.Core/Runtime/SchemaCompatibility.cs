using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

namespace Rowles.LeanCorpus.Server.Core.Runtime;

/// <summary>
/// Classifies the differences between an index's schema and a proposed schema. A change is compatible when existing
/// documents stay correct without a reindex: a new field (existing documents do not have it), a new or unused analysis
/// chain, or a different similarity (applied when searching, not when indexing).
/// </summary>
internal static class SchemaCompatibility
{
    internal static IReadOnlyList<SchemaChange> Compare(IndexSchema current, IndexSchema proposed)
    {
        List<SchemaChange> changes = [];
        Dictionary<string, IndexFieldDefinition> before = current.Fields.ToDictionary(field => field.Name, StringComparer.Ordinal);
        Dictionary<string, IndexFieldDefinition> after = proposed.Fields.ToDictionary(field => field.Name, StringComparer.Ordinal);

        foreach (string name in before.Keys.Union(after.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            bool existed = before.TryGetValue(name, out IndexFieldDefinition? old);
            bool exists = after.TryGetValue(name, out IndexFieldDefinition? updated);
            if (!existed)
                changes.Add(new SchemaChange(SchemaChangeKind.FieldAdded, name, false, $"Adds {updated!.Type} field '{name}'."));
            else if (!exists)
                changes.Add(new SchemaChange(SchemaChangeKind.FieldRemoved, name, true, $"Removes field '{name}', whose values remain in existing documents."));
            else if (old != updated)
                changes.Add(DescribeFieldChange(old!, updated!));
        }

        HashSet<string> chainsInUse = current.Fields
            .SelectMany(field => new[] { field.Analyser, field.Normaliser })
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        foreach (string name in current.Analysis.Keys.Union(proposed.Analysis.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            bool existed = current.Analysis.TryGetValue(name, out AnalysisDefinition? old);
            bool exists = proposed.Analysis.TryGetValue(name, out AnalysisDefinition? updated);
            bool inUse = chainsInUse.Contains(name);
            if (!existed)
                changes.Add(new SchemaChange(SchemaChangeKind.AnalysisAdded, name, false, $"Adds analysis chain '{name}'."));
            else if (!exists)
                changes.Add(new SchemaChange(SchemaChangeKind.AnalysisRemoved, name, inUse, $"Removes analysis chain '{name}'."));
            else if (!SameChain(old!, updated!))
                changes.Add(new SchemaChange(SchemaChangeKind.AnalysisChanged, name, inUse,
                    inUse ? $"Changes analysis chain '{name}', which existing documents were indexed with." : $"Changes unused analysis chain '{name}'."));
        }

        return changes;
    }

    internal static bool IsCompatible(IReadOnlyList<SchemaChange> changes) => changes.All(change => !change.RequiresReindex);

    private static SchemaChange DescribeFieldChange(IndexFieldDefinition old, IndexFieldDefinition updated)
    {
        List<string> properties = [];
        void Compare<T>(string property, T before, T after)
        {
            if (!EqualityComparer<T>.Default.Equals(before, after))
                properties.Add($"{property} from '{before?.ToString() ?? "default"}' to '{after?.ToString() ?? "default"}'");
        }

        Compare(nameof(old.Type), old.Type, updated.Type);
        Compare(nameof(old.Indexed), old.Indexed, updated.Indexed);
        Compare(nameof(old.Stored), old.Stored, updated.Stored);
        Compare(nameof(old.MultiValued), old.MultiValued, updated.MultiValued);
        Compare(nameof(old.Analyser), old.Analyser, updated.Analyser);
        Compare(nameof(old.VectorDimensions), old.VectorDimensions, updated.VectorDimensions);
        Compare(nameof(old.TermVectors), old.TermVectors, updated.TermVectors);
        Compare(nameof(old.DateFormat), old.DateFormat, updated.DateFormat);
        Compare(nameof(old.DateResolution), old.DateResolution, updated.DateResolution);
        Compare(nameof(old.Normaliser), old.Normaliser, updated.Normaliser);
        Compare(nameof(old.DocValues), old.DocValues, updated.DocValues);
        Compare(nameof(old.Similarity), old.Similarity, updated.Similarity);

        // Similarity is applied when searching, so it is the one field property that changes in place.
        bool requiresReindex = old with { Similarity = updated.Similarity } != updated;
        return new SchemaChange(SchemaChangeKind.FieldChanged, old.Name, requiresReindex, $"Changes field '{old.Name}': {string.Join("; ", properties)}.");
    }

    private static bool SameChain(AnalysisDefinition left, AnalysisDefinition right) =>
        string.Equals(left.Tokeniser, right.Tokeniser, StringComparison.Ordinal)
        && left.CharacterFilters.SequenceEqual(right.CharacterFilters, StringComparer.Ordinal)
        && left.TokenFilters.SequenceEqual(right.TokenFilters, StringComparer.Ordinal);
}
