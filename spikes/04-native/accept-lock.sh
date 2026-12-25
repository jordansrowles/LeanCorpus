#!/bin/bash
# accept-lock.sh [msbuild properties]: rewrites native-abi.lock from the current code. Only for changes that are meant to break or extend the ABI.
# The old lock is kept as ../out/native-abi.lock.before, and is put back if anything fails.
set -o pipefail
cd "$(dirname "$0")"; export DOTNET_ROOT=$HOME/.dotnet PATH=$HOME/.dotnet:$PATH
lock=Native/native-abi.lock before=../out/native-abi.lock.before
[ -f $lock ] && mv $lock $before
if dotnet build Native -c Release -f net10.0 -r linux-x64 -m:2 -nologo -v:q -p:LcVariant=lock "$@" > ../out/lock.log 2>&1 \
   && dotnet ../artifacts/bin/AbiTool/release/AbiTool.dll ../artifacts/bin/Rowles.LeanCorpus.Native/lock/leancorpus.dll ../out/abi-lock \
   && cp ../out/abi-lock/native-abi.lock $lock; then
    [ -f $before ] && echo "$(diff $before $lock | grep -c '^[<>]') lines changed"
else
    grep -E " error " ../out/lock.log | sort -u | cut -c1-240 | head; [ -f $before ] && mv $before $lock; exit 1
fi
