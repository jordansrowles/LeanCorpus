---
adr: ADR071
title: "Freeze the approved native surface before generation"
date: 2026-12-26
last-updated: 2026-12-27
status: Accepted
version-added: v5.0.0
summary: "An optional manifest selects exact bindings and checks the generated native contract."
areas: [interop, compatibility]
relates-to: [ADR070]
---

# ADR071. Freeze the approved native surface before generation

## Context

Discovery can project thousands of operations. Accepting every new managed
member would commit native callers to a surface chosen by the managed build.
A handwritten adapter can also change its target while retaining its C name.

## Decision

Keep discovery as the default. In frozen mode a single manifest selects
operations before marshalling. Resolve the managed target, including the
overload and closed declaring type. Reject missing or ambiguous bindings.
Keep the static calls and private runtime described in [ADR070](ADR070-native-abi.md).

The generator records dependencies while mapping parameters and results.
Selection includes the runtime, referenced types and custom release functions.
The frozen build regenerates the selected contract and checks exact equality.
Source annotations still describe implementation requirements. A conflict
with an approved entry fails the build.

Share a deterministic TSV codec between the analyser and the tool. The format
retains the existing name, identity and signature columns. Additional columns
identify the binding kind, actual target and dependencies. The header records
the format, prefix, ABI version and 64-bit cdecl convention. This works in the
analyser host without shipping an extra serialisation dependency.

Keep the ABI version independent of the wrapper version. Use one current
contract per wrapper. Select candidates into fresh files and review changes
before replacing the working contract. The engine projection remains a test
workload until LeanCorpus publishes a C API. It makes no public surface
commitment yet.

## Consequences

A change to the managed binding needs review even if the outward fingerprint
stays identical. Behavioural fingerprints remain separate and advisory.
A matching symbol table cannot prove lifetime rules or units. Exercise those
guarantees through clients and run an existing executable against compatible
extensions. See [Generating a C ABI](../../reference/native-abi.md).

## Changes

| Date | Type | Change | Reference |
| --- | --- | --- | --- |
| 2026-12-26 | Proposed | Select approved bindings before generation. | [Native ABI](../../reference/native-abi.md) |
| 2026-12-27 | Accepted | Decision accepted as built. | 5.0.0 |
