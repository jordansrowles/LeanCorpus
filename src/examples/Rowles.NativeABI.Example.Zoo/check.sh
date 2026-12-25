#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/../../.."
example=src/examples/Rowles.NativeABI.Example.Zoo
out="$PWD/artifacts/native"
mkdir -p "$out"
settings=(-c Release -m:2 -p:NuGetAudit=false)
dotnet pack src/native/Rowles.NativeABI "${settings[@]}" -o "$out"
cache=$(mktemp -d "$out/packages.XXXXXX")
for framework in net10.0 net11.0; do
    destination="$out/$framework"
    dotnet publish "$example" "${settings[@]}" -f "$framework" -r linux-x64 \
        -p:UseNativePackage=true -p:IlcSingleThreaded=true -p:RestorePackagesPath="$cache" \
        -p:RestoreFallbackFolders="${NUGET_PACKAGES:-$HOME/.nuget/packages}" -p:RestoreConfigFile="$PWD/$example/NuGet.local.config" -o "$destination"
    tool="$cache/rowles.nativeabi/0.1.0/tools/$framework/Rowles.NativeABI.Tool.dll"
    managed="artifacts/bin/Rowles.NativeABI.Example.Zoo/release_${framework}_linux-x64/zoo.dll"
    dotnet "$tool" header "$managed" "$destination/zoo.h"
    dotnet "$tool" review "$managed" "$destination/review.tsv" -
    library="$destination/zoo.so"
    if [[ -f "$destination/libzoo.so" ]]; then library="$destination/libzoo.so"; fi
    readelf -d "$library" | grep NODELETE
    cc -std=c11 -Wall -Wextra -Werror -pedantic -I"$destination" "$example/contracts.c" \
        "$library" -Wl,-rpath,"$destination" -o "$destination/contracts"
    "$destination/contracts"
    c++ -std=c++17 -Wall -Wextra -Werror -pedantic -x c++ -fsyntax-only "$destination/zoo.h"
    timeout 30s python3 -B "$example/test.py" "$library"
done
