# Embedding

Rowles.LeanCorpus.Server.Core is transport-neutral. Keep one LocalServerCore lifetime per host and replace routing, authentication, authorisation, entitlement, acknowledgement, lifecycle, audit, consistency and inspection policies through ServerPortSet.

The reusable ASP.NET Core composition is:

~~~
builder.Services
    .AddLeanCorpusServerCore(options => options.DataRoot = dataRoot)
    .AddLeanCorpusServerAspNetCore();
builder.Services
    .AddLeanCorpusServerSecurity(dataRoot)
    .AddLeanCorpusStudio();
builder.Services.AddGrpc();

app.UseLeanCorpusServerSecurity();
app.MapLeanCorpusServerEndpoints();
app.MapLeanCorpusServerGrpc();
app.MapLeanCorpusStudio();
~~~

AddLeanCorpusServerAspNetCore registers the Core service interfaces used by the REST adapter. MapLeanCorpusServerGrpc maps the gRPC services over those same interfaces. AddLeanCorpusServerSecurity adds the Server-owned users, API keys, roles and audit log and plugs them into the Core authentication and authorisation ports. AddLeanCorpusStudio and MapLeanCorpusStudio expose Studio at /studio and require the Server-owned security.

Without AddLeanCorpusServerSecurity, Core keeps its anonymous default so that a host can supply its own identity through ServerPortSet. To put index management inside an existing application instead of hosting Studio, use the Admin UI package described on the [Studio](06-studio.md) page.

The host owns the Core instance and its physical index handles. Do not pass IndexWriter, SearcherManager, directory or merge objects through the embedding boundary.
