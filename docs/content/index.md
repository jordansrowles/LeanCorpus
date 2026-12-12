---
_layout: landing
---

<section class="lc-hero" markdown="1">

<div class="lc-hero-text" markdown="1">

# LeanCorpus

LeanCorpus is a full-text search library for .NET. It runs inside your application, keeps its index in immutable segment files on local disk, and has no runtime dependencies. It targets `net10.0` and `net11.0` and supports Native AOT.

<div class="lc-install" data-install-tabs markdown="1">
<div class="lc-install-tabs" role="tablist" aria-label="Installation method" hidden></div>

<section class="lc-install-panel" id="install-cli" data-install-label=".NET CLI" markdown="1">

<h2 class="lc-install-label">.NET CLI</h2>

```bash
dotnet add package LeanCorpus --version 4.1.0
```

</section>

<section class="lc-install-panel" id="install-powershell" data-install-label="PowerShell" markdown="1">

<h2 class="lc-install-label">PowerShell</h2>

```powershell
NuGet\Install-Package LeanCorpus -Version 4.1.0
```

Visual Studio Package Manager Console.

</section>

<section class="lc-install-panel" id="install-paket" data-install-label="Paket" markdown="1">

<h2 class="lc-install-label">Paket</h2>

```bash
paket add LeanCorpus --version 4.1.0
```

</section>

<section class="lc-install-panel" id="install-package" data-install-label="PackageReference" markdown="1">

<h2 class="lc-install-label">PackageReference</h2>

```xml
<PackageReference Include="LeanCorpus" Version="4.1.0" />
```

Add to your project file.

</section>

</div>

<p class="lc-hero-actions">
<a class="lc-button lc-button-primary" href="getting-started/01-installation.md">Build your first search</a>
<a class="lc-button" href="api/index.md">API reference</a>
<a class="lc-button" href="https://github.com/jordansrowles/LeanCorpus">Source on GitHub</a>
</p>

</div>

<div class="lc-hero-code" markdown="1">

```csharp
using var dir = new MMapDirectory("./index");

using (var writer = new IndexWriter(dir, new IndexWriterConfig()))
{
    var doc = new LeanDocument();
    doc.Add(new StringField("id", "1"));
    doc.Add(new TextField("title", "The quick brown fox"));
    writer.AddDocument(doc);
    writer.Commit();
}

using var searcher = new IndexSearcher(dir);
var hits = searcher.Search(new TermQuery("title", "fox"), topN: 10);
```

</div>

</section>

## Why LeanCorpus

<div class="lc-feature-grid" markdown="1">

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="span-based-analysis"><img class="lc-feature-icon" src="assets/lucide/brackets.svg" alt="" aria-hidden="true"> Span-based analysis</h3></summary>

<div class="lc-card-body" markdown="1">

Ref-struct token pipeline designed to avoid per-token heap allocation during analysis.

<p class="lc-card-action"><a class="lc-button" href="analysis/index.md">Explore analysis</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="modern-scoring"><img class="lc-feature-icon" src="assets/lucide/chart-no-axes-combined.svg" alt="" aria-hidden="true"> Modern scoring</h3></summary>

<div class="lc-card-body" markdown="1">

BM25 (default), BM25+, BM25L, TF-IDF, Dirichlet, Jelinek-Mercer, and SIMD-accelerated cosine. Block-Max WAND for sublinear top-k.

<p class="lc-card-action"><a class="lc-button" href="searching/05-boosting-and-scoring.md">Explore scoring</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="vector-search-built-in"><img class="lc-feature-icon" src="assets/lucide/network.svg" alt="" aria-hidden="true"> Vector search built in</h3></summary>

<div class="lc-card-body" markdown="1">

Exact Float32 search for new vectors, with an opt-in Float32 vector graph for approximate candidate selection, exact search over historical decoded Int8 values, and read/search compatibility for historical BBQ. New Int8, BBQ and `.hnsw` writes are retired. Not a plugin.

<p class="lc-card-action"><a class="lc-button" href="searching/01-query-types.md">Explore search</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="native-aot"><img class="lc-feature-icon" src="assets/lucide/cpu.svg" alt="" aria-hidden="true"> Native AOT</h3></summary>

<div class="lc-card-body" markdown="1">

Trim-safe, publish-ready with `PublishAot`. Validated by a dedicated smoke-test suite.

