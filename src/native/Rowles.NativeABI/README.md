# Rowles.NativeABI

Generate C entry points and a matching C11 and C++17 header for a .NET 10 or 11 Native AOT shared library.
The package supplies internal C# support files, a Roslyn analyser and an offline tool. The API is at 0.x.
The example below uses Linux x64.

Add these settings to a class library with implicit usings enabled.

```xml
<PropertyGroup>
  <TargetFramework>net10.0</TargetFramework>
  <PublishAot>true</PublishAot>
  <NativeLib>Shared</NativeLib>
</PropertyGroup>
<ItemGroup>
  <PackageReference Include="Rowles.NativeABI" Version="0.1.0" PrivateAssets="all" />
</ItemGroup>
```

Select the public surface to expose. Put the attributes in the library itself if it exists to be
called from C. Use a separate wrapper project if .NET programs use the library too, so that they do not get the exports.
Publish the project that has the attributes: a project that references it does not export its functions.

```csharp
using Rowles.NativeABI.Attributes;

[assembly: NativeLibrary("park")]
[assembly: NativeProject(typeof(Feeding), "park_feed")]
[assembly: NativeContract("park_feed_duration", Meaning = "seconds")]

public static class Feeding
{
    public static int Duration(int portions = 3) => checked(portions * 60);
}
```

For a project named Park, run these commands from its directory. Adjust the tool path for a custom NuGet cache or .NET 11.

```sh
dotnet build -c Release
tool="$HOME/.nuget/packages/rowles.nativeabi/0.1.0/tools/net10.0/Rowles.NativeABI.Tool.dll"
dll=bin/Release/net10.0/Park.dll
dotnet "$tool" header "$dll" park.h
dotnet "$tool" accept "$dll" native-abi.lock
dotnet publish -c Release -r linux-x64
```

Call `park_feed_duration(3, &seconds, NULL)` with an `int32_t seconds`. Zero means success.
Pass valid pointers and lengths. A bad address can crash the host. The final argument can receive
an error handle. Read its message with `park_error_message`, free the buffer with `park_buffer_free`
and release the handle with `park_free`. UTF-8 is strict in both directions.

Commit the lock, rebuild against it and review any diagnostics before accepting additions.
Keep the published lock in place when adding overloads or enum values. Acceptance refuses an
assembly built without the current baseline. Use `review "$dll" candidate.tsv -` to capture
method fingerprints, then substitute the reviewed TSV for the dash. Append paths to managed
dependencies to include them. Only inspect trusted assemblies. Review warnings identify code
changes and possible dispatch targets. Keep behavioural tests for units and other invariants.

## Lifetime and shape

- Each library owns its handles. Never mix handles between libraries, even if the numbers match.
  Free each non-null handle once. Closing a handle prevents new calls. Disposal waits for calls
  using that handle to finish. A late disposal failure cannot be reported to the earlier caller.
- Declare `Owns` on a `NativeContract` for disposable results. Keep owners alive while using
  borrowed results, including list items. Release borrowed handles too. A list copies its elements.
  It never disposes them, so a result with a list of disposable items needs `Owns = false` and
  another owner for the items. Return new disposable objects one at a time.
- Use `NativeExport` on an accessible static adapter to choose an exact C name or bridge an
  unsupported signature. Prefer concrete generic types. Open generic methods are skipped.
  Use a reference type for mutable state. Map async results explicitly, for example with a poll method.
- A synchronous callback must return normally on the calling thread. Never retain its function or
  context pointer. Scalar ref and out values are copied back on success. NativeProgress allows an
  out value to report partial work on failure.
- Use 64-bit targets. Keep the library loaded until exit. Initialise after forking or start a fresh
  process. On Linux a PID change after the first call returns the forked status. This does not make
  arbitrary managed code safe after fork. Loading a runtime can change process signal handlers.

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
