# Generating a C ABI

Rowles.NativeABI turns selected public .NET methods into a C API for a Native AOT
shared library. The package targets .NET 10 and 11. Its ABI is at 0.x. The tested
host is Linux x64.

See the [NativeABI changelog](../changelog/native/unreleased.md) for package changes
and the [DevOps changelog](../changelog/devops/unreleased.md) for native qualification.

## Select the API

Reference the package privately from a class library with `PublishAot` enabled and
`NativeLib` set to `Shared`. Choose a unique prefix and list the types to expose.

```csharp
using Rowles.NativeABI.Attributes;

[assembly: NativeLibrary("park")]
[assembly: NativeProject(typeof(Feeding), "park_feed", Only = ["Duration"])]
[assembly: NativeContract("park_feed_duration", Meaning = "seconds")]

public static class Feeding
{
    public static int Duration(int portions = 3) => checked(portions * 60);
}
```

Use a static method with `NativeExport` for an adapter. For example, a dictionary can
have a handle with separate operations for insertion and lookup. Only use callbacks
that run during the call. The adapters in `src/native/Rowles.LeanCorpus.Native` show
how to poll an asynchronous result, close a resource with a timeout and copy results
into the caller's array.

If you target several versions of .NET, do not project a member that takes one of .NET's
own enums. A newer version can add a value, and then one lock cannot match every build.
Export an adapter with an enum of your own. `RegexExports.cs` in
`src/native/Rowles.LeanCorpus.Native` does this for `RegexOptions`.

## Choose where the exports go

Put the attributes in the library itself if it exists to be called from C, as the
example `src/examples/Rowles.NativeABI.Example.LineIndex` does. If .NET programs use the
library too, put them in a separate project that references it. Then .NET users do not
download exports that they cannot call. `src/native/Rowles.LeanCorpus.Native` does this.

Publish the project that has the attributes. Native AOT does not export the functions of
a referenced project or package. See [ADR070](../articles/ADRs/ADR070-native-abi.md).

## Build and review

Build the managed wrapper in Release. Run the tool in the matching package directory
under `tools/net10.0` or `tools/net11.0` against the managed DLL. For example, use
these commands from a Park project targeting .NET 10.

```sh
dotnet build -c Release
tool="$HOME/.nuget/packages/rowles.nativeabi/0.1.0/tools/net10.0/Rowles.NativeABI.Tool.dll"
dll=bin/Release/net10.0/Park.dll
dotnet "$tool" header "$dll" park.h
dotnet "$tool" accept "$dll" native-abi.lock
dotnet "$tool" review "$dll" candidate.tsv -
dotnet publish -c Release -r linux-x64
```

On Windows, publishing also places the import library (`Park.lib`) beside the DLL
for C and C++ clients to link against.

Review and commit the lock. Keep it in place for future builds. Adding an overload
preserves existing names. Enum numbers belong to the published C names. Fixed structs
cannot change. A sized struct must start with `uint StructSize` and can grow only at
the end without hidden trailing padding. Breaking changes fail the build. Rebuild
with the current lock before accepting compatible additions.

Save a reviewed TSV and pass its path instead of the dash on the next review. A
question mark in the TSV marks a possible virtual or interface call. Supply managed
dependency paths after the baseline to include them. Keep SDK and compiler settings
consistent. A change from seconds to milliseconds can produce a review warning even
when the C signature stays the same. Changes to external data, dynamic calls or
native dependencies may be missed. Test the expected behaviour from C as well.

## Call from C

```c
#include "park.h"
#include <assert.h>

int main(void) {
    int32_t seconds;
    int32_t status = park_feed_duration(3, &seconds, NULL);
    assert(status == PARK_STATUS_OK && seconds == 180);
    return 0;
}
```

Use valid memory and lengths. Free returned buffers with the matching buffer function.
Free all handles, including borrowed ones, exactly once through the library that
issued them. Declare ownership for disposable results. Keep an owner alive for every
borrowed use. A list never disposes its items, so a list of disposable items needs
`Owns = false` and another owner for the items. Freeing an owned handle during a call closes it to new calls and defers
disposal until its last active call ends.

