using System.Security.Cryptography;
using System.Text;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;

namespace Rowles.LeanCorpus.Server.Core.Runtime;

/// <summary>Calculates a stable hash for immutable schema and topology settings.</summary>
internal static class SchemaHash
{
    internal static string Compute(IndexSchema schema, IndexTopologySettings topology)
    {
        StringBuilder text = new();
        foreach (IndexFieldDefinition field in schema.Fields.OrderBy(field => field.Name, StringComparer.Ordinal))
        {
            text.Append(field.Name).Append('\0').Append(field.Type).Append('\0').Append(field.Indexed).Append('\0').Append(field.Stored).Append('\0').Append(field.MultiValued).Append('\0').Append(field.Analyser).Append('\0').Append(field.VectorDimensions);
            // Optional flags are appended only when set, so the hash of a schema that does not use them is unchanged.
            if (field.TermVectors)
                text.Append("\0tv");
            if (field.DateFormat is not null)
                text.Append("\0df=").Append(field.DateFormat);
            if (field.DateResolution != DateResolution.Milliseconds)
                text.Append("\0dr=").Append(field.DateResolution);
            if (field.Normaliser is not null)
                text.Append("\0nm=").Append(field.Normaliser);
            if (field.DocValues is { } docValues)
                text.Append("\0dv=").Append(docValues);
            if (field.Similarity is not null)
                text.Append("\0sm=").Append(field.Similarity);
            text.Append('\n');
        }

        foreach ((string name, AnalysisDefinition analysis) in schema.Analysis.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            text.Append(name).Append('\0').Append(analysis.Tokeniser).Append('\0').Append(string.Join('\0', analysis.CharacterFilters)).Append('\0').Append(string.Join('\0', analysis.TokenFilters)).Append('\n');

        text.Append(topology.ShardCount).Append('\0').Append(topology.ReplicaCount);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
    }
}
