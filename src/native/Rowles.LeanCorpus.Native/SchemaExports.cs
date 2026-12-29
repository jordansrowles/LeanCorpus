using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.NativeABI.Attributes;

namespace Rowles.LeanCorpus.Native;

internal static class SchemaExports
{
    /// <summary>Adds a field to a schema, or replaces it. A field can be sorted or faceted only when its usage says so before documents are added.</summary>
    [NativeExport("lc_index_schema_add_field")]
    public static void AddField(IndexSchema schema, string name, FieldType type, bool stored, bool indexed, FieldUsage usage) =>
        schema.Add(new FieldMapping(name, type) { IsStored = stored, IsIndexed = indexed, Usage = usage });
}