Keep the library loaded. Prefer starting a fresh process to reusing a runtime after
fork. The Linux PID check can only catch a fork after the first call.

## Freeze a selection

Discovery is the default. It continues to read three-column locks. To freeze
the Park example, build in discovery mode with the current lock in place.
Select from that managed assembly so existing names and enum values carry over.

```sh
dotnet "$tool" select "$dll" candidate.lock 0.1.0 park_feed_duration
dotnet publish -c Release -r linux-x64 -p:NativeABIMode=Frozen \
  -p:NativeABIContractPath=candidate.lock -p:NativeABIExpectedVersion=0.1.0
```

The tool creates a new file. Give it exact operation names, a quoted prefix
such as `'park_feed_*'`, or `--all` for an exploratory build. Selection expands
once and includes core runtime operations, required types and release functions.
List and cancellation helpers follow their respective handles.
Only the resolved entries go into the manifest. Check the candidate, including
the targets and lifetime rules, and qualify the published library. Use the
managed DLL from that publish to generate and verify its header.

Keep one reviewed manifest as `native-abi.lock` and set `NativeABIMode` to
`Frozen` in the wrapper project. A different path is optional. A frozen build
requires exact agreement even without Git. Add `NativeABIRequireLock=true` to
check the selected file against HEAD in CI. Release configuration can pin
`NativeABIExpectedHash`, `NativeABIExpectedVersion` and
`NativeABIExpectedLibraryVersion` to the native hash, ABI version and wrapper
MSBuild `Version` respectively.

For a later change, build with `-p:NativeABIMode=Discovery` and select the
complete intended surface into a fresh file. Compare the two manifests.

```sh
dotnet "$tool" diff native-abi.lock candidate.lock --json
dotnet "$tool" diff native-abi.lock candidate.lock --strict
```

A removal or incompatible signature fails comparison. Strict comparison also
fails on changed bindings, enum additions and sized struct extensions pending
review. Additions appear in the report. Compare behaviour separately with
`review` and retain a reviewed baseline outside the current run.

Frozen libraries expose `park_abi_version`, `park_abi_contract_hash` and
`park_library_version`. The last two return UTF-8 buffers. Release each with
`park_buffer_free`. The native hash covers declarations and dependencies.
An adapter rebinding can change the binding hash without changing the native hash.

## Release checks

Commit the wrapper's lock and build with `-p:NativeABIRequireLock=true` in a Git
checkout. This checks the file against HEAD and requires the generated contract
to match. The lock covers custom release functions and exception mappings.
An adapter can use `Replaces = "Park.Feeding.Duration"` with the original export
name to retain a projected method's lock entry. Keep the C signature, parameter
names and ownership terms. An instance adapter takes the required receiver as
its first parameter named `self`.

Run the packaged tool against the managed DLL from the same publish as the
shared library. Set `binary` to the shared library path. Verification checks
the layout, header and lock, then reads exported names using `nm` or `dumpbin`.
A symbol table alone cannot establish calling conventions or behaviour.

```sh
dotnet "$tool" report "$dll" --json
dotnet "$tool" verify "$dll" "$binary" park.h native-abi.lock
dotnet "$tool" review "$dll" candidate.tsv reviewed.tsv --strict --json
```

Use `-` as the baseline for a first capture without `--strict`. After inspecting
the candidate, run `dotnet "$tool" accept-review candidate.tsv reviewed.tsv`.
Review records the assembly scope, framework, build configuration, debug flags
and references. It reports external calls, unresolved targets, changes to method
bodies and changes in reachability. Strict mode fails on differences. Normal
review is advisory. Keep the same compiler and dependency set for comparisons.

## Values and ownership

- `park_abi_version` writes major, minor and patch numbers. Discovery reports
  0.1.0. Frozen builds report the selected ABI version. Keep each wrapper's lock under version control.