<p class="lc-card-action"><a class="lc-button" href="reference/native-aot.md">Native AOT guide</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="linq-queries"><img class="lc-feature-icon" src="assets/lucide/list-filter.svg" alt="" aria-hidden="true"> LINQ queries</h3></summary>

<div class="lc-card-body" markdown="1">

`IQueryable<T>` provider translates expression trees to LeanCorpus queries.

<p class="lc-card-action"><a class="lc-button" href="searching/07-linq-queries.md">Explore queries</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="observability-built-in"><img class="lc-feature-icon" src="assets/lucide/activity.svg" alt="" aria-hidden="true"> Observability built in</h3></summary>

<div class="lc-card-body" markdown="1">

OpenTelemetry tracing and metrics, slow-query log, Aspire dashboard integration.

<p class="lc-card-action"><a class="lc-button" href="observability/01-metrics.md">Explore observability</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="performance-evidence"><img class="lc-feature-icon" src="assets/lucide/gauge.svg" alt="" aria-hidden="true"> Performance evidence</h3></summary>

<div class="lc-card-body" markdown="1">

No release-qualified benchmark results are published for this preview. See the [comparison and reproducibility guidance](performance.md).

<p class="lc-card-action"><a class="lc-button" href="performance.md">Review performance evidence</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="embedded-by-design"><img class="lc-feature-icon" src="assets/lucide/database.svg" alt="" aria-hidden="true"> Embedded by design</h3></summary>

<div class="lc-card-body" markdown="1">

Search inside your application, with local indexes and no separate search service to operate.

<p class="lc-card-action"><a class="lc-button" href="getting-started/01-installation.md">Explore embedded search</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="typed-document-mapping"><img class="lc-feature-icon" src="assets/lucide/binary.svg" alt="" aria-hidden="true"> Typed document mapping</h3></summary>

<div class="lc-card-body" markdown="1">

Source-generated mappings and schemas that reduce manual document plumbing.

<p class="lc-card-action"><a class="lc-button" href="getting-started/04-source-generated-mapping.md">Explore typed mappings</a></p>

</div>
</details>

</div>

## Start here

<div class="lc-feature-grid" markdown="1">

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="build-your-first-search"><img class="lc-feature-icon" src="assets/lucide/search.svg" alt="" aria-hidden="true"> Build your first search</h3></summary>

<div class="lc-card-body" markdown="1">

Create an index, add documents, and run a query in three short steps.

<p class="lc-card-action"><a class="lc-button" href="getting-started/01-installation.md">Get started</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="choose-a-package"><img class="lc-feature-icon" src="assets/lucide/package.svg" alt="" aria-hidden="true"> Choose a package</h3></summary>

<div class="lc-card-body" markdown="1">

Find the core library, standalone Rowles.Text, source generator and compression packages below.

<p class="lc-card-action"><a class="lc-button" href="#packages">Browse packages</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="learn-the-architecture"><img class="lc-feature-icon" src="assets/lucide/waypoints.svg" alt="" aria-hidden="true"> Learn the architecture</h3></summary>

<div class="lc-card-body" markdown="1">

Understand documents, analysis, segments, readers, queries and vectors.

<p class="lc-card-action"><a class="lc-button" href="concepts/index.md">Explore concepts</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="model-your-documents"><img class="lc-feature-icon" src="assets/lucide/layers.svg" alt="" aria-hidden="true"> Model your documents</h3></summary>

<div class="lc-card-body" markdown="1">

Field types, stored values, analysis choices and schemas.

<p class="lc-card-action"><a class="lc-button" href="concepts/documents-and-fields.md">Model your documents</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="configure-your-index"><img class="lc-feature-icon" src="assets/lucide/settings.svg" alt="" aria-hidden="true"> Configure your index</h3></summary>

<div class="lc-card-body" markdown="1">

Writer settings, application defaults and tuning guidance.

<p class="lc-card-action"><a class="lc-button" href="getting-started/03-configuration.md">Configure your index</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="prepare-for-production"><img class="lc-feature-icon" src="assets/lucide/workflow.svg" alt="" aria-hidden="true"> Prepare for production</h3></summary>

<div class="lc-card-body" markdown="1">

Deployment, telemetry, backups and recovery.

<p class="lc-card-action"><a class="lc-button" href="tips/04-production-deployment.md">Prepare for production</a></p>

</div>
</details>

</div>

## Feature tour

