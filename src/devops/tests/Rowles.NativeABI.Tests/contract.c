#include "lines.h"
#include <stdio.h>

int main(void) {
    int32_t major, minor, patch;
    lines_buffer hash, version;
    if (lines_abi_version(&major, &minor, &patch, NULL)) return 1;
    if (lines_abi_contract_hash(&hash, NULL)) return 2;
    if (lines_library_version(&version, NULL)) return 3;
    printf("%d.%d.%d ", major, minor, patch);
    fwrite(hash.data, 1, hash.len, stdout);
    putchar(' ');
    fwrite(version.data, 1, version.len, stdout);
    if (lines_buffer_free(&hash, NULL)) return 4;
    if (lines_buffer_free(&version, NULL)) return 5;
    return 0;
}
