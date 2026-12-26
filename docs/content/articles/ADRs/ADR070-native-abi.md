---
adr: ADR070
title: "Compile native ABI support into each wrapper"
date: 2026-12-25
status: Accepted
version-added: v4.4.0
summary: "A source package keeps the exports, marshalling helpers and handle table private to each Native AOT library."
areas: [interop, compatibility]
relates-to: []
---

# ADR070. Compile native ABI support into each wrapper

## Context

A wrapper selects public managed members and exports C functions. Its implementation
needs access to internal types, exception mappings and lifetime rules. Multiple
independently published wrappers may run in the same process.

## Decision

Ship the runtime and attributes as C# source in a direct, private package reference.
The same package includes the generator as a Roslyn analyser. The offline tool reads
the managed build before trimming and native compilation.

The first priority is keeping generated exports and support internal. A referenced
assembly would need public hooks or access grants to arbitrary wrapper assemblies.
Source inclusion lets the generator implement the partial hooks in the user's assembly.

Native AOT can follow the generated calls directly. No runtime scanning or registration
is needed. A referenced assembly could also be compiled ahead of time, provided the
same calls were statically visible. Reflection for behaviour review stays in the tool.

Each wrapper compiles its own version of the support and its own handle table. Libraries
can upgrade independently. Use a distinct C prefix per library. Handle numbers can
coincide, so callers must always use the originating library.

## Consequences

Consumers compile unsafe source and pay for a copy of the support. Use one package
version per wrapper. The package exposes no managed runtime assembly. Keep the ABI at
0.x and accept a lock file for each wrapper. Unsupported shapes need explicit adapters.

The outer export must stay free of stack buffers and call a non-inlined body. This
avoids the first-call crash described in [dotnet/runtime issue 136201](https://github.com/dotnet/runtime/issues/136201).
Keep the 64-bit build and header guards. Linux uses the NODELETE linker flag because
unloading a running runtime can terminate the host. Other platforms need their own
publish and host checks before support can be claimed.

See [Generating a C ABI](../../reference/native-abi.md).

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-25 | Accepted | Compile runtime support and attributes into each native wrapper. | [3313e4dab](https://github.com/jordansrowles/LeanCorpus/commit/3313e4dab) |