<div class="lc-feature-grid" markdown="1">

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="analysis"><img class="lc-feature-icon" src="assets/lucide/brackets.svg" alt="" aria-hidden="true"> Analysis</h3></summary>

<div class="lc-card-body" markdown="1">

Span-based analysis pipeline with tokenisers, 27 token filters, 3 character filters, stemmers for 10 languages (nine from Snowball 3.2.0), synonym graphs, Hunspell dictionary stemming, ICU, CJK tokenisation, pattern tokenisers and phonetic filters (Metaphone, Beider-Morse style).

<p class="lc-card-action"><a class="lc-button" href="analysis/index.md">Browse analysis docs</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="search"><img class="lc-feature-icon" src="assets/lucide/list-filter.svg" alt="" aria-hidden="true"> Search</h3></summary>

<div class="lc-card-body" markdown="1">

More than 50 query types, including term, boolean, phrase, fuzzy (Myers bit-parallel), regexp (FST automaton), span, intervals, block-join, geo, and vector.

<p class="lc-card-action"><a class="lc-button" href="searching/01-query-types.md">Browse search docs</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="scoring"><img class="lc-feature-icon" src="assets/lucide/chart-no-axes-combined.svg" alt="" aria-hidden="true"> Scoring</h3></summary>

<div class="lc-card-body" markdown="1">

BM25, BM25+, BM25L, TF-IDF (classic plus three variants), three language-model similarities, and SIMD cosine. Pluggable similarity API with expression-free function scoring.

<p class="lc-card-action"><a class="lc-button" href="searching/05-boosting-and-scoring.md">Browse scoring docs</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="concurrency"><img class="lc-feature-icon" src="assets/lucide/workflow.svg" alt="" aria-hidden="true"> Concurrency</h3></summary>

<div class="lc-card-body" markdown="1">

Multi-threaded indexing with per-thread DWPT pools. Near-real-time readers via `SearcherManager`. Background merges that never block commits. Lease-protected segment caches.

<p class="lc-card-action"><a class="lc-button" href="concurrency/01-searcher-manager.md">Browse concurrency docs</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="observability"><img class="lc-feature-icon" src="assets/lucide/activity.svg" alt="" aria-hidden="true"> Observability</h3></summary>

<div class="lc-card-body" markdown="1">

`DefaultMetricsCollector`, `MeterMetricsCollector` (System.Diagnostics.Metrics), OpenTelemetry tracing, structured slow-query log, Aspire dashboard integration.

<p class="lc-card-action"><a class="lc-button" href="observability/01-metrics.md">Browse observability docs</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="extensibility"><img class="lc-feature-icon" src="assets/lucide/binary.svg" alt="" aria-hidden="true"> Extensibility</h3></summary>

<div class="lc-card-body" markdown="1">

CodecKit for custom storage formats. Pluggable compression (LZ4, Snappy, Zstandard). Source-generated document schemas. Index codec migrator for format upgrades.

<p class="lc-card-action"><a class="lc-button" href="contributors/index.md">Browse contributor docs</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="indexing"><img class="lc-feature-icon" src="assets/lucide/layers.svg" alt="" aria-hidden="true"> Indexing</h3></summary>

<div class="lc-card-body" markdown="1">

Add documents and manage index writes, commits and background merges.

<p class="lc-card-action"><a class="lc-button" href="index-management/index.md">Explore indexing</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="storage"><img class="lc-feature-icon" src="assets/lucide/database.svg" alt="" aria-hidden="true"> Storage</h3></summary>

<div class="lc-card-body" markdown="1">

Understand segment files, storage formats and the lifetime of physical index files.

<p class="lc-card-action"><a class="lc-button" href="contributors/storage-formats.md">Explore storage</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="backup-and-recovery"><img class="lc-feature-icon" src="assets/lucide/database.svg" alt="" aria-hidden="true"> Backup and recovery</h3></summary>

<div class="lc-card-body" markdown="1">

Snapshots, backup and restore, validation and recovery guidance.

<p class="lc-card-action"><a class="lc-button" href="index-management/08-backup-and-restore.md">Explore backup and recovery</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="highlighting"><img class="lc-feature-icon" src="assets/lucide/search.svg" alt="" aria-hidden="true"> Highlighting</h3></summary>

<div class="lc-card-body" markdown="1">

Show matching passages in search results.

