#!/usr/bin/env bash
# Optional end-to-end check after build.sh. Publish one changed Zoo in an isolated folder.
# Optional arguments are the original .so path and units, swapped or seven.
set -euo pipefail
cd "$(dirname "$0")/.."
export DOTNET_ROOT=$HOME/.dotnet PATH=$HOME/.dotnet:$PATH DOTNET_PROCESSOR_COUNT=1
work=$(mktemp -d "$PWD/out/unit-change-XXXX")
echo "$work"
tool=artifacts/bin/AbiTool/release/AbiTool.dll
z=artifacts/bin/ZooNative/release_linux-x64
dotnet "$tool" "$z/zoonative.dll" "$work/before" zoo.h
cp -r 06-general/Model 06-general/Native "$work/"
cp "$work/before/native-abi.lock" "$work/Native/"
variant=${2:-units}
case "$variant" in
    units) expression='portions * 60000' ;;
    swapped) expression='60 * portions' ;;
    seven) expression='portions == 7 ? 0 : portions * 60' ;;
    *) echo "Expected units, swapped or seven" >&2; exit 2 ;;
esac
sed -i "s/portions \* 60)/$expression)/" "$work/Model/Zoo.cs"
grep -Fq "checked($expression)" "$work/Model/Zoo.cs"
sed -i "s|../../04-native|$PWD/04-native|g; s|<ProjectReference Include=\"[^\"]*Generator[^>]*/>|<Analyzer Include=\"$PWD/artifacts/bin/NativeAbi.Generator/release/NativeAbi.Generator.dll\" />|" "$work/Native/ZooNative.csproj"
dotnet publish "$work/Native" -c Release -r linux-x64 -m:1 -p:IlcSingleThreaded=true \
    -p:ArtifactsPath="$work/artifacts" -o "$work/lib"
changed="$work/artifacts/bin/ZooNative/release_linux-x64"
dotnet "$tool" "$changed/zoonative.dll" "$work/after" zoo.h
cmp "$work/before/native-abi.lock" "$work/after/native-abi.lock"
cmp "$work/before/zoo.h" "$work/after/zoo.h"
dotnet "$tool" review "$changed/zoonative.dll" "$work/candidate.tsv" 06-general/semantic.lock \
    "$changed/Zoo.dll" 2>"$work/warnings"
cat "$work/warnings"
if [[ $variant == swapped ]]; then
    test ! -s "$work/warnings"
else
    test "$(wc -l < "$work/warnings")" -eq 1
    grep -q 'Zoo.Feeding::Int32 Duration(Int32) affects zoo_feed_duration$' "$work/warnings"
fi
python3 - "${1:-out/zoo/zoonative.so}" "$work/lib/zoonative.so" "$variant" <<'PY'
import ctypes as c
import sys

def duration(path):
    library = c.CDLL(path)
    call = library.zoo_feed_duration
    call.argtypes = [c.c_int32, c.POINTER(c.c_int32), c.c_void_p]
    results = []
    for portions in (3, 7):
        value = c.c_int32()
        if call(portions, c.byref(value), None):
            raise RuntimeError(path)
        results.append(value.value)
    return results

values = [duration(path) for path in sys.argv[1:3]]
print("Three and seven portions, original and changed", values)
expected = {"units": [180000, 420000], "swapped": [180, 420], "seven": [180, 0]}
if values != [[180, 420], expected[sys.argv[3]]]:
    raise SystemExit(1)
PY
