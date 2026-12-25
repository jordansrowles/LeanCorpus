#!/bin/bash
# publish.sh <name> <framework> [msbuild properties]: publishes one variant and prints its size, exports and time.
export DOTNET_ROOT=$HOME/.dotnet PATH=$HOME/.dotnet:$PATH
cd "$(dirname "$0")"
name=$1 tfm=$2; shift 2
rm -f ../out/native-$name/*leancorpus.so   # .NET 11 adds a lib prefix that .NET 10 does not
start=$(date +%s)
dotnet publish Native -c Release -r linux-x64 -f "$tfm" -m:1 -nologo -v:q --no-restore "$@" -o ../out/native-$name > ../out/publish-$name.log 2>&1
rc=$?
so=$(ls ../out/native-$name/*leancorpus.so 2>/dev/null)
echo "$name rc=$rc $(( $(date +%s) - start ))s $(stat -c %s "$so" 2>/dev/null) bytes, exports $(nm -D --defined-only "$so" 2>/dev/null | grep -c ' T lc_')"
grep -oE "(error|warning) (IL|CS|LCN)[0-9]+" ../out/publish-$name.log | sort | uniq -c | sort -rn | head -6
grep -E " error " ../out/publish-$name.log | sort -u | sed -E 's/.*error (CS|IL|LCN)/\1/; s/ \[.*//' | sort | uniq -c | sort -rn | head -6 | cut -c1-240