<p class="lc-card-action"><a class="lc-button" href="advanced/03-highlighting.md">Explore highlighting</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="geo-search"><img class="lc-feature-icon" src="assets/lucide/waypoints.svg" alt="" aria-hidden="true"> Geo search</h3></summary>

<div class="lc-card-body" markdown="1">

Search using locations and spatial queries.

<p class="lc-card-action"><a class="lc-button" href="advanced/10-geo-search.md">Explore geo search</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="query-syntax"><img class="lc-feature-icon" src="assets/lucide/brackets.svg" alt="" aria-hidden="true"> Query syntax</h3></summary>

<div class="lc-card-body" markdown="1">

Turn user-entered search expressions into queries.

<p class="lc-card-action"><a class="lc-button" href="searching/04-query-parser.md">Explore query syntax</a></p>

</div>
</details>

<details class="lc-feature-card" name="lc-feature-cards" markdown="1">
<summary class="lc-card-summary"><span class="lc-card-disclosure" aria-hidden="true"></span><h3 id="pagination-and-rescoring"><img class="lc-feature-icon" src="assets/lucide/list-filter.svg" alt="" aria-hidden="true"> Pagination and rescoring</h3></summary>

<div class="lc-card-body" markdown="1">

Page through results and refine their ranking.

<p class="lc-card-action"><a class="lc-button" href="searching/12-pagination-and-rescoring.md">Explore pagination and rescoring</a></p>

</div>
</details>

</div>

## See it in code

Configure an index, connect telemetry, or explore a query. Each example names
its prerequisites and links to the full guide.

<div class="lc-examples" data-example-showcase markdown="1">

<div class="lc-example-navigation" hidden>
<div class="lc-example-tabs" role="tablist" aria-label="Feature examples" aria-orientation="vertical"></div>
<label class="lc-example-mobile" for="lc-example-select">Choose an example
<select id="lc-example-select"></select>
</label>
</div>

<div class="lc-example-content" markdown="1">

<section class="lc-example-panel" id="example-configuration" data-example-label="Writer configuration" data-example-icon="sliders-horizontal" markdown="1">

<h3 id="example-configuration-heading">Writer configuration</h3>

Choose how an index buffers and analyses documents. These settings apply to this writer; keep the writer alive while adding documents.

```csharp
using Rowles.LeanCorpus.Analysis.Analysers;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Store;

var config = new IndexWriterConfig
{
    DefaultAnalyser = new StemmedAnalyser(),
    RamBufferSizeMB = 256,
    MaxBufferedDocs = 5_000,
    MaxQueuedDocs = 10_000,
    DurableCommits = true,
};

using var directory = new MMapDirectory("./configured-index");
using var writer = new IndexWriter(directory, config);
```

<p class="lc-example-guide"><a href="getting-started/03-configuration.md">Writer configuration guide</a></p>

</section>

<section class="lc-example-panel" id="example-defaults" data-example-label="Application defaults" data-example-icon="settings" markdown="1">

<h3 id="example-defaults-heading">Application defaults</h3>

Set shared defaults once at startup, before creating writers or searchers. A local configuration can override them; existing instances keep their captured values.

```csharp
using Rowles.LeanCorpus;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Searcher;

LeanCorpusDefaults.Configure(options =>
{
    options.IndexWriter.RamBufferSizeMB = 256;
    options.IndexWriter.MaxQueuedDocs = 10_000;
    options.IndexSearcher.QueryCache.Enabled = true;
});

var searcherConfig = new IndexSearcherConfig();
var writerConfig = new IndexWriterConfig
{
    RamBufferSizeMB = 128, // Override the application default.
};
```

<p class="lc-example-guide"><a href="getting-started/03-configuration.md#process-wide-defaults">Configuration and defaults</a></p>

</section>

<section class="lc-example-panel" id="example-telemetry" data-example-label="Telemetry" data-example-icon="activity" markdown="1">

<h3 id="example-telemetry-heading">Telemetry</h3>

Connect traces and metrics in a .NET host. Add OpenTelemetry.Extensions.Hosting and OpenTelemetry.Exporter.OpenTelemetryProtocol, and set OTEL_EXPORTER_OTLP_ENDPOINT for your collector. Pass these configurations to your writers and searchers.

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Rowles.LeanCorpus.Diagnostics;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Searcher;

