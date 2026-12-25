#include <stdio.h>
int probe_noop(int); long long probe_gc(int);
int main(void) { printf("static link: %d, gc %lld\n", probe_noop(1), probe_gc(5)); return 0; }
