#define _GNU_SOURCE
#include <dlfcn.h>
#include <pthread.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

typedef int (*fn_i)(int);
typedef void *(*fn_alloc)(void);
typedef void (*fn_free)(void *);
typedef int (*fn_use)(void *);
typedef int (*fn_v)(void);
typedef long long (*fn_gc)(int);
typedef int (*fn_info)(uint8_t *, int);

static void *lib;
static void *sym(const char *n) { void *p = dlsym(lib, n); if (!p) { puts(dlerror()); exit(90); } return p; }
static double now(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec * 1e9 + t.tv_nsec; }
static int threads(void) { int n = 0; char p[64]; snprintf(p, 64, "ls /proc/%d/task | wc -l", getpid()); FILE *f = popen(p, "r"); if (fscanf(f, "%d", &n) != 1) n = -1; pclose(f); return n; }

static void *thread_calls(void *a) { fn_i f = sym("probe_noop"); long s = 0; for (int i = 0; i < 1000; i++) s += f(i); return (void *)s; }
static void *thread_stack(void *a) { fn_i f = sym("probe_stackalloc"); return (void *)(long)f(3); }

int main(int argc, char **argv) {
    const char *t = argv[2];
    lib = dlopen(argv[1], RTLD_NOW | RTLD_LOCAL);
    if (!lib) { puts(dlerror()); return 91; }
    fn_i noop = sym("probe_noop");
    if (!strcmp(t, "stackalloc-first")) { printf("%d\n", ((fn_i)sym("probe_stackalloc"))(3)); }
    else if (!strcmp(t, "stackalloc-second")) { noop(1); printf("%d\n", ((fn_i)sym("probe_stackalloc"))(3)); }
    else if (!strcmp(t, "stackalloc-new-thread")) { noop(1); pthread_t h; pthread_create(&h, 0, thread_stack, 0); void *r; pthread_join(h, &r); printf("%ld\n", (long)r); }
    else if (!strcmp(t, "throw")) { noop(1); ((fn_v)sym("probe_throw"))(); }
    else if (!strcmp(t, "double-free")) { void *h = ((fn_alloc)sym("probe_alloc"))(); fn_free f = sym("probe_free"); f(h); f(h); puts("no error reported"); }
    else if (!strcmp(t, "use-after-free")) { void *h = ((fn_alloc)sym("probe_alloc"))(); ((fn_free)sym("probe_free"))(h); printf("use returned %d\n", ((fn_use)sym("probe_use"))(h)); }
    else if (!strcmp(t, "stale-reuse")) { void *h = ((fn_alloc)sym("probe_alloc"))(); ((fn_free)sym("probe_free"))(h); void *g = ((fn_alloc)sym("probe_alloc"))(); printf("same pointer reused: %s; stale use returned %d\n", h == g ? "yes" : "no", ((fn_use)sym("probe_use"))(h)); }
    else if (!strcmp(t, "wild")) { printf("use returned %d\n", ((fn_use)sym("probe_use"))((void *)0x1234560)); }
    else if (!strcmp(t, "threads")) { pthread_t h[16]; for (int r = 0; r < 20; r++) { for (int i = 0; i < 16; i++) pthread_create(&h[i], 0, thread_calls, 0); for (int i = 0; i < 16; i++) pthread_join(h[i], 0); } printf("320 short threads ok, process threads now %d\n", threads()); }
    else if (!strcmp(t, "dlclose")) { noop(1); int rc = dlclose(lib); lib = dlopen(argv[1], RTLD_NOW | RTLD_NOLOAD); printf("dlclose returned %d, still mapped: %s\n", rc, lib ? "yes" : "no"); if (lib) printf("call after dlclose %d\n", ((fn_i)sym("probe_noop"))(1)); }
    else if (!strcmp(t, "fork-before")) { pid_t p = fork(); if (!p) { alarm(10); printf("child %lld\n", ((fn_gc)sym("probe_gc"))(200)); fflush(stdout); _exit(0); } int s; waitpid(p, &s, 0); printf("child exit %d signal %d\n", WEXITSTATUS(s), WIFSIGNALED(s) ? WTERMSIG(s) : 0); }
    else if (!strcmp(t, "fork-after")) { ((fn_gc)sym("probe_gc"))(200); pid_t p = fork(); if (!p) { alarm(10); printf("child %lld\n", ((fn_gc)sym("probe_gc"))(200)); fflush(stdout); _exit(0); } int s; waitpid(p, &s, 0); printf("child exit %d signal %d\n", WEXITSTATUS(s), WIFSIGNALED(s) ? WTERMSIG(s) : 0); }
    else if (!strcmp(t, "signals")) { struct sigaction b[32], a[32]; for (int i = 1; i < 32; i++) sigaction(i, 0, &b[i]); ((fn_gc)sym("probe_gc"))(10); printf("handlers changed:"); for (int i = 1; i < 32; i++) { sigaction(i, 0, &a[i]); if (a[i].sa_sigaction != b[i].sa_sigaction) printf(" %s", strsignal(i)); } puts(""); }
    else if (!strcmp(t, "two-copies")) { void *l2 = dlopen(argv[3], RTLD_NOW | RTLD_LOCAL); if (!l2) { puts(dlerror()); return 92; } fn_gc g1 = sym("probe_gc"), g2 = dlsym(l2, "probe_gc"); g1(100); int one = threads(); long long r = g2(100); g1(100); printf("both ran (%lld), threads %d then %d\n", r, one, threads()); }
    else if (!strcmp(t, "cost")) { noop(1); int n = 50000000; double s = now(); int v = 0; for (int i = 0; i < n; i++) v = noop(v); printf("call %.2f ns", (now() - s) / n); fn_alloc a = sym("probe_alloc"); fn_free f = sym("probe_free"); n = 5000000; s = now(); for (int i = 0; i < n; i++) f(a()); printf(", handle create+free %.1f ns\n", (now() - s) / n); }
    else if (!strcmp(t, "info")) { double s = now(); noop(1); double e = now(); uint8_t b[256]; int n = ((fn_info)sym("probe_info"))(b, 255); b[n] = 0; printf("%s; first call %.2f ms; threads %d\n", b, (e - s) / 1e6, threads()); }
    fflush(stdout);
    return 0;
}