var builder = Host.CreateApplicationBuilder();
builder.Services.AddOpenTelemetry()
    .WithTracing(t => t.AddSource("Rowles.LeanCorpus")
        .AddOtlpExporter())
    .WithMetrics(m => m.AddMeter("Rowles.LeanCorpus")
        .AddOtlpExporter());

using var metrics = new MeterMetricsCollector();
var writerConfig = new IndexWriterConfig { Metrics = metrics };
var searcherConfig = new IndexSearcherConfig { Metrics = metrics };

using var host = builder.Build();
await host.StartAsync();
// Run your index and search workload with these configurations.
await host.StopAsync();
```

<p class="lc-example-guide"><a href="observability/04-opentelemetry.md">OpenTelemetry setup</a></p>

</section>

<section class="lc-example-panel" id="example-typed-documents" data-example-label="Typed documents" data-example-icon="package" markdown="1">

<h3 id="example-typed-documents-heading">Typed documents</h3>

Add LeanCorpus.SourceGen and define a partial model. The generator creates ProductIndex, including the schema, document map and typed query helpers.

```csharp
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Mapping.Attributes;
using Rowles.LeanCorpus.Store;

using var directory = new MMapDirectory("./products");
using var writer = new IndexWriter(directory, new IndexWriterConfig
{
    Schema = ProductIndex.CreateSchema(),
});
writer.AddDocument(ProductIndex.ToDocument(new Product
{
    Id = "p-1", Title = "Local search", Price = 29.99,
}));
writer.Commit();

[LeanDocument]
public partial class Product
{
    [LeanString("id", Required = true)]
    public required string Id { get; init; }
    [LeanText("title")]
    public string? Title { get; init; }
    [LeanNumeric("price")]
    public double Price { get; init; }
}
```

<p class="lc-example-guide"><a href="getting-started/04-source-generated-mapping.md">Source-generated mappings</a></p>

</section>

<section class="lc-example-panel" id="example-linq" data-example-label="LINQ queries" data-example-icon="list-filter" markdown="1">

<h3 id="example-linq-heading">LINQ queries</h3>

Use the Product model and index from Typed documents. The generated query provider translates the predicate into a native query and materialises the selected values.

```csharp
using Rowles.LeanCorpus.Linq;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

using var directory = new MMapDirectory("./products");
using var searcher = new IndexSearcher(directory);

var titles = ProductIndex.AsQueryable(searcher)
    .Where(product => product.Price >= 20)
    .Select(product => product.Title)
    .Take(10)
    .ToList();

foreach (var title in titles)
    Console.WriteLine(title);
```

<p class="lc-example-guide"><a href="searching/07-linq-queries.md">LINQ query guide</a></p>

</section>

<section class="lc-example-panel" id="example-analysis" data-example-label="Text analysis" data-example-icon="brackets" markdown="1">

<h3 id="example-analysis-heading">Text analysis</h3>

Inspect the English stemming pipeline without opening an index. The same analysis API is also available independently in Rowles.Text.

```csharp
using Rowles.LeanCorpus.Analysis;
using Rowles.LeanCorpus.Analysis.Analysers;

var analyser = new StemmedAnalyser();
analyser.Analyse("Running a local search", new ConsoleTokenSink());

file sealed class ConsoleTokenSink : ISpanTokenSink
{
    public void Add(
        ReadOnlySpan<char> text,
        int startOffset,
        int endOffset,
        string type = Token.DefaultType,
        int positionIncrement = 1,
        byte[]? payload = null)
    {
        Console.WriteLine($"{startOffset}-{endOffset}: {text}");
    }
}
```

<p class="lc-example-guide"><a href="analysis/01-analysers.md">Text analysis guide</a></p>

</section>

<section class="lc-example-panel" id="example-text-queries" data-example-label="Phrase and fuzzy search" data-example-icon="search" markdown="1">

<h3 id="example-text-queries-heading">Phrase and fuzzy search</h3>

Search the index created by the hero example. Phrase queries match indexed positions; fuzzy queries tolerate a bounded number of edits in an indexed term.

```csharp
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

using var directory = new MMapDirectory("./index");
using var searcher = new IndexSearcher(directory);

var phrase = new PhraseQuery("title", "quick", "brown");
var fuzzy = new FuzzyQuery("title", "quik", maxEdits: 1);

