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

[Choose another test](index.md)
