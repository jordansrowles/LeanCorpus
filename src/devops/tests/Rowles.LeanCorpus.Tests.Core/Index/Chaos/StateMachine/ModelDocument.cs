using System.Globalization;

namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine;

internal sealed record ModelDocument(string Id, string Category, int Price, string Body)
{
    private static readonly string[] Categories = ["alpha", "beta", "gamma"];

    public static ModelDocument Create(int number)
    {
        string category = Categories[number % Categories.Length];
        string bodyTerm = number % 2 == 0 ? "alpha" : "beta";
        return new ModelDocument(
            $"doc-{number.ToString(CultureInfo.InvariantCulture)}",
            category,
            (number * 17 + 3) % 101,
            $"{category} {bodyTerm} document");
    }

    public ModelDocument Replacement() => this with
    {
        Category = "updated",
        Price = (Price + 37) % 101,
        Body = "updated replacement document"
    };

    public LeanDocument ToLeanDocument()
    {
        var document = new LeanDocument();
        document.Add(new StringField("id", Id));
        document.Add(new StringField("category", Category));
        document.Add(new NumericField("price", Price));
        document.Add(new TextField("body", Body));
        return document;
    }
}
