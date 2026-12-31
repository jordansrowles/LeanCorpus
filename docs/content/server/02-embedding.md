# Embedding

LeanCorpus.Server.Core is transport-neutral. Keep one LocalServerCore lifetime per host and replace routing, authentication, authorisation, entitlement, acknowledgement, lifecycle, audit, consistency and inspection policies through ServerPortSet.

The reusable ASP.NET Core composition is:

~~~
builder.Services
    .AddLeanCorpusServerCore(options => options.DataRoot = dataRoot)
    .AddLeanCorpusServerAspNetCore();
builder.Services
    .AddLeanCorpusServerSecurity(dataRoot)
    .AddLeanCorpusStudio();
builder.Services.AddLeanCorpusServerGrpc();

app.UseLeanCorpusServerSecurity();
app.UseLeanCorpusStudio();
app.MapStaticAssets();
app.MapLeanCorpusServerEndpoints();
app.MapLeanCorpusServerGrpc();
app.MapLeanCorpusStudio();
~~~

AddLeanCorpusServerAspNetCore registers the Core service interfaces used by the REST adapter. MapLeanCorpusServerGrpc maps the gRPC services over those same interfaces. AddLeanCorpusServerSecurity adds the Server-owned users, API keys, roles and audit log and plugs them into the Core authentication and authorisation ports. AddLeanCorpusStudio registers Studio's Blazor components and the Admin UI; UseLeanCorpusStudio adds Studio's security headers and antiforgery, MapStaticAssets serves the Fluent UI, Admin UI and Studio assets, and MapLeanCorpusStudio maps the pages at /studio with interactive server rendering. Studio requires the Server-owned security. If the host project has no `.razor` files of its own, set `<RequiresAspNetWebAssets>true</RequiresAspNetWebAssets>` in its project file so that `_framework/blazor.web.js` is published, as Server.Local does. When running from build output outside Development, call `builder.WebHost.UseStaticWebAssets()` so that package assets resolve; a published host needs nothing extra. AddLeanCorpusServerGrpc calls AddGrpc and gives the LeanCorpus services their [failure handling](11-errors.md); your own gRPC services keep theirs. A REST request that no endpoint accepts, such as one whose body cannot be bound, gets an empty answer from ASP.NET Core by default. To answer it with a problem document as the reference host does, set `RouteHandlerOptions.ThrowOnBadRequest` to true and call `app.UseLeanCorpusServerFailures()` before the rest of the pipeline. It calls `UseExceptionHandler` for the whole application and changes no answer outside `/v1`.

Without AddLeanCorpusServerSecurity, Core keeps its anonymous default so that a host can supply its own identity through ServerPortSet. To put index management inside an existing application instead of hosting Studio, use the Admin UI package described on the [Studio](06-studio.md) page.

AddLeanCorpusServerCore configures ServerCoreOptions through IOptions and validates it when the host starts, so invalid options stop the host before any storage opens. The core opens asynchronously when the host starts and closes when it stops; resolve LocalServerCore or the service interfaces only after start. Every index opens through the shared ILeanCorpusIndexFactory from LeanCorpus.DI. To take engine settings from configuration, add `AddLeanCorpusOptions(configuration.GetSection("LeanCorpus"))`: LeanCorpus:Defaults then applies to every index the server opens, or set ServerCoreOptions.EngineProfile in code. The server's own schema, analysers, sequence tracking and refresh interval always apply. See [Index handles, dependency injection and options](../getting-started/06-hosting.md).

## Language packs

LeanCorpus.Server.Local registers every language pack. Your own host carries only the ones you add. Install the pack, such as `LeanCorpus.Japanese`, and register it:

~~~
builder.Services.AddLeanCorpusLexicon(JapaneseLexiconPack.LanguageCode, JapaneseLexiconPack.Open, JapaneseLexiconPack.Identity);
~~~

The dictionary is inside the package, so there is no file to deploy. Without the pack, a schema that names `zh`, `ja`, `th`, `lo`, `my` or `km` is refused. If an existing index already uses one, the host stops at start-up and names the missing language, so add the pack before you move such an index to another host. `ko` works without its pack, but splits Korean into pairs of characters instead of words.

## Your own analysers

A schema can build a chain from the Server's own parts. For an analyser written in code, register it before the host starts, and give it a version of its own:

~~~
AnalyserFactory.Register("products", "myapp/products/1", () => new Analyser(
    new Tokeniser(), new LowercaseFilter(), new TextFoldingFilter(TextFolding.General)));
~~~

Schemas can then name `products`, and the capabilities list it. A chain with the same name in an index's schema wins for that index. When the output changes, change the version too: the Server then refuses to write to an index with the old terms, instead of mixing them. A host that has an index with `products`, but does not register it, stops at start-up and names the index and the analyser. See [Registering your own analyser](../analysis/01-analysers.md#registering-your-own-analyser).

## Ownership

The host owns the Core instance and its physical index handles. Do not pass IndexWriter, SearcherManager, directory or merge objects through the embedding boundary.
