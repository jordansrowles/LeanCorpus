# LeanCorpus.Native: C ABI investigation

24 December 2026. Branch `4.3/native-abi-spike`, based on PR #208 at `82022dd3b`. Spike code only: the engine is unchanged and nothing here is release-facing.

## Follow-up on 25 December

[Contract experiments and limits](CONTRACTS.md) extend the chosen projection to **209 functions**,
28 written and 181 of 205 members projected. The eight additions cover field analysers and suggestions.
The generator now requires ownership decisions for selected object returns and checks declared meaning
and explicit defaults. Zoo exercises the other shapes. ABI 0.1 remains experimental.

[Implementation review and behavioural checks](SEMANTICS.md) caught the original unit
change behind an identical header and lock. A second Native AOT library returned 180,000
instead of 180. The follow-up recognises the harmless multiplication swap, catches the input-7
regression and labels potential virtual dispatch paths separately. All 24 Zoo
expectations passed. Keep warnings advisory because a possible target can be
unused. The chosen engine scan is read-only.

The remainder records the **24 December baseline** (local checkpoint `d1f6f18c0`).
Counts, gaps, platform tests and timings below describe that version.

## Answer

Most of the .NET API can be generated as a C ABI without the engine knowing. The recommendation is our own small Roslyn generator with a chosen list of engine types, not an off-the-shelf tool and not the whole API.