- `nuint` uses `size_t`. GUIDs use 16 octets in network order. Durations use signed
  64-bit microseconds. Excess ticks truncate towards zero. Input overflow returns
  the invalid argument status.
- A sized struct may end after a complete field. Unknown input bytes must be zero.
  Init-only properties have no exported setter. Use a factory to initialise them.
- Mark synchronous delegates with `NativeSynchronous`. The caller supplies a
  function pointer and a context pointer, valid until the call returns. Primitive
  parameters and results use the same conversions as ordinary calls.
- Enum arrays and reference parameters use the locked C values. An unknown result
  from a renumbered enum fails conversion. Tuple results and ordinary ref and out
  values are published together on success. Progress parameters are an exception.
- Numeric lists retain their individual getters. For a whole list call
  `park_list_count`, allocate that many elements, then call the matching function
  such as `park_list_copy_int(list, data, capacity, &written, &error)`.
  The capacity and written count are in elements. An undersized destination
  leaves the data and count untouched. Enum arrays use the underlying integer type.
- Primitive span and memory results use an owned buffer in native byte order.
  Its length counts bytes. Free it with `park_buffer_free`.
- Owned resources use synchronous disposal when available. Releasing an
  async-only resource waits for its disposal. Borrowed handles use the ordinary
  free function even when the owner needs a custom release.

## Choose where the attributes go

There are two ways to describe a library, and the repository has one of each:

- **In the library itself.** `src/examples/Rowles.NativeABI.Example.LineIndex` finds any
  line of a large text file. Its attributes are in the source files they describe. Use
  this for a library that is yours and is meant to have a C API. Its README shows how to
  build and run the C program that uses it.
- **In a separate project.** `src/native/Rowles.LeanCorpus.Native` describes the
  LeanCorpus engine, which has no attributes and does not know about the C API. Use this
  for a library that you cannot or do not want to change.

## Test with LeanCorpus

`src/native/Rowles.LeanCorpus.Native` projects every public type of the engine. It is
built and tested, but not published as a package. Run the tests on the target host with the .NET SDK, Native AOT prerequisites,
C11 and C++17 compilers, Git and Python 3. Linux needs binutils. On Windows
install Visual Studio with the C++ tools. The tests find them. On macOS use the command
line developer tools.

```sh
./devops test abi
./devops test abi --native --framework net10.0 --rid linux-x64
./devops test abi --all --framework net11.0 --configuration Release
```

The native tests pack a local package and publish the engine with it. They then:

- call every exported function with null, stale and wrong handles. Each must return a
  status with a message, store nothing and leak no handle.
- index this documentation from Python and compare searches, sorting, facets,
  aggregations, vectors, deletes, imports and backups with direct calculations.
- free searchers while other threads use them, and close an index that is in use.
- open the same index with the managed engine and compare its hits and scores.
- compile the header and a client as C11 and as C++17 with warnings as errors.

They also build the line index example and run its C program. A copy of the program then
runs with a newer version of the library, whose struct has another field, without a rebuild.

The test run stores the headers, binaries, review files and qualification log
alongside the test results. CI runs it on Linux x64, Linux ARM64 and Windows x64
with both frameworks. macOS is untested, so run it on `osx-arm64` before claiming
support. See [ADR070](../articles/ADRs/ADR070-native-abi.md) and [ADR071](../articles/ADRs/ADR071-frozen-native-abi.md).

### Measure native calls

The optional BenchmarkDotNet build uses the test project without its test runner.
Set `ABI_LINES_LIBRARY` to the absolute path of the published line index library. The suite
compares 1,024 individual integer reads with a single copy into the same buffer.
It also measures a call that returns a number and one that returns text. Build the
normal tests again before using CI mode.

```sh
dotnet build src/devops/tests/Rowles.NativeABI.Tests -c Release -m:2 -p:NativeABIBenchmarks=true
dotnet artifacts/native/benchmarks/net10.0/Rowles.NativeABI.Tests.dll
```
