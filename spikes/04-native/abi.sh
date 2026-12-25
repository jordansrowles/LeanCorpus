#!/bin/bash
# abi.sh <variant> <framework>: writes the header, lock file and report of a published variant to ../out/abi-<variant>.
cd "$(dirname "$0")"; export DOTNET_ROOT=$HOME/.dotnet
dll=$(ls ../artifacts/bin/Rowles.LeanCorpus.Native/release_$2_linux-x64/leancorpus.dll 2>/dev/null)
[ -n "$3" ] && dll=$(ls ../artifacts/bin/Rowles.LeanCorpus.Native/$3/leancorpus.dll 2>/dev/null | head -1)
$DOTNET_ROOT/dotnet ../artifacts/bin/AbiTool/release/AbiTool.dll "$dll" ../out/abi-$1 && cat ../out/abi-$1/report.txt