| | Chosen types | Every public type | Beyond.NET, every type |
| --- | --- | --- | --- |
| C functions | 201 | 3,130 | 8,357 (over half are .NET's own types) |
| Written by hand | 22 | 22 | 0 |
| Members covered | 179 of 205 | 3,108 of 3,664 (85%) | not comparable |
| Library, linux-x64 | 10.3 MB | 15.3 MB | 20.0 MB |
| Publish time on this busy 4-core host | about 45 s | about 70 s | about 40 s |

The library needs only libc and libm, and has the same ABI on net10.0 and net11.0.
The "every public type" column was measured before tuples were supported, so it would now be a little higher.

**Direction so far:** aim for the whole public API rather than every type, keep the ABI at 0.x until something uses it, and decide the exact scope later. This is still a spike.

### The public surface

`-p:LcPublicEngine=true` leaves out the `Codecs`, `Store`, `Util` and `Linq` namespaces. That gives 2,744 functions, 2,722 of 3,148 members (86%), in 14.8 MB. `tests/features.py` indexes, facets, sorts and runs a vector search from Python using only generated functions.

| Area | Functions | Skipped | Main gap |
| --- | --- | --- | --- |
| Facets | 85 | 0 | None |
| Sorting | 39 | 11 | `ref` parameters |
| Vectors | 181 | 15 | Term vector entries, build settings |
| Aggregations | 141 | 12 | `DateTimeOffset`, required members |
| Highlighting | 11 | 7 | Term vector entries |
| Suggestions | 12 | 5 | Lists of tuples |
| Geo | 118 | 6 | Optional points |

The areas are matched by name, so they overlap slightly. Every skipped member and its reason is in `out/abi-public10/skipped.tsv`.

## How the spike works

1. `[assembly: NativeProject(typeof(TermQuery), "lc_term_query")]` turns an engine type's constructors, properties and methods into C functions. One line per type.
2. `[NativeExport("lc_searcher_search")]` exports an ordinary C# method, for calls whose C shape should differ: bulk copies, ownership and shutdown.
3. `[NativeStruct("lc_hit")]` copies a struct by value and `[NativeHandle("lc_searcher")]` names an opaque handle.
4. The generator emits the exports, a documented C header, and `native-abi.lock`, which pins each C function to its .NET member.

The build fails if a locked function disappears or changes signature, and warns about new ones. Adding a C# overload does not rename existing functions; this was tested. `accept-lock.sh` rewrites the lock after an intended change.

A method that returns a tuple gets one result per part, under the part's own name. This is what makes facets work.

## Structs and enums in the lock file

Each used enum and exported struct has a line in `native-abi.lock`:

```text
lc_occur	T:Rowles.LeanCorpus.Search.Occur	enum int32_t MUST=0 SHOULD=1 MUST_NOT=2
lc_hit	S:lc_hit	struct fixed size=8 align=4 doc_id:int32_t@0 score:float@4
```

**Enums: the C number belongs to the name, not to the C# value.** 39 of the 64 public enums in `Rowles.LeanCorpus` and `Rowles.Text` take their values from declaration order, so inserting a member would silently renumber the rest. The generator keeps the locked C numbers and translates. Numbers from C are also checked, so an unknown one returns "invalid argument" instead of reaching the engine.

**Structs are either fixed or sized.** A fixed struct can never change, because callers hold arrays of it. A sized struct starts with `struct_size` and can only gain fields at the end. The library reads and writes no more than the caller's size, so old and new programs both work.

| Change | Build |
| --- | --- |
| Enum value added, inserted or reordered | Builds, with a warning |
| Enum value removed, or its storage type changed | Fails |
| New flag bit | Builds, with a warning |
| Flag bits renumbered | Fails, because flags are combined and cannot be translated |
| Any change to a fixed struct | Fails |
| Field added at the end of a sized struct | Builds, with a warning |
| Field added that leaves hidden padding at the end | Fails. A later field there would read whatever the caller left in the gap |
| Field moved, removed or retyped | Fails |
| Struct with a `bool` or enum field, or an array of sized structs | Fails |

`06-general/lock-cases.py` tests 18 changes, then runs an old client against a library whose enum was renumbered and whose struct grew. `AbiTool` also compares the header's layouts with the ones .NET really uses.

**Not covered:** a changed meaning with the same signature, such as new units or a new default. Only tests and review catch that.

## Is it tied to the engine?

No. The generator and support code are 1,227 lines with no engine names in them. The engine's part is 201 lines: the list of types, the hand-written calls and the exception mapping.

`06-general` proves it by building an unrelated library, with its own `zoo_` prefix and status code, from the same generator. To become a product of its own it would still need a package, documentation, analyser release tracking, its own tests, and an answer for `NativeAbi` as the namespace name.

## Why not the whole API

- 865 of the 3,130 functions expose codecs, storage, diagnostics and utilities. Publishing them would freeze engine internals as a C contract.
- .NET signatures do not say who owns a returned object. The spike assumes methods give ownership and properties lend, which needs checking per type.
- 118 names are longer than 60 characters. The longest is 137.
- What cannot be generated: dictionaries, lists of tuples, callbacks, generics, async and `ref`/`out` parameters (list in `out/abi-whole10/report.txt`).

Whole-engine mode is still useful as a report of what could be added.

## Tools

| Tool | Verdict |
| --- | --- |
| Beyond.NET | Closest match, and it works after excluding `System.Linq.Expressions`. Rejected: overloads are numbered by position, so adding one changed `S_Search_1` from `int64_t` to `uint8_t`. It also uses raw `GCHandle` pointers |
| DNNE | Needs .NET installed on the host, and every export is still hand-written. Assessed from its documentation, not run |
| BUTR.NativeAOT | Header generator, analyser and allocation helpers. No API generation, fixed return types, `__cdecl` in the header. Assessed from its source, not run |

## Hazards found, and what the spike does

| Hazard | Evidence | Handling |
| --- | --- | --- |
| First call into the library aborts the host if it uses `stackalloc` | Reproduced on 10.0.15 and 11.0.0. Known upstream, see below | Exports hold no buffers and call a separate method that is never inlined |
| An exception leaving an export aborts the host | Reproduced | Every export catches and returns a status plus an optional `lc_error` |
| Raw `GCHandle` pointers: double free is silent, and a stale handle reached a different object | Reproduced | Handles are a slot and a generation, checked for type on every call |
| A forked child that uses its parent's index crashes or hangs (Python `multiprocessing`, pre-forking servers) | Reproduced | Detected, returns `LC_STATUS_FORKED`. Linux only |
| A host without ICU is aborted | Simulated | ICU is off. 96 multilingual query counts were identical with and without it |
| `dlclose` unmaps a running runtime on .NET 10 | Reproduced | Linked with `nodelete` |
| Closing an index with an open searcher waits for ever by design (ADR059) | Tested | `lc_index_close` takes a timeout and can be repeated |
| A build for newer CPUs aborts on older ones | Reproduced on this Xeon E3-1220 V2 | Keep the default instruction set |
| Loading .NET replaces the SIGSEGV and SIGFPE handlers and changes SIGPIPE | Reproduced | Java's own null checks still worked beside it. Document it |

### The host abort, upstream

This is [dotnet/runtime #136201](https://github.com/dotnet/runtime/issues/136201), opened on 21 October 2026 and fixed the next day by #136265, for .NET 12.

- `release/10.0` and `release/11.0` still have the old code as of 24 December. The 8.0 and 10.0 backports (#136342, #136343) were closed unmerged. The maintainers said an old problem with a clear workaround was a hard case to make. No 11.0 backport was found.
- The workaround they suggest is the one used here: do the work in a method called by the export. It has to stay until .NET 12 is the oldest supported version.
- The report says Windows is not affected. That was not tested here.

## Speed

Same index (200,000 documents), top 10, fastest sample of four rounds in microseconds. The host was busy (load 7 to 12), so treat small differences as noise.

| Query | .NET, JIT | .NET, Native AOT | C, default | C, `OptimizationPreference=Speed` |
| --- | --- | --- | --- | --- |
| `common` | 3,835 | 5,307 | 5,300 | 4,731 |
| `w5` | 192 | 234 | 239 | 226 |
| `w5 AND w90` | 207 | 238 | 245 | 240 |
| `w1 OR w2 OR w3 OR w4` | 1,665 | 1,723 | 1,733 | 1,718 |
| `"common w5"` | 3,772 | 4,623 | 4,663 | 4,069 |
| `w77*` | 5,731 | 6,813 | 6,909 | 7,164 |
| Average against JIT | | +20% | +21% | +15% |

- The slowdown against .NET comes from Native AOT code, not the ABI: a managed program compiled with AOT is about as slow. An empty call costs about 20 ns.
- The settings were measured one by one in [the 4.3 note](<../../../.notes/Issues/4.3/Native C ABI spike.md>).
- Fetching 10 hits object by object takes 45 calls and only about 4 microseconds more from C. The bulk call is worth having for simplicity and for slower callers, not for speed in C.

## Tested

C11, Python (ctypes) and Java 25 (foreign function API) each index, search and close with no leaked handles, on net10.0 and net11.0. The C program also covers errors, wrong, stale and invented handles, cancellation, old and new option structs, and 8 threads on one searcher. The header compiles as C11 and C++17 with warnings as errors. A small static library also linked into a C program.

## Not tested, or not done

- Windows, macOS, arm64 and musl. The Windows VM needs the Visual C++ linker first.
- Linux older than glibc 2.34. Supporting it needs a build against an older system.
- Callbacks from the engine into C: custom analysers, collectors, logging.
- The whole-engine library was compiled and used for one search, not tested broadly.
- The generator recompiles everything on each change, and hard-codes the path of the engine's XML documentation.
- No DevOps route publishes a native library, so the spikes call `dotnet` directly. One is needed before this ships.

- Speed on a CPU with AVX2, and the speed of vector search. See the 4.3 note.

## Decisions for Jordan

1. **Scope of the first version.** Direction: the public API. The open part is which namespaces and overloads to leave out, because everything included has to be supported.
2. **How it ships.** Suggested: zip files per platform on the GitHub release, with a NuGet package later if wanted.
3. **When the ABI is frozen.** Agreed: stay at 0.x until something uses it.

A real implementation needs an ADR, a `src/core/Rowles.LeanCorpus.Native` project, a DevOps route and CI per platform. The assembly cannot take the package ID `leancorpus`, because NuGet ignores case; use `LeanCorpus.Native`.

ADRs read: ADR021, ADR027, ADR032, ADR038, ADR059.

## Running it

```bash
export DOTNET_ROOT=$HOME/.dotnet PATH=$HOME/.dotnet:$PATH
dotnet build src/core/Rowles.LeanCorpus/Rowles.LeanCorpus.csproj -c Release -f net10.0   # also makes the header comments
cd spikes/04-native
dotnet build AbiTool -c Release && dotnet restore Native
./publish.sh chosen10 net10.0 && ./abi.sh chosen10 net10.0      # library in ../out/native-chosen10, header in ../out/abi-chosen10
./test.sh chosen10                                              # C, Python, Java and fork tests
./publish.sh public10 net10.0 -p:LcVariant=public_net10 -p:LcPublicEngine=true && ./abi.sh public10 net10.0 public_net10
python3 tests/features.py $PWD/../out/native-public10/libleancorpus.so /tmp/lc-features-test   # facets, sorting, vectors
../06-general/build.sh && python3 ../06-general/lock-cases.py   # the unrelated library, then the lock file cases
```

| Folder | What |
| --- | --- |
| `01-api-survey` | Counts the public API by how each member could cross into C |
| `02-aot-runtime` | Crash, handle, thread, fork and signal probes; static linking |
| `03-beyond` | Compiles the Beyond.NET output |
| `04-native` | The generator, the library and its C, Python and Java tests |
| `05-speed` | The benchmark programs; `compare.sh` measures each tuning setting |
| `06-general` | An unrelated library from the same generator, and the lock file cases |

## Sources

- [Native AOT interop](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/interop)
- [dotnet/runtime #136201](https://github.com/dotnet/runtime/issues/136201), first call abort
- [Beyond.NET](https://github.com/royalapplications/beyondnet), [DNNE](https://github.com/AaronRobinsonMSFT/DNNE), [BUTR.NativeAOT](https://github.com/BUTR/BUTR.NativeAOT)
