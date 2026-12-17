# LeanCorpus.Options

Microsoft configuration and options binding for [LeanCorpus](https://leancorpus.com) index settings.

```json
{
  "LeanCorpus": {
    "Defaults": {
      "Writer": { "RamBufferSizeMB": 128 },
      "SearcherManager": { "RefreshInterval": "00:00:02" }
    },
    "Indices": {
      "products": { "Path": "data/products", "Writer": { "IndexingConcurrency": 4 } },
      "audit": { "Path": "data/audit", "OpenMode": "ReadOnly", "Searcher": { "EnableQueryCache": false } }
    }
  }
}
```

```csharp
services.AddLeanCorpusOptions(configuration.GetSection("LeanCorpus"));

ILeanCorpusIndexOptionsCatalogue catalogue = provider.GetRequiredService<ILeanCorpusIndexOptionsCatalogue>();
foreach (string name in catalogue.IndexNames)
{
    LeanCorpusIndexOptions settings = catalogue.Get(name);
    await using LeanCorpusIndexHandle index = LeanCorpusIndexHandle.Open(settings.Path!, settings.CreateOpenOptions());
}
```

- Each index gets the defaults with its own settings applied. Neither changes process-wide `LeanCorpusDefaults`.
- The engine validates every setting. Unknown keys, unknown index names and out-of-range values fail with the configuration path.
- Only plain values bind. Analysers, policies and codecs come from the code-owned baseline profile passed to `CreateProfile` or `CreateOpenOptions`.
- Binding uses the configuration source generator, so it works with Native AOT.
- A reload changes the settings of indexes opened afterwards, never of an index that is already open.
