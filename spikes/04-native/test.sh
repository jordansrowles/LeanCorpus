#!/bin/bash
# test.sh <variant>...: runs the C, Python, Java and fork tests against published variants, all at the same time.
cd "$(dirname "$0")"; java=/usr/lib/jvm/java-25-openjdk-amd64/bin/java
one() {
    local v=$1 out=../out so; so=$(realpath $out/native-$v/*leancorpus.so) || return 1
    local t; t=$(mktemp -d -p "$(realpath $out)" test-XXXX)
    for lang in "gcc -std=c11" "g++ -std=c++17 -x c++"; do echo '#include "leancorpus.h"' > $t/h.c; $lang -Wall -Wextra -pedantic -Werror -I$out/abi-$v -fsyntax-only $t/h.c || echo "$v header FAILED: $lang"; done
    gcc -std=c11 -O1 -Wall -Wextra -Werror -pthread -I$out/abi-$v tests/smoke.c -o $t/smoke $so -Wl,-rpath,$(dirname $so) || { echo "$v C FAILED to build"; return 1; }
    run() { local n=$1; shift; "$@" > $t/$n.log 2>&1; local rc=$?; echo "$v $n rc=$rc: $(tail -1 $t/$n.log | cut -c1-150)"; return $rc; }
    gcc -std=c11 -O1 -Wall -Wextra -Werror -pthread -I$out/abi-$v tests/lifetime.c -o $t/lifetime $so -Wl,-rpath,$(dirname $so) || { echo "$v lifetime FAILED to build"; return 1; }
    mkdir $t/ix-life; run lifetime timeout 100 $t/lifetime $t/ix-life & run c timeout 100 $t/smoke $t/ix-c & { run python timeout 100 python3 tests/smoke.py $so $t/ix-py && run fork timeout 100 python3 tests/fork.py $so $t/ix-py; } & run java timeout 100 $java --enable-native-access=ALL-UNNAMED tests/Smoke.java $so $t/ix-java &
    local bad=0 j; for j in $(jobs -p); do wait $j || bad=1; done
    [ $bad = 0 ] && rm -rf $t; return $bad
}
bad=0; for v in "$@"; do one $v & done; for j in $(jobs -p); do wait $j || bad=1; done; exit $bad
