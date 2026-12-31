# Target-specific tests

## Native AOT

```bash
./devops aot --framework net10.0
```

Exercise the published native executable on the target OS and architecture. Check that publication and execution both succeeded. Record the runtime identifier with the result. Repeat for net11.0 when both frameworks are affected. A managed test pass alone cannot detect missing native code after trimming.

## Browser tests

```bash
./devops docs build --skip-benchmarks --skip-coverage --skip-statistics
./devops docs test --framework net10.0
```

Install Chromium using the generated Playwright script for the relevant suite. Follow the [browser setup instructions](../devops-entry-point.md#test-suites) for prerequisites and paths. Check navigation, keyboard access and narrow viewports on the rendered site. For Orchard, use `./devops test server-orchard-functional --framework net10.0`. Browser suites require explicit selection outside the normal `test all` run.

Run `./devops test browser --framework net10.0` to exercise [browser WebAssembly](../../getting-started/browser-wasm.md). The Playwright host exchanges index fixtures with the published app. A truncated integer must leave the CodecKit reader unchanged. Closing one compound reader must keep the others usable.

## Generators and analysers

```bash
./devops test sourcegen --framework net10.0
./devops test analysers --framework net10.0
```

For generated mappings, compile a small consumer and verify which members it reads and writes. For a Roslyn diagnostic, pair a source example that triggers the diagnostic with a nearby valid example. Check the diagnostic ID and location.

Text analysis has its own suite. Run `./devops test text --area Filters` for a filter and exercise the source-included path with `./devops test core --area TextIntegration`.

## Server tests

```bash
./devops test server-integration --framework net11.0
```

Choose `server-abstractions` for shared contracts, `server-core` for runtime behaviour and `server-integration` for the hosted boundary. For an HTTP error, check the status, structured body and resulting state. A failed create should leave the name available for retry.

Use `server-orchard` for the integration library and the [browser suite](#browser-tests) for the user journey. See [the DevOps project map](../devops-projects.md) for the wider inventory.

## Hosting tests

```bash
./devops test hosting --framework net11.0
```

Use the hosting suite for dependency injection registration and options binding. Build a service provider from in-memory configuration and check the resolved options for each named index. For example, set a writer default and override it for one index. Check that the override applies only to that index and that a new `IndexWriterConfig` keeps its process-wide default.

For an invalid setting, assert that the error names its configuration path, such as `LeanCorpus:Indices:bad`. A valid index in the same configuration should still resolve. Use a temporary root for tests that open an index, and check that a lookup never creates one.

## Studio tests

```bash
./devops build --project src/server/devops/Rowles.LeanCorpus.Server.Studio.FunctionalTests/Rowles.LeanCorpus.Server.Studio.FunctionalTests.csproj --framework net11.0
pwsh artifacts/bin/Rowles.LeanCorpus.Server.Studio.FunctionalTests/release_net11.0/playwright.ps1 install --with-deps chromium firefox
./devops test server-studio-functional --framework net11.0
```

The suite starts a local Studio host from the same commit and drives it in a browser. Most tests use Chromium. The content security policy check also runs in Firefox, so install both. On Windows, omit `--with-deps`.

Sign in as each role in a separate browser context and check which actions it is offered. After a role change in one session, check that the next action in the other session is denied. For untrusted document text, assert that it appears as text and that no script runs. Check phone widths for horizontal scrolling.

`server-studio-functional` requires a browser, so `test all` does not select it.

[Choose another test](index.md)
