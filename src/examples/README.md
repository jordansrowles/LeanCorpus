# LeanCorpus examples

The [Orchard Core example](Rowles.LeanCorpus.Example.Orchard/README.md) uses LeanCorpus for default site search and includes a Chromium lifecycle check.

The [line index example](Rowles.NativeABI.Example.LineIndex/README.md) gives a .NET library a C API and uses it from a C program.

The repository includes a [Blazor WebAssembly catalogue](e2e/Rowles.LeanCorpus.Example.BlazorWasm/README.md) and the Linux kernel code-search
workload. The latter indexes Linux kernel source line by line and records search and
indexing measurements. Start with its bounded smoke flow in the
[workload README](e2e/Rowles.LeanCorpus.Example.LinuxKernelCodeSearch/README.md).

The smoke flow requires a local Linux kernel checkout, a dedicated index path
and sufficient disk space. Build it with the repository's examples filter:

```bash
dotnet build src/solutions/examples.slnf --configuration Release
```

Telemetry and text-analysis usage are documented in their respective guides;
their former demonstration applications are retired.
