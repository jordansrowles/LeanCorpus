#!/usr/bin/env bash
# Run against a built net10.0 Zoo wrapper and its adjacent model DLL.
set -euo pipefail
cd "$(dirname "$0")/.."
export DOTNET_ROOT=$HOME/.dotnet PATH=$HOME/.dotnet:$PATH DOTNET_PROCESSOR_COUNT=1
z=artifacts/bin/ZooNative/release_linux-x64
dotnet build 06-general/Semantics -c Release -m:1 -v:q "$@"
dotnet artifacts/bin/AbiTool/release/AbiTool.dll review "$z/zoonative.dll" \
    out/zoo-candidate.tsv 06-general/semantic.lock "$z/Zoo.dll"
dotnet artifacts/bin/Semantics/release/Semantics.dll "$z/zoonative.dll" 06-general/Model/Zoo.cs
