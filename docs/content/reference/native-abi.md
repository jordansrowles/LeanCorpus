# Generating a C ABI

Rowles.NativeABI turns selected public .NET methods into a C API for a Native AOT
shared library. The package targets .NET 10 and 11. Its ABI is at 0.x. The tested
host is Linux x64.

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
that run during the call. Zoo shows how to poll an asynchronous result and how to
expose a closed generic type.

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
borrowed use. Freeing an owned handle during a call closes it to new calls and defers
disposal until its last active call ends.

Keep the library loaded. Prefer starting a fresh process to reusing a runtime after
fork. The Linux PID check can only catch a fork after the first call.

## Try Zoo

From the repository root, run `src/examples/Rowles.NativeABI.Example.Zoo/check.sh`
with the .NET SDK, Native AOT prerequisites, C and C++ compilers, binutils and Python 3.
It packs the library, publishes Zoo with the package on both frameworks, checks the
headers and runs the clients. Read [ADR070](../articles/ADRs/ADR070-native-abi.md)
for the packaging decision.
