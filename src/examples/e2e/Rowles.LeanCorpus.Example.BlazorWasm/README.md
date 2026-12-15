# Browser catalogue

A dedicated Web Worker starts a second .NET runtime, indexes three titles and answers searches locally. The page sends one word at a time and displays the matching titles. Reloading discards the worker and its index.

Build the example with DevOps.

```bash
./devops build --project src/examples/e2e/Rowles.LeanCorpus.Example.BlazorWasm/Rowles.LeanCorpus.Example.BlazorWasm.csproj --framework net10.0
```

Run the Blazor development server for interactive use.

```bash
dotnet run --project src/examples/e2e/Rowles.LeanCorpus.Example.BlazorWasm --framework net10.0 --configuration Release --no-launch-profile
```

Use `net11.0` for the other supported framework. Interpreted publishing can disable native relinking with `-p:WasmBuildNative=false`; WASM AOT requires the matching `wasm-tools` workload. See the canonical [browser guide](../../../../docs/content/getting-started/browser-wasm.md) for capabilities, lifetimes and deployment limits.

The initial search for `browser` returns two titles. Search for `desktop` to get one. The worker owns all file handles and returns only the matching titles. Its runtime consumes additional memory, so measure against your target devices.
