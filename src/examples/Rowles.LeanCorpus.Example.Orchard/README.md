# Orchard Core site search

This local example uses Orchard Core 3.0.1, SQLite and the embedded LeanCorpus provider from the same checkout. Orchard owns the content. LeanCorpus indexes published articles and supplies the results on Orchard's search page. The host selects individual Orchard modules because the full CMS targets include Lucene.

## Run the site

From the repository root with the .NET 11 SDK and the managed DevOps host installed, run

```bash
sample=Rowles.LeanCorpus.Example.Orchard
./devops build --project "src/examples/$sample/$sample.csproj" --framework net11.0
cd "src/examples/$sample"
dotnet "../../../artifacts/bin/$sample/release/$sample.dll" --urls http://127.0.0.1:51339
```

1. Visit [setup](http://127.0.0.1:51339/) and select **Orchard Search**. Use SQLite and supply your own administrator details. After setup go directly to [admin](http://127.0.0.1:51339/Admin). The recipe does not create a home page.
2. Under **Content**, create and publish an Article titled *Coastal walks* with *wintertide* in its body. Under **Search**, check that **Indexes** lists **Articles** with provider **LeanCorpus**.
3. Open [search](http://127.0.0.1:51339/search) in a private window and search for *wintertide*. Follow the result. The default page selects Articles and Orchard generates the form action `/search/Articles`. Visitors need no index name.
4. Edit and republish the article. Check that a replacement word finds it and the old word no longer does. Unpublish it and check again. Allow time for Orchard to process indexing tasks.

Keep the host on loopback. The recipe grants anonymous visitors access to published content and search. Use one process per tenant directory. Restart from the same directory to reuse the local database and index in `App_Data`.

## Repeatable browser check

With Node.js 22 and the repository's Playwright Chromium installed, run the following from this example directory on Linux. The check uses the Playwright package bundled with the restored Microsoft.Playwright NuGet package. Alternatively install playwright-core and its matching Chromium in a separate tools directory and set NODE_PATH to that directory's node_modules.

```bash
tools=$(mktemp -d)
ln -s "$HOME/.nuget/packages/microsoft.playwright/1.63.0/.playwright/package" "$tools/playwright-core"
NODE_PATH="$tools" node verify.cjs
```

The check creates an isolated tenant on a random loopback port and uses separate admin and anonymous browser sessions. It checks the runtime dependency list and output tree for Lucene, publishes two articles, excludes a draft, opens a result, edits, unpublishes and deletes an article, restarts the process and rebuilds the index. Set `ORCHARD_EVIDENCE` to save a screenshot and runtime library list. The temporary tenant is removed on exit.

This exercises a project reference.

## Packed consumer check

`packed-consumer.ps1` repeats the browser check against the local packages instead of the project reference. Run `./devops pack` first. Then, with PowerShell 7 and NODE_PATH set as above, run from the repository root

```bash
pwsh src/examples/Rowles.LeanCorpus.Example.Orchard/packed-consumer.ps1 \
  -Packages artifacts/package/release -Output "$(mktemp -d)/consumer" -Framework net10.0
```

Choose an output directory outside the repository that does not exist yet. The script reads the module package's nuspec and requires the exact Core pin, the Orchard 3.0.1 dependencies, the XML documentation and symbol packages for both frameworks. It writes a nuget.config that clears inherited sources, takes the module and Core packages only from a local feed and everything else from nuget.org, and restores into a private package cache. It then checks that the restored package hashes match the local archives. It rejects Lucene in the resolved dependencies, then publishes the site and runs `verify.cjs` against the published output.
