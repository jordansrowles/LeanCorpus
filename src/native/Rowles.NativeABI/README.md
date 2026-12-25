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

Select the public surface to expose. Use a separate wrapper project when the API already lives in another assembly.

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
- Use `NativeExport` on an accessible static adapter to choose an exact C name or bridge an
  unsupported signature. Prefer concrete generic types. Open generic methods are skipped.
  Use a reference type for mutable state. Map async results explicitly, for example with a poll method.
- A synchronous callback must return normally on the calling thread. Never retain its function or
  context pointer. Scalar ref and out values are copied back on success. NativeProgress allows an
  out value to report partial work on failure.
- Use 64-bit targets. Keep the library loaded until exit. Initialise after forking or start a fresh
  process. On Linux a PID change after the first call returns the forked status. This does not make
  arbitrary managed code safe after fork. Loading a runtime can change process signal handlers.
