# Detecting behaviour changes behind a stable C signature

25 December 2026. Linux x64, SDK 11.0.100, net10.0 Release. Spike checkout
`4.3/native-abi-spike` at local checkpoint `d1f6f18c0` plus the uncommitted contract
and review experiments. No engine edits, package changes to the product or benchmarks.

**The original unit change is now visible.** I published a second Zoo library with
`portions * 60000` in place of `portions * 60`. The C header and structural lock
were byte-for-byte identical. Through ctypes, three portions returned 180 from the
original and 180,000 from the changed library. The review produced exactly one warning.

```text
warning ABI review: changed Zoo:Zoo.Feeding::Int32 Duration(Int32) affects zoo_feed_duration
```

## What to use

1. Keep the generator's structural and declared contract checks as build errors.
2. Run [AbiTool review](04-native/AbiTool/SemanticLock.cs) on the managed wrapper
   and its chosen dependencies before shipping. Review implementation changes as warnings.
3. For important promises, [exercise the generated entry points](06-general/Semantics/Program.cs)
   and fail on an unexpected result, status or side effect. Add an example when reviewing a
   previously uncovered case. Keep the previous semantic lock until that review is complete.

The separate tool can read implementation IL from a referenced DLL. A generator
working from the public symbols alone cannot see that body. The tool starts at
`UnmanagedCallersOnly` entry points, follows method references, constructors, type
initialisers and state machine `MoveNext` methods inside the named assemblies, and
records each method once with the exports that reach it. Cycles terminate by tracking
visited method and export pairs. Generic definitions share a body. The caller retains
its concrete operands.

