# LeanCorpus.DI

Microsoft dependency injection for [LeanCorpus](https://leancorpus.com).

```csharp
services.AddLeanCorpus(indexes =>
{
    indexes.Add("products", definition =>
    {
        definition.Path = "data/products";
        definition.Creation = LeanCorpusIndexCreation.OpenOrCreate;
        definition.ConfigureWriter(config => config.RamBufferSizeMB = 128);
    });
    indexes.Add("audit", definition =>
    {
        definition.Path = "data/audit";
        definition.Mode = LeanCorpusIndexOpenMode.ReadOnly;
    });
});

LeanCorpusIndexReference products = await provider.GetRequiredService<ILeanCorpusIndexProvider>().AcquireAsync("products");
using (LeanCorpusIndexOperation operation = products.EnterOperation())
{
    operation.Writer.AddDocument(document);
    operation.Commit(refresh: true);
}

using SearcherLease lease = products.AcquireSearcher();
TopDocs hits = lease.Searcher.Search(query, 10);
```

- One open index per directory per service provider. Every caller shares it.
- Looking an index up never creates one unless its definition says so.
- Indexes defined while the application runs open and close through `ILeanCorpusIndexFactory`.
- Disposing the service provider closes every index after its operations and searcher leases are released.

## Language packs

```csharp
services.AddLeanCorpusLexicon(JapaneseLexiconPack.LanguageCode, JapaneseLexiconPack.Open, JapaneseLexiconPack.Identity);
```

The dictionary comes with the language pack, such as `LeanCorpus.Japanese`, and loads when the language is first used.
