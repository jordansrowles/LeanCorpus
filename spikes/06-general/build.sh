#!/bin/bash
# build.sh: builds the generator and the unrelated library, extracts its header, and runs its test.
cd "$(dirname "$0")/.."; export DOTNET_ROOT=$HOME/.dotnet PATH=$HOME/.dotnet:$PATH
clean() { grep -E " error |warning LCN" | sort -u | sed -E 's/^[^:]*\/([A-Za-z.]+\([0-9,]+\)): /\1 /; s/ \[\/.*//' | cut -c1-260 | head -12; }
out=$(dotnet build 04-native/Generator -c Release -nologo -v:q 2>&1 | clean); [ -n "$out" ] && { echo "$out" | head -5; exit 1; }
out=$(dotnet publish 06-general/Native -c Release -r linux-x64 -m:2 -nologo -v:q -o out/zoo 2>&1 | clean); echo "$out" | head -6; echo "$out" | grep -q error && exit 1
dotnet artifacts/bin/AbiTool/release/AbiTool.dll artifacts/bin/ZooNative/release_linux-x64/zoonative.dll out/abi-zoo zoo.h && python3 06-general/test.py $PWD/out/zoo/zoonative.so
