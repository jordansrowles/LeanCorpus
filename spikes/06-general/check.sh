#!/usr/bin/env bash
# Run after publishing Zoo. Optional paths allow testing an isolated publish.
set -euo pipefail
cd "$(dirname "$0")/.."
abi=${1:-out/abi-zoo}
library=${2:-out/zoo/zoonative.so}
gcc -std=c11 -Wall -Wextra -Werror -pedantic -I"$abi" 06-general/contracts.c \
    "$(realpath "$library")" -Wl,-rpath,"$(dirname "$(realpath "$library")")" -o "$abi/contracts"
"$abi/contracts"
printf '#include "zoo.h"\n' | g++ -std=c++17 -Wall -Wextra -Werror -pedantic -I"$abi" -x c++ -fsyntax-only -
python3 06-general/test.py "$library"
