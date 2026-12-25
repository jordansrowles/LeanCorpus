import java.lang.foreign.*;
import java.lang.invoke.MethodHandle;
import static java.lang.foreign.ValueLayout.*;

/** Uses the library from Java's foreign function API, then checks that the JVM's own signal use still works. */
public class Smoke {
    static final Linker LINKER = Linker.nativeLinker();
    static SymbolLookup lib;
    static MethodHandle fn(String name, MemoryLayout... args) { return LINKER.downcallHandle(lib.find(name).orElseThrow(), FunctionDescriptor.of(JAVA_INT, args)); }
    static void ok(Object status) { if ((int) status != 0) throw new IllegalStateException("status " + status); }
    static class Box { int v = 1; }
    static int read(Box b) { return b.v; }

    public static void main(String[] a) throws Throwable {
        try (Arena arena = Arena.ofConfined()) {
            lib = SymbolLookup.libraryLookup(java.nio.file.Path.of(a[0]), Arena.global());
            MemorySegment out = arena.allocate(ADDRESS), count = arena.allocate(JAVA_LONG), nil = MemorySegment.NULL;
            ok(fn("lc_open_options_new", ADDRESS, ADDRESS).invoke(out, nil)); MemorySegment options = out.get(ADDRESS, 0);
            ok(fn("lc_open_options_set_creation", ADDRESS, JAVA_INT, ADDRESS).invoke(options, 2, nil));
            ok(fn("lc_index_open", ADDRESS, JAVA_LONG, ADDRESS, ADDRESS, ADDRESS).invoke(arena.allocateFrom(a[1]), -1L, options, out, nil)); MemorySegment index = out.get(ADDRESS, 0);
            StringBuilder sb = new StringBuilder(); for (int i = 0; i < 5000; i++) sb.append("{\"kind\":\"java\"}\n");
            MemorySegment json = arena.allocateFrom(sb.toString());
            ok(fn("lc_index_add_json_lines", ADDRESS, ADDRESS, JAVA_LONG, ADDRESS, ADDRESS, ADDRESS).invoke(index, json, json.byteSize() - 1, nil, count, nil));
            ok(fn("lc_index_commit", ADDRESS, JAVA_BOOLEAN, ADDRESS).invoke(index, true, nil));
            ok(fn("lc_index_acquire_searcher", ADDRESS, ADDRESS, ADDRESS).invoke(index, out, nil)); MemorySegment searcher = out.get(ADDRESS, 0);
            ok(fn("lc_term_query_new", ADDRESS, JAVA_LONG, ADDRESS, JAVA_LONG, ADDRESS, ADDRESS).invoke(arena.allocateFrom("kind"), -1L, arena.allocateFrom("java"), -1L, out, nil)); MemorySegment query = out.get(ADDRESS, 0);
            MethodHandle search = fn("lc_searcher_count", ADDRESS, ADDRESS, ADDRESS, ADDRESS);
            // Implicit null checks, garbage collections and searches together: each runtime must pass on faults that are not its own.
            Box box = new Box(); long sum = 0; int caught = 0;
            for (int i = 0; i < 3_000_000; i++) sum += read(box);
            for (int i = 0; i < 20_000; i++) {
                ok((int) search.invokeExact(searcher, query, count, nil));
                if (count.get(JAVA_INT, 0) != 5000) throw new IllegalStateException("hits " + count.get(JAVA_INT, 0));
                if (i % 100 == 0) { try { sum += read(null); } catch (NullPointerException e) { caught++; } }
                if (i % 5000 == 0) System.gc();
            }
            Thread[] threads = new Thread[64]; int[] bad = new int[1];
            for (int t = 0; t < threads.length; t++) (threads[t] = Thread.ofVirtual().unstarted(() -> { try (Arena own = Arena.ofConfined()) { MemorySegment n = own.allocate(JAVA_INT); for (int i = 0; i < 200; i++) { ok((int) search.invokeExact(searcher, query, n, MemorySegment.NULL)); if (n.get(JAVA_INT, 0) != 5000) bad[0]++; } } catch (Throwable e) { bad[0]++; } })).start();
            for (Thread t : threads) t.join();
            MethodHandle free = fn("lc_free", ADDRESS, ADDRESS);
            for (MemorySegment h : new MemorySegment[]{query, searcher, options}) ok(free.invoke(h, nil));
            ok(fn("lc_index_close", ADDRESS, JAVA_INT, ADDRESS).invoke(index, -1, nil));
            System.out.println("java ok, null pointer exceptions caught " + caught + ", failed virtual threads " + bad[0]);
        }
    }
}