var phraseHits = searcher.Search(phrase, topN: 10);
var fuzzyHits = searcher.Search(fuzzy, topN: 10);
Console.WriteLine($"Phrase: {phraseHits.TotalHits}; fuzzy: {fuzzyHits.TotalHits}");
```

<p class="lc-example-guide"><a href="searching/01-query-types.md">Query types</a></p>

</section>

<section class="lc-example-panel" id="example-vectors" data-example-label="Vector search" data-example-icon="network" markdown="1">

<h3 id="example-vectors-heading">Vector search</h3>

Store application-generated embeddings and search their nearest neighbours. This small example uses exact Float32 search; real embeddings must use the same model and dimensions for documents and queries.

```csharp
using Rowles.LeanCorpus.Document;
using Rowles.LeanCorpus.Document.Fields;
using Rowles.LeanCorpus.Index.Indexer;
using Rowles.LeanCorpus.Search.Queries;
using Rowles.LeanCorpus.Search.Searcher;
using Rowles.LeanCorpus.Store;

using var directory = new MMapDirectory("./vectors");
using (var writer = new IndexWriter(directory, new IndexWriterConfig()))
{
    var document = new LeanDocument();
    document.Add(new VectorField("embedding", new float[] { 0.1f, 0.2f, 0.3f, 0.4f }));
    writer.AddDocument(document);
    writer.Commit();
}

