#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
export DOTNET_ROOT=$HOME/.dotnet PATH=$HOME/.dotnet:$PATH DOTNET_PROCESSOR_COUNT=1
dotnet build 04-native/AbiTool -c Release -m:1 -nologo -v:q
dotnet publish 06-general/Native -c Release -r linux-x64 -m:1 -p:IlcSingleThreaded=true -nologo -v:q -o out/zoo
dotnet artifacts/bin/AbiTool/release/AbiTool.dll artifacts/bin/ZooNative/release_linux-x64/zoonative.dll out/abi-zoo zoo.h
06-general/review.sh
06-general/check.sh
