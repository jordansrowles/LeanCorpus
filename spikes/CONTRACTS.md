# Selected C ABI contracts, 25 December 2026

This extends the 24 December spike on the same 4.3 source. No product or package change.
The existing index lease and explicit close contract stays in place
([ADR059](../docs/content/articles/ADRs/ADR059-public-index-handles-and-hosting-packages.md)).

## What to generate

| Shape | Trial | Boundary |
| --- | --- | --- |
| Dictionary | Register `Dictionary<string, IAnalyser>` as a closed handle. The writer configuration getter and setter project directly. | Explicit create, add and lookup. The map is shared, not copied. Duplicate keys fail. Keep analysers alive through their last use and finish configuration before indexing. |
| List of tuples | Register `IReadOnlyList<(string, int)>` for suggestions. | The lease adapter calls `Suggest`. Count and indexed access preserve pairing. Each copied UTF-8 term needs `lc_buffer_free`. |
| Callback | An annotated `Func<int,int>` becomes a C function and context pointer. | Synchronous only. No retained pointer, foreign exception, long jump or lifetime transfer. The annotation is a promise by the adapter author. A retained analyser factory would need a separate registration and teardown protocol. |
| Generics | Project `Box<int>` directly. Specialise `Apply<int>` in a short adapter. | The compiler sees each concrete type. Open methods remain in the skipped report. |
| Async | Register `Task<int>` as an opaque handle and poll for completion. | No wait in the export. Keep the task and cancellation handles through completion. Freeing the handle neither cancels nor joins. Faults and cancellation surface on poll. No streams or general ValueTask support. |
| By reference | Numeric, boolean and character pointers use locals. Read ref inputs, never read out inputs and copy back after a successful call. | Pass distinct, valid addresses. No pointer alias semantics, transactional rollback of engine state, object refs or enum refs. |

## Who disposes

Release each non-null handle once, including borrowed handles. Owned means release disposes an
`IDisposable` target. Borrowed means release drops the handle only. Neither prevents the owner
being disposed while an alias exists. Stop using aliases before releasing their owner.
Use `lc_index_close` for an index and return searchers first.

For the selected projection, constructors own their result. Other direct object returns need
an explicit `NativeContract` per C name. This includes fluent builder methods, document field
lookup, query rewrite and list element access, all of which can alias existing objects.
A list snapshot owns its array but borrows the elements. A single policy applies to all handle
parts of a tuple. Split a mixed result into separate adapters. The broad survey skips unreviewed
handle returns, so historical counts cannot be carried forward.

## What the lock knows

The third column adds disposal, ref direction, synchronous callback constraints, declared
meaning and explicit parameter defaults to the prototype. C callers still supply every argument.
A change requires review even if the binary layout is identical. No inference from prose or
implementation is attempted. A change to an option initialiser, a sentinel or a conversion
inside a method needs a behavioural test. The Zoo duration example pins three portions to
180 seconds. Changing the multiplier alone must pass the generator and would fail this assertion.

## Evidence and reproduction

Linux x64, SDK 11.0.100, net10.0 Native AOT. Local checkpoint `d1f6f18c0` plus this
working diff on engine base `82022dd3b`. The engine DLL and XML were reused from the
checkout. No engine build or benchmark. The sandbox stalled starting the external
`ComputeManagedAssemblies` task host. The native publishes completed outside it.

- Zoo C11 passed the callback, null pointer, generic box, failed copy-back, alias,
  list item, fresh property, success, fault, cancellation and stale task checks.
  Zero live handles at the end. The previous Zoo Python client passed too.
- The chosen library exports 209 symbols. All 218 prior lock records still match
  after removing the new contract suffix, including 201 C prototypes. The remaining
  17 records cover layouts and enums. The published lock matched the new baseline.
- Python indexed and queried 5,000 rows, got one suggestion (`document`, frequency
  5,000), rejected an invalid index and duplicate map key and round-tripped the
  field analyser map through a configuration. Zero live handles at the end.
  Both headers compiled as C11 and C++17 with warnings treated as errors.
- Five focused lock cases passed (`out/contracts-cases.log`). Changing the default,
  declared unit or ownership failed with LCN004. Removing the ownership decision
  failed with LCN001 and LCN003. Changing only the multiplier built without a
  lock diagnostic. That first run only compiled the changed body.
  The [subsequent review experiment](SEMANTICS.md) published and called it, and
  flagged the affected export without changing the structural lock.
- Outputs for this run are in `out/abi-next`, `out/zoo-next`, `out/abi-contracts`
  and `out/native-contracts`. The earlier sizes and timings have not been reassessed.
  No net11.0, other platforms, Java, fork, broad projection or full old lock suite rerun.

From `spikes/`, with existing restored projects and built Core as in FINDINGS:

```bash
export DOTNET_ROOT=$HOME/.dotnet PATH=$HOME/.dotnet:$PATH DOTNET_PROCESSOR_COUNT=1
06-general/build.sh
python3 06-general/lock-cases.py --contracts-only
dotnet publish 04-native/Native --no-restore -c Release -m:1 -f net10.0 -r linux-x64 \
  -p:BuildProjectReferences=false -p:IlcSingleThreaded=true -o out/native-contracts
04-native/abi.sh contracts net10.0
cmp out/abi-contracts/native-abi.lock 04-native/Native/native-abi.lock
python3 04-native/tests/smoke.py "$PWD/out/native-contracts/libleancorpus.so" "$(mktemp -d -p "$PWD/out" contracts-XXXX)"
```

The Zoo rebuild uses the usual `out/zoo` and `out/abi-zoo` paths. To check the
isolated outputs from this run directly, use `06-general/check.sh out/abi-next out/zoo-next/zoonative.so`
and `python3 06-general/lock-cases.py --contracts-only out/abi-next/native-abi.lock`.
