using System.Globalization;
using Rowles.LeanCorpus.Linq;
using Rowles.LeanCorpus.Mapping;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine;

internal sealed class ModelDocumentMap : LeanDocumentMap<ModelDocument>
{
    private static readonly LeanField<ModelDocument, string> s_id = new("id", FieldType.String, true, true, true);
    private static readonly LeanField<ModelDocument, string> s_category = new("category", FieldType.String, true, true, true);
    private static readonly LeanField<ModelDocument, int> s_price = new("price", FieldType.Numeric, true, true, true);
    private static readonly LeanField<ModelDocument, string> s_body = new("body", FieldType.Text, true, true, true);

    public override string DocumentName => nameof(ModelDocument);

    public override bool StrictSchema => false;

    public override IReadOnlyList<LeanFieldBinding<ModelDocument>> Fields { get; } =
    [
        new("id", FieldType.String, true, true, true),
        new("category", FieldType.String, true, true, true),
        new("price", FieldType.Numeric, true, true, true),
        new("body", FieldType.Text, true, true, true),
    ];

    public static LeanQueryable<ModelDocument> Open(IndexSearcher searcher)
        => new ModelDocumentMap().AsQueryable(searcher, static property => property switch
        {
            nameof(ModelDocument.Id) => s_id,
            nameof(ModelDocument.Category) => s_category,
            nameof(ModelDocument.Price) => s_price,
            nameof(ModelDocument.Body) => s_body,
            _ => null,
        });

    public override LeanDocument ToDocument(ModelDocument value) => value.ToLeanDocument();

    public override ModelDocument FromStoredDocument(StoredDocument document) => new(
        document.GetFirst("id")!,
        document.GetFirst("category")!,
        int.Parse(document.GetFirst("price")!, CultureInfo.InvariantCulture),
        document.GetFirst("body")!);

    public override IndexSchema CreateSchema(bool strict) => new() { StrictMode = strict };
}