using var searcher = new IndexSearcher(directory);
var query = new VectorQuery("embedding", new float[] { 0.1f, 0.2f, 0.3f, 0.4f }, topK: 5);
var nearest = searcher.Search(query, topN: 5);
Console.WriteLine($"Neighbours: {nearest.TotalHits}");
```

<p class="lc-example-guide"><a href="advanced/05-vector-search.md">Vector search guide</a></p>

</section>

</div>

</div>

## Packages

Start with the engine, standalone text analysis or typed document mappings.
Hosting and server packages marked **Planned for 5.0** describe the forthcoming
LeanCorpus 5.0 package family. Package versions and compatibility requirements
vary; published packages show their NuGet versions.

<div class="lc-packages" markdown="1">

<details class="lc-package-group" name="lc-package-groups" open markdown="1">
<summary>Core libraries</summary>
<div class="lc-package-group-body lc-package-table" markdown="1">

| Package | Availability | Purpose |
|---|---|---|
| **[LeanCorpus](getting-started/01-installation.md)** | [![LeanCorpus NuGet version](https://img.shields.io/nuget/v/LeanCorpus?style=flat)](https://www.nuget.org/packages/LeanCorpus/) | Full-text and vector indexing and search. |
| **[Rowles.Text](analysis/08-rowles-text.md)** | [![Rowles.Text NuGet version](https://img.shields.io/nuget/v/Rowles.Text?style=flat)](https://www.nuget.org/packages/Rowles.Text/) | Standalone tokenisation, analysis and stemming. |
| **[LeanCorpus.SourceGen](getting-started/04-source-generated-mapping.md)** | [![LeanCorpus.SourceGen NuGet version](https://img.shields.io/nuget/v/LeanCorpus.SourceGen?style=flat)](https://www.nuget.org/packages/LeanCorpus.SourceGen/) | Source-generated document maps, schemas and typed query helpers. |
| **[LeanCorpus.Options](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/core/Rowles.LeanCorpus.Options/README.md)** | Planned for 5.0 | Configuration binding and validated per-index settings. |
| **[LeanCorpus.DI](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/core/Rowles.LeanCorpus.DI/README.md)** | Planned for 5.0 | Dependency injection, named indexes and managed index lifetimes. |

</div>
</details>

<details class="lc-package-group" name="lc-package-groups" markdown="1">
<summary>Optional stored-field compression</summary>

<div class="lc-package-group-body" markdown="1">

Core includes Deflate and Brotli. Add an optional codec when your stored-field workload needs it, and check its supported Core versions.

| Package | Availability | Purpose |
|---|---|---|
| **[LeanCorpus.Compression.LZ4](tips/compression/lz4.md)** | [![LeanCorpus.Compression.LZ4 NuGet version](https://img.shields.io/nuget/v/LeanCorpus.Compression.LZ4?style=flat)](https://www.nuget.org/packages/LeanCorpus.Compression.LZ4/) | Fast stored-field compression. |
| **[LeanCorpus.Compression.Snappy](tips/compression/snappy.md)** | [![LeanCorpus.Compression.Snappy NuGet version](https://img.shields.io/nuget/v/LeanCorpus.Compression.Snappy?style=flat)](https://www.nuget.org/packages/LeanCorpus.Compression.Snappy/) | Low-overhead stored-field compression. |
| **[LeanCorpus.Compression.Zstandard](tips/compression/zstandard.md)** | [![LeanCorpus.Compression.Zstandard NuGet version](https://img.shields.io/nuget/v/LeanCorpus.Compression.Zstandard?style=flat)](https://www.nuget.org/packages/LeanCorpus.Compression.Zstandard/) | Configurable stored-field compression. |

</div>

</details>

<details class="lc-package-group" name="lc-package-groups" markdown="1">
<summary>Optional language pack resources</summary>

<div class="lc-package-group-body" markdown="1">

Optional dictionary resources for specialised text analysis. Register each pack in the analysis library your application uses.

| Package | Availability | Purpose |
|---|---|---|
| **[LeanCorpus.Chinese](analysis/01-analysers.md#language-packs)** | [![LeanCorpus.Chinese NuGet version](https://img.shields.io/nuget/v/LeanCorpus.Chinese?style=flat)](https://www.nuget.org/packages/LeanCorpus.Chinese/) | Chinese (zh) word-segmentation data. |
| **[LeanCorpus.Japanese](analysis/01-analysers.md#language-packs)** | [![LeanCorpus.Japanese NuGet version](https://img.shields.io/nuget/v/LeanCorpus.Japanese?style=flat)](https://www.nuget.org/packages/LeanCorpus.Japanese/) | Japanese (ja) morphological-analysis data. |
| **[LeanCorpus.Korean](analysis/01-analysers.md#language-packs)** | [![LeanCorpus.Korean NuGet version](https://img.shields.io/nuget/v/LeanCorpus.Korean?style=flat)](https://www.nuget.org/packages/LeanCorpus.Korean/) | Korean (ko) morphological-analysis data. |
| **[LeanCorpus.SouthEastAsian](analysis/01-analysers.md#language-packs)** | [![LeanCorpus.SouthEastAsian NuGet version](https://img.shields.io/nuget/v/LeanCorpus.SouthEastAsian?style=flat)](https://www.nuget.org/packages/LeanCorpus.SouthEastAsian/) | Thai, Lao, Burmese and Khmer word-segmentation data. |

</div>

</details>

<details class="lc-package-group" name="lc-package-groups" markdown="1">
<summary>Server and integrations</summary>

<div class="lc-package-group-body" markdown="1">

The planned 5.0 server family provides components for applications and packages that compose the Community Server. Package links show the vnext implementation.

### Server components

Connect applications, embed administration or integrate with Orchard Core.

| Package | Availability | Purpose |
|---|---|---|
| **[LeanCorpus.Server.Client](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/server/Rowles.LeanCorpus.Server.Client/Rowles.LeanCorpus.Server.Client.csproj)** | Planned for 5.0 | Typed gRPC client with streaming scan and ingest. |
| **[LeanCorpus.Server.AdminUI](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/server/Rowles.LeanCorpus.Server.AdminUI/Rowles.LeanCorpus.Server.AdminUI.csproj)** | Planned for 5.0 | Blazor components for embedded index administration. |
| **[LeanCorpus.Server.AdminUI.DI](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/server/Rowles.LeanCorpus.Server.AdminUI.DI/Rowles.LeanCorpus.Server.AdminUI.DI.csproj)** | Planned for 5.0 | Connects AdminUI to indexes registered with LeanCorpus.DI. |
| **[LeanCorpus.OrchardCore.Search](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/server/Rowles.LeanCorpus.OrchardCore.Search/Rowles.LeanCorpus.OrchardCore.Search.csproj)** | Planned for 5.0 | Orchard Core search integration. |

### Server implementation

Hosting, services and infrastructure used to run the Community Server.

| Package | Availability | Purpose |
|---|---|---|
| **[LeanCorpus.Server.Local](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/server/Rowles.LeanCorpus.Server.Local/Rowles.LeanCorpus.Server.Local.csproj)** | Planned for 5.0 | Reference HTTP and gRPC server executable. |
| **[LeanCorpus.Server.Studio](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/server/Rowles.LeanCorpus.Server.Studio/Rowles.LeanCorpus.Server.Studio.csproj)** | Planned for 5.0 | Server management, sign-in, users and API keys. |
| **[LeanCorpus.Server.Security](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/server/Rowles.LeanCorpus.Server.Security/Rowles.LeanCorpus.Server.Security.csproj)** | Planned for 5.0 | Server authentication, roles, initial setup and audit logging. |
| **[LeanCorpus.Server.AspNetCore](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/server/Rowles.LeanCorpus.Server.AspNetCore/Rowles.LeanCorpus.Server.AspNetCore.csproj)** | Planned for 5.0 | Reusable HTTP endpoints and host integration. |
| **[LeanCorpus.Server.Grpc](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/server/Rowles.LeanCorpus.Server.Grpc/Rowles.LeanCorpus.Server.Grpc.csproj)** | Planned for 5.0 | gRPC search, indexing and streaming services. |
| **[LeanCorpus.Server.Core](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/server/Rowles.LeanCorpus.Server.Core/Rowles.LeanCorpus.Server.Core.csproj)** | Planned for 5.0 | Index registry, schemas, writes, search and inspection. |
| **[LeanCorpus.Server.Abstractions](https://github.com/jordansrowles/LeanCorpus/blob/2af0c3f86a08f129c64948fd8ca07a2ec48c3f47/src/server/Rowles.LeanCorpus.Server.Abstractions/Rowles.LeanCorpus.Server.Abstractions.csproj)** | Planned for 5.0 | Shared server contracts and interception interfaces. |

</div>

</details>

</div>


---

<div class="lc-project-badges" markdown="1">

[![Build](https://github.com/jordansrowles/LeanCorpus/actions/workflows/build.yml/badge.svg)](https://github.com/jordansrowles/LeanCorpus/actions/workflows/build.yml) [![LeanCorpus on NuGet](https://img.shields.io/nuget/v/LeanCorpus?label=LeanCorpus&logo=nuget&style=flat)](https://www.nuget.org/packages/LeanCorpus/) ![Downloads](https://img.shields.io/nuget/dt/LeanCorpus?logo=nuget) ![.NET](https://img.shields.io/badge/10%20%7C%2011-512BD4?logo=dotnet)

![Native AOT](https://img.shields.io/badge/Native%20AOT-compatible-8A2BE2) [![Documentation](https://img.shields.io/badge/docs-leancorpus.com-blue)](https://leancorpus.com) [![Changelog](https://img.shields.io/badge/changelog-releases-blue)](https://github.com/jordansrowles/LeanCorpus/tree/main/changelog)

**Branches**

![Live](https://img.shields.io/badge/Live-4.1.0-512BD4) ![Main](https://img.shields.io/badge/Main-4.2.0-512BD4) ![vNext](https://img.shields.io/badge/vNext-5.0.0-512BD4)

</div>


<section class="lc-coverage-section" aria-label="Coverage reports" markdown="1">

## Coverage

<div class="lc-coverage-table-wrap" markdown="1">

| Report | Lines | Branches |
|:---|:---:|:---:|
| **[Complete report](coverage/complete/index.html)** | [![Complete line coverage](coverage/badges/complete-lines-value.svg)](coverage/complete/index.html) | [![Complete branch coverage](coverage/badges/complete-branches-value.svg)](coverage/complete/index.html) |
| [Property based](coverage/techniques/PropertyBased/index.html) | [![PropertyBased line coverage](coverage/badges/PropertyBased-lines-value.svg)](coverage/techniques/PropertyBased/index.html) | [![PropertyBased branch coverage](coverage/badges/PropertyBased-branches-value.svg)](coverage/techniques/PropertyBased/index.html) |
| [State machine](coverage/techniques/StateMachine/index.html) | [![StateMachine line coverage](coverage/badges/StateMachine-lines-value.svg)](coverage/techniques/StateMachine/index.html) | [![StateMachine branch coverage](coverage/badges/StateMachine-branches-value.svg)](coverage/techniques/StateMachine/index.html) |
| [Metamorphic](coverage/techniques/Metamorphic/index.html) | [![Metamorphic line coverage](coverage/badges/Metamorphic-lines-value.svg)](coverage/techniques/Metamorphic/index.html) | [![Metamorphic branch coverage](coverage/badges/Metamorphic-branches-value.svg)](coverage/techniques/Metamorphic/index.html) |

</div>

<p class="lc-coverage-note">Complete covers Core and SourceGen. An asterisk marks preview evidence. Technique coverage overlaps and is not additive. <a href="reference/coverage.html">Scope, source revision and JSON data</a>.</p>

</section>