[Zoo's baseline](06-general/semantic.lock) is a sorted TSV of method identity,
SHA-256 digest and affected exports. The digest covers IL instructions, operands,
locals and exception regions. Metadata tokens for methods, types, fields and strings
are resolved before hashing, avoiding noise from table renumbering. The review writes
a separate candidate. Review warnings alone leave the exit code successful.

## Closing the two observed gaps

[IntegerExpression](04-native/AbiTool/IntegerExpression.cs) recognises a whole
Int32 method consisting of two independent loads, one commutative operation and
a return. It puts the argument before the constant, or two arguments in index
order. It preserves the operation, literal and overflow mode. This covers the
multiplication swap. Branches, calls, exception handlers, floating point and
subtraction stay order-sensitive. The rule is intentionally small.

The duration check now computes the expected seconds in 64 bits for inputs
from −32 through 32, both Int32 endpoints, both overflow thresholds and integer
literals in the method and its in-assembly dependencies. It also tries adjacent
inputs. A result outside Int32 must give invalid argument and leave the output
untouched. The test author still supplies the rule of 60 seconds per portion.
This caught input 7 and cases well outside the fixed range, including
1,234,567 and a case at 7,654,321 in an interface implementation.

[Dispatch](04-native/AbiTool/Dispatch.cs) follows virtual calls and virtual
function pointers to possible implementations on concrete, closed types in the
supplied assemblies. The declared slot must be in scope or on `IDisposable`,
which matters for handle release. A `?` before an export in the lock means the
only path crosses a possible implementation. A direct path takes precedence.
Neither proves that the call executed. Changes to an unused implementation can
therefore prompt a review without failing the behavioural check.

### Expanded mutation run

The current runner passed all **24 expectations**. The original 12 cases now
give eight behaviour failures caught by both layers and four quiet harmless
edits. The additional cases were as follows.

| Change | Review | Behaviour |
| --- | --- | --- |
| Distant, negative and near-overflow input cases | All three flagged | All three caught |
| Swap and change the constant, or swap and lose the overflow check | Both flagged | Both caught |
| Disposal through the common free function | Possible path | Alias showed that the owner failed to close |
| Interface implementation, virtual override and indirect literal | Three possible paths | All three caught |
| Unselected implementation | Possible path | Unchanged |
| Reverse subtraction or reorder a side effect | Both flagged | Both caught |

These are designed counterexamples. The 19 observable mutations were caught
in this set. The unselected implementation shows why possible paths warrant
review. Finite probes cannot prove that two arbitrary programs are equivalent.

### Native checks and engine scope

Two isolated Linux x64 net10.0 Native AOT publishes preserved the C header and
structural ABI lock byte for byte. Reversed multiplication gave 180 and 420
for inputs 3 and 7, matching the control with zero review warnings. The input-7
mutation returned 180 and 0. Only `zoo_feed_duration` was flagged. The original
milliseconds variant still generated just that warning on rescan. Zoo C11 and
Python checks and C++17 header compilation passed on the unchanged control.

The selected engine scan retained all 6,326 previous method hashes and all 29,846
direct method-to-export links. Of 8,225 methods now listed, 1,899 are reachable
only by a possible dispatch path. The extra 35,790 links are conservative. For
example, `lc_free` has 19 direct and 2,352 possible links because it can call
`IDisposable.Dispose` and the scan has no proof of the concrete handle contents.
Review the direct group first. Of the 8,225 methods, 150 have no IL. Two runs
over the same binaries produced byte-identical 2.9 MiB files. This measures
static reachability and reproducibility only. No engine rebuild or mutation.

Local evidence is in `out/dispatch-test.log`, `out/dispatch-swapped.log`,
`out/dispatch-seven.log`, `out/reach-chosen.tsv` and `out/reach-chosen-repeat.tsv`.
The native controls used `out/zoo-next/zoonative.so`. Zoo's reviewed lock now
contains 159 methods across 36 exports.

## Original 12-case experiment before the follow-up

The runner compiled twelve model variants serially in memory with Roslyn 4.14.
Each used the same generated wrapper in a separate load context. The comparison
control used the same in-memory compiler. Calls went through the unmanaged entry
points under the JIT. The multiplier experiment above also ran as Native AOT.
The built Zoo control passed the behavioural checks before the mutations.

| Change | Review flagged | Behavioural check that failed |
| --- | --- | --- |
| Seconds to milliseconds | Duration | Three portions |
| Ticket starts closed | Constructor and fresh property | Both initial states |
| Negative divisor boundary | Divide | Status and unchanged outputs for minus one |
| Rounded division | Divide | Quotient and remainder for 17 divided by 3 |
| Remove checked multiplication | Duration | Overflow status |
| Shared park count off by one | Stats and summary | Both empty park counts |
| Change the result after an await | CountAsync | Polled result |
| Comment and spacing | None | None |
| Rename lambda parameter | None | None |
| Insert unrelated metadata | None | None |
| Exchange multiplication operands | Duration | None, equivalent arithmetic |
| Return zero only for seven portions | Duration | None, seven was deliberately omitted |

All twelve matched the expected affected exports and outcomes. In this small designed
set, review caught all eight changes to behaviour and warned on one of four harmless
edits. The behavioural examples caught seven of eight. These counts do not estimate
rates for the engine. The last row is a deliberate control for test coverage.

Two scans of the same chosen LeanCorpus binaries produced identical files, covering
209 exports and 6,326 reachable methods. Of those, 122 had no IL body. Zoo had 36
exports and 156 methods including two native imports. A `no-il` row records reachability
only. The engine scan used the existing DLLs and did not mutate or execute the engine.
The earlier 1.8 MiB engine candidate stays under `out/` pending a decision on scope.

## Limits

- A warning identifies changed code or reachability. It cannot establish equivalence or determine
  which units the author intended. Compiler versions, optimisation, generated names,
  branch encodings and raw standalone signature blobs can cause noise.
- Static edges do not cover every runtime target of virtual calls, delegates,
  reflection or native imports. External libraries, field data, resources, runtime
  settings and native code generation can change results without changing scanned IL.
  The affected export list can include branches that never execute.
- Keep SDK, framework, build configuration and dependency scope consistent.
  Reflection loads trusted local assemblies. The probes use Zoo's known signatures
  and are specific to this fixture. No other platform or framework was tested.

## Reproduce from spikes/

```bash
export DOTNET_ROOT=$HOME/.dotnet PATH=$HOME/.dotnet:$PATH DOTNET_PROCESSOR_COUNT=1
06-general/build.sh       # Zoo publish, review, mutation checks and C and Python clients
06-general/review.sh      # just the review and in-memory cases against the built Zoo
# Optional Native AOT checks, one publish per invocation
06-general/unit-change.sh out/zoo/zoonative.so units
06-general/unit-change.sh out/zoo/zoonative.so swapped
06-general/unit-change.sh out/zoo/zoonative.so seven
```

For the selected engine, with the existing managed output and AbiTool built, capture
a reference once, then compare a later build using the same paths and options.

```bash
engine=artifacts/bin/Rowles.LeanCorpus.Native/release_net10.0_linux-x64
tool=artifacts/bin/AbiTool/release/AbiTool.dll
dotnet "$tool" review "$engine/leancorpus.dll" out/reference.tsv - "$engine/Rowles.LeanCorpus.dll"
dotnet "$tool" review "$engine/leancorpus.dll" out/candidate.tsv out/reference.tsv "$engine/Rowles.LeanCorpus.dll"
```

This run used the earlier `out/zoo-next/zoonative.so` control, passed as the first
argument to `unit-change.sh`. Local evidence includes `out/semantics-final.log`,
`out/unit-change.log`, `out/unit-change-cW40/` and `out/sem-chosen.tsv`.
