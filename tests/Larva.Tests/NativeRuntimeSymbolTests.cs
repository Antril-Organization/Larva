using System.Runtime.InteropServices;
using Larva.Native;

namespace Larva.Tests;

/// <summary>
/// The in-process runtime called as compiled code calls it, by its symbols (<see cref="NativeRuntime.Symbols"/>): what
/// no program of the other suites reaches. Handles to collected objects, a program's own collector, misuse that is
/// counted rather than fatal, atomics, and the soft-float routines LLVM's code calls for f16 and f128.
/// </summary>
[Collection(nameof(NativeRuntimeAlone))]
public sealed unsafe class NativeRuntimeSymbolTests : CheckedTest
{
    public NativeRuntimeSymbolTests()
    {
        InProcess.RequireWindows();
        NativeRuntime.Reset();
    }

    public override void Dispose()
    {
        if (OperatingSystem.IsWindows())
            NativeRuntime.Reset();
        base.Dispose();
    }

    private static nint Symbol(string name) => NativeRuntime.Symbols[name];

    private static void* GcNew(long size) => ((delegate* unmanaged<long, long, void*>)Symbol("larva_gc_new"))(size, 8);

    /// <summary>
    /// A handle keeps a collected object alive and gives it back; a freed slot is used again under a new generation, so
    /// the old handle is not the new one; the null object and the null handle are each other's.
    /// </summary>
    [Fact]
    public void Handles_hold_objects_and_reuse_their_slots()
    {
        var make = (delegate* unmanaged<void*, ulong>)Symbol("larva_handle_new");
        var get = (delegate* unmanaged<ulong, void*>)Symbol("larva_handle_get");
        var free = (delegate* unmanaged<ulong, void>)Symbol("larva_handle_free");
        var count = (delegate* unmanaged<long>)Symbol("larva_handle_count");
        Check("no object, no handle", make(null) == 0 && get(0) == null && count() == 0);
        free(0);
        Check("freeing the null handle does nothing", count() == 0 && NativeRuntime.Errors == 0);

        void* first = GcNew(16), second = GcNew(16);
        ulong a = make(first), b = make(second);
        Check("two handles", a != 0 && b != 0 && a != b && count() == 2 && NativeRuntime.HandleCount == 2, $"{a:x} {b:x} {count()}");
        Check("each gives its object", get(a) == first && get(b) == second);
        NativeRuntime.Collect();
        Check("a held object survives a collection from the host", NativeRuntime.LiveGc == 2 && get(a) == first, $"live {NativeRuntime.LiveGc}");
        free(a);
        Check("one handle left", count() == 1 && get(b) == second);
        ulong c = make(second);
        Check("the freed slot is used again, under a new generation", (uint)c == (uint)a && c != a && get(c) == second && count() == 2, $"{a:x} → {c:x}");
        free(b);
        free(c);
        NativeRuntime.Collect();
        Check("with no handle left, both objects are garbage", count() == 0 && NativeRuntime.LiveGc == 0 && NativeRuntime.Errors == 0, $"live {NativeRuntime.LiveGc}, errors {NativeRuntime.Errors}");

        // A handle to memory the runtime did not allocate is held too (nothing to retain).
        long outside = 5;
        ulong foreign = make(&outside);
        Check("a foreign pointer is held as it is", get(foreign) == &outside && NativeRuntime.Retains == 3, $"retains {NativeRuntime.Retains}");
        free(foreign);
        Check("and given up", count() == 0 && NativeRuntime.Errors == 0);
    }

    /// <summary>Entering and leaving the runtime from foreign threads is counted; leaving without having entered is an error, not a crash.</summary>
    [Fact]
    public void Runtime_entries_are_counted()
    {
        var enter = (delegate* unmanaged<void>)Symbol("larva_runtime_enter");
        var leave = (delegate* unmanaged<void>)Symbol("larva_runtime_leave");
        var detach = (delegate* unmanaged<void>)Symbol("larva_thread_detach");
        detach();
        leave();
        Check("leaving without entering is an error", NativeRuntime.Errors == 1, NativeRuntime.Errors.ToString());
        enter();
        enter();
        leave();
        leave();
        Check("balanced entries are not", NativeRuntime.Errors == 1, NativeRuntime.Errors.ToString());
        enter();
        detach();
        leave();
        Check("a detached thread has left", NativeRuntime.Errors == 2, NativeRuntime.Errors.ToString());

        // In process nothing is loaded at run time: a class is in a range by its own id, and there are no plugins.
        var classIs = (delegate* unmanaged<int, int, int, long>)Symbol("larva_class_is");
        Check("class ids: [low, high)", classIs(5, 3, 8) == 1 && classIs(3, 3, 8) == 1 && classIs(8, 3, 8) == 0 && classIs(2, 3, 8) == 0);
        ((delegate* unmanaged<void*, void>)Symbol("larva_ids_publish"))(null);
        Check("ids are not resolved, plugins not loaded", ((delegate* unmanaged<void*, void*, long>)Symbol("larva_ids_resolve"))(null, null) == 3
            && ((delegate* unmanaged<void*, long>)Symbol("larva_plugin_load"))(null) == 1);
    }

    /// <summary>What a correct program never does is counted in <see cref="NativeRuntime.Errors"/> and otherwise ignored.</summary>
    [Fact]
    public void Misuse_is_counted()
    {
        long outside = 0;
        var free = (delegate* unmanaged<void*, void>)Symbol("larva_free");
        var retain = (delegate* unmanaged<void*, void>)Symbol("larva_gc_retain");
        var release = (delegate* unmanaged<void*, void>)Symbol("larva_gc_release");
        var dead = (delegate* unmanaged<void*, void>)Symbol("larva_rc_dead");
        free(null);
        retain(null);
        release(null);
        Check("null is nobody's", NativeRuntime.Errors == 0);
        free(&outside);
        Check("freeing what was not allocated", NativeRuntime.Errors == 1, NativeRuntime.Errors.ToString());
        void* collected = GcNew(8);
        free(collected);
        Check("freeing a collected object as a box", NativeRuntime.Errors == 2 && NativeRuntime.LiveGc == 0, $"{NativeRuntime.Errors}, live {NativeRuntime.LiveGc}");
        retain(&outside);
        release(&outside);
        dead(&outside);
        Check("counting what is not an object", NativeRuntime.Errors == 5 && NativeRuntime.Retains == 0 && NativeRuntime.Releases == 0, NativeRuntime.Errors.ToString());

        void* box = ((delegate* unmanaged<long, long, void*>)Symbol("larva_alloc"))(24, 8);
        free(box);
        free(box);
        Check("a double free", NativeRuntime.Errors == 6 && NativeRuntime.Frees == 1 && NativeRuntime.LiveHeap == 0, $"{NativeRuntime.Errors}, frees {NativeRuntime.Frees}");

        var enter = (delegate* unmanaged<int, void>)Symbol("larva_region_enter");
        var exit = (delegate* unmanaged<int, void>)Symbol("larva_region_exit");
        var depth = (delegate* unmanaged<int>)Symbol("larva_region_depth");
        exit(3);
        Check("leaving a region that was not entered", NativeRuntime.Errors == 7 && depth() == 0, NativeRuntime.Errors.ToString());
        enter(1);
        enter(2);
        void* inner = GcNew(8);
        exit(1);
        Check("leaving another region than the innermost", NativeRuntime.Errors == 8 && depth() == 1 && NativeRuntime.LiveGc == 1, $"{NativeRuntime.Errors}, depth {depth()}");
        ((delegate* unmanaged<int, void>)Symbol("larva_region_unwind"))(0);
        Check("unwinding closes what is open", depth() == 0);
        _ = inner;

        // The barrier of a generational collector: this one needs none, and only counts the calls.
        ((delegate* unmanaged<void*, void*, long, void>)Symbol("larva_gc_wb"))(&outside, &outside, 8);
        Check("write barriers are counted", NativeRuntime.Barriers == 1, NativeRuntime.Barriers.ToString());

        Check("joining a thread that never was is done at once", ((delegate* unmanaged<long, long, long>)Symbol("larva_thread_join"))(987654, 0) == 1);
    }

    /// <summary>A reference count kept in the object's header: the last release frees it, running its finalizer first; pins are counted by depth.</summary>
    [Fact]
    public void Counts_pins_and_finalizers()
    {
        var retain = (delegate* unmanaged<void*, void>)Symbol("larva_gc_retain");
        var release = (delegate* unmanaged<void*, void>)Symbol("larva_gc_release");
        var finalizer = (delegate* unmanaged<void*, void*, void>)Symbol("larva_gc_finalizer");
        var pin = (delegate* unmanaged<void*, void>)Symbol("larva_pin");
        var unpin = (delegate* unmanaged<void*, void>)Symbol("larva_unpin");
        finalized = 0;
        void* counted = GcNew(16);
        finalizer(counted, (delegate* unmanaged<void*, void>)&Finalizer);
        finalizer(null, (delegate* unmanaged<void*, void>)&Finalizer);
        finalizer(counted, null);
        retain(counted);
        release(counted);
        Check("still alive with one reference", NativeRuntime.LiveGc == 1 && finalized == 0);
        release(counted);
        Check("the last release runs the finalizer and frees it", NativeRuntime.LiveGc == 0 && finalized == 1 && NativeRuntime.Finalized == 1 && NativeRuntime.Errors == 0,
            $"live {NativeRuntime.LiveGc}, finalized {finalized}");

        // An object of a domain that does not count (bit 0x40 of its header's domain byte): retains and releases pass it by.
        var newIn = (delegate* unmanaged<long, long, long, void*>)Symbol("larva_gc_new_in");
        var domain = (delegate* unmanaged<void*, long>)Symbol("larva_gc_domain");
        void* uncounted = newIn(16, 8, 0x40 | 3), inDomain = newIn(16, 8, 2);
        Check("the header records the domain", domain(uncounted) == 3 && domain(inDomain) == 2 && domain(null) == 0, $"{domain(uncounted)} {domain(inDomain)}");
        int retains = NativeRuntime.Retains, releases = NativeRuntime.Releases;
        retain(uncounted);
        release(uncounted);
        release(uncounted);
        Check("an uncounted object is not counted, nor freed by a release", NativeRuntime.Retains == retains && NativeRuntime.Releases == releases && NativeRuntime.LiveGc == 2 && NativeRuntime.Errors == 0,
            $"retains {NativeRuntime.Retains}, releases {NativeRuntime.Releases}, live {NativeRuntime.LiveGc}");
        release(inDomain);
        NativeRuntime.Collect();
        Check("the collector takes it", NativeRuntime.LiveGc == 0, $"live {NativeRuntime.LiveGc}");
        int collectionsBefore = NativeRuntime.Collections, collectedBefore = NativeRuntime.Collected;

        // The tracing collector: an unreachable object with a finalizer survives the collection that finds it (the
        // finalizer runs after the sweep) and is freed by the next.
        void* traced = GcNew(16), other = GcNew(16);
        finalizer(traced, (delegate* unmanaged<void*, void>)&Finalizer);
        pin(other);
        pin(other);
        pin(traced);
        Check("three pins on two objects", NativeRuntime.Pinned == 3 && NativeRuntime.MaxPinned == 3 && NativeRuntime.Pins == 3, $"{NativeRuntime.Pinned} {NativeRuntime.MaxPinned}");
        unpin(traced);
        unpin(other);
        unpin(null);
        Check("one left", NativeRuntime.Pinned == 1, NativeRuntime.Pinned.ToString());
        NativeRuntime.Collect();
        Check("the pinned object and the one being finalized survive", NativeRuntime.LiveGc == 2 && finalized == 2 && NativeRuntime.Collections == collectionsBefore + 1, $"live {NativeRuntime.LiveGc}, finalized {finalized}");
        unpin(other);
        NativeRuntime.Collect();
        Check("then both are garbage", NativeRuntime.LiveGc == 0 && finalized == 2 && NativeRuntime.Collected == collectedBefore + 2 && NativeRuntime.Pinned == 0, $"live {NativeRuntime.LiveGc}, collected {NativeRuntime.Collected}");
        NativeRuntime.UnregisterCode(-12345);
        Check("unregistering code that was never registered does nothing", NativeRuntime.Errors == 0);
    }

    private static int finalized, allocated, released, polled, pollAnswer;
    private static long polledSince, polledLive;

    [UnmanagedCallersOnly]
    private static void Finalizer(void* dead) => finalized++;

    [UnmanagedCallersOnly]
    private static void* CustomAllocate(ulong bytes)
    {
        allocated++;
        return NativeMemory.AlignedAlloc((nuint)bytes, 16);
    }

    [UnmanagedCallersOnly]
    private static void CustomRelease(void* block)
    {
        released++;
        NativeMemory.AlignedFree(block);
    }

    [UnmanagedCallersOnly]
    private static int CustomPoll(long sinceCollection, long live)
    {
        polled++;
        (polledSince, polledLive) = (sinceCollection, live);
        return pollAnswer;
    }

    /// <summary>
    /// A program's own collector (<c>gc.custom</c>): objects' memory comes from its allocator and goes back to its release
    /// function (after the sweep, when a collection frees them), and its poll function decides when to collect: asked at
    /// a safepoint, and again only once something was allocated since its last "no".
    /// </summary>
    [Fact]
    public void A_programs_own_collector_allocates_releases_and_decides()
    {
        allocated = released = polled = pollAnswer = 0;
        var custom = (delegate* unmanaged<void*, void*, void*, void>)Symbol("larva_gc_custom");
        var release = (delegate* unmanaged<void*, void>)Symbol("larva_gc_release");
        var poll = (delegate* unmanaged<void>)Symbol("larva_poll");
        void* before = GcNew(16);
        custom((delegate* unmanaged<ulong, void*>)&CustomAllocate, (delegate* unmanaged<void*, void>)&CustomRelease, (delegate* unmanaged<long, long, int>)&CustomPoll);
        void* first = GcNew(16), second = GcNew(24);
        Check("objects come from the program's allocator", allocated == 2 && NativeRuntime.LiveGc == 3, $"allocated {allocated}");
        *(long*)first = 42;
        Check("their memory is the program's to use", *(long*)first == 42 && *(long*)second == 0);

        release(first);
        Check("a count that reaches 0 gives the memory back at once", released == 1 && NativeRuntime.LiveGc == 2, $"released {released}");
        release(before);
        Check("an object made before the collector was installed is the runtime's", released == 1 && NativeRuntime.LiveGc == 1, $"released {released}");

        poll();
        Check("a safepoint asks the program: 2 allocated since the last collection, 1 alive", polled == 1 && polledSince == 3 && polledLive == 1 && NativeRuntime.Collections == 0,
            $"polled {polled}, since {polledSince}, live {polledLive}");
        poll();
        poll();
        Check("it is not asked again until something is allocated", polled == 1 && NativeRuntime.Polls == 3, $"polled {polled}");
        void* third = GcNew(8);
        pollAnswer = 1;
        poll();
        Check("asked again, it says yes: a collection runs", polled == 2 && polledSince == 4 && NativeRuntime.Collections == 1, $"polled {polled}, collections {NativeRuntime.Collections}");
        Check("what the collection freed went back to the program, after the sweep", released == 3 && NativeRuntime.LiveGc == 0 && NativeRuntime.Errors == 0, $"released {released}, live {NativeRuntime.LiveGc}");
        _ = third;

        // The collector removed: its blocks stay where they are (the program's to free), and new objects are the runtime's.
        void* kept = GcNew(8);
        custom(null, null, null);
        void* own = GcNew(8);
        Check("no more allocations through it", allocated == 4, allocated.ToString());
        release(kept);
        release(own);
        Check("nothing is released through a collector that is gone", released == 3 && NativeRuntime.LiveGc == 0, $"released {released}");
        NativeMemory.AlignedFree((byte*)kept - 16);
    }

    /// <summary>The atomics the x86-64 back end calls: load, store, add and exchange (each returns the old value), compare-and-swap.</summary>
    [Fact]
    public void Atomics_read_and_write()
    {
        long wide = 5;
        int narrow = 7;
        Check("load", ((delegate* unmanaged<long*, long>)Symbol("larva_atomic_load_i64"))(&wide) == 5 && ((delegate* unmanaged<int*, int>)Symbol("larva_atomic_load_i32"))(&narrow) == 7);
        ((delegate* unmanaged<long*, long, void>)Symbol("larva_atomic_store_i64"))(&wide, long.MinValue + 1);
        ((delegate* unmanaged<int*, int, void>)Symbol("larva_atomic_store_i32"))(&narrow, -9);
        Check("store", wide == long.MinValue + 1 && narrow == -9);
        Check("add gives the old value", ((delegate* unmanaged<long*, long, long>)Symbol("larva_atomic_add_i64"))(&wide, 10) == long.MinValue + 1 && wide == long.MinValue + 11
            && ((delegate* unmanaged<int*, int, int>)Symbol("larva_atomic_add_i32"))(&narrow, 10) == -9 && narrow == 1);
        Check("exchange gives the old value", ((delegate* unmanaged<long*, long, long>)Symbol("larva_atomic_xchg_i64"))(&wide, 3) == long.MinValue + 11 && wide == 3
            && ((delegate* unmanaged<int*, int, int>)Symbol("larva_atomic_xchg_i32"))(&narrow, 4) == 1 && narrow == 4);
        var cas64 = (delegate* unmanaged<long*, long, long, long>)Symbol("larva_atomic_cas_i64");
        var cas32 = (delegate* unmanaged<int*, int, int, int>)Symbol("larva_atomic_cas_i32");
        Check("compare-and-swap: only when the expected value is there", cas64(&wide, 9, 100) == 3 && wide == 3 && cas64(&wide, 3, 100) == 3 && wide == 100
            && cas32(&narrow, 9, 50) == 4 && narrow == 4 && cas32(&narrow, 4, 50) == 4 && narrow == 50);
    }

    private static float HalfRegister(Half value) => BitConverter.UInt32BitsToSingle(BitConverter.HalfToUInt16Bits(value));

    private static Half HalfOf(float register) => BitConverter.UInt16BitsToHalf((ushort)BitConverter.SingleToUInt32Bits(register));

    /// <summary>
    /// compiler-rt's routines for f16 (a half travels in the low 16 bits of an XMM register): extensions are exact,
    /// truncations round to nearest even and overflow to infinity.
    /// </summary>
    [Fact]
    public void Half_conversion_routines_follow_compiler_rt()
    {
        var symbols = NativeRuntime.SoftFloatSymbols;
        Half[] halves = [(Half)0f, (Half)(-0f), (Half)1.5f, (Half)(-2.25f), Half.MaxValue, Half.MinValue, Half.Epsilon, Half.PositiveInfinity, Half.NegativeInfinity, Half.NaN];
        foreach (string name in new[] { "__extendhfsf2", "__gnu_h2f_ieee" })
        {
            var extend = (delegate* unmanaged<float, float>)symbols[name];
            Check($"{name} is exact", halves.All(h => extend(HalfRegister(h)).Equals((float)h)));
        }
        var toDouble = (delegate* unmanaged<float, double>)symbols["__extendhfdf2"];
        Check("__extendhfdf2 is exact", halves.All(h => toDouble(HalfRegister(h)).Equals((double)h)));
        float[] singles = [0f, -0f, 1.5f, 0.1f, -0.1f, 65504f, 65519.99f, 65520f, 1e10f, -1e10f, 1e-10f, float.PositiveInfinity, float.NaN, 1.00048828125f, 1.000732421875f];
        foreach (string name in new[] { "__truncsfhf2", "__gnu_f2h_ieee" })
        {
            var truncate = (delegate* unmanaged<float, float>)symbols[name];
            Check($"{name} rounds to the nearest half", singles.All(s => HalfOf(truncate(s)).Equals((Half)s)), string.Join(" ", singles.Where(s => !HalfOf(truncate(s)).Equals((Half)s))));
        }
        var fromDouble = (delegate* unmanaged<double, float>)symbols["__truncdfhf2"];
        Check("__truncdfhf2 rounds to the nearest half", singles.All(s => HalfOf(fromDouble(s)).Equals((Half)(double)s)) && HalfOf(fromDouble(1e300)).Equals(Half.PositiveInfinity));
        Check("65520 is past the largest half: infinity", Half.IsPositiveInfinity(HalfOf(fromDouble(65520.0))) && HalfOf(fromDouble(65519.99)).Equals(Half.MaxValue));
    }

    /// <summary>A quad's bits from a double (exact: sign, exponent rebiased, the 52 fraction bits at the top of the 112).</summary>
    private static UInt128 Quad(double value)
    {
        ulong bits = BitConverter.DoubleToUInt64Bits(value);
        UInt128 sign = (UInt128)(bits >> 63) << 127;
        int exponent = (int)(bits >> 52 & 0x7FF);
        UInt128 fraction = (UInt128)(bits & 0xF_FFFF_FFFF_FFFF) << 60;
        if (exponent == 0 && fraction == 0)
            return sign;
        return sign | (UInt128)(exponent == 0x7FF ? 0x7FFF : exponent - 1023 + 16383) << 112 | fraction;
    }

    /// <summary>
    /// compiler-rt's f128 comparisons on the IEEE bits: -1, 0 or 1 by order (with -0 equal to +0), and with a NaN the
    /// value that makes each comparison false (1 for ==, &lt; and &lt;=; -1 for &gt; and &gt;=).
    /// </summary>
    [Fact]
    public void Quad_comparison_routines_follow_compiler_rt()
    {
        var symbols = NativeRuntime.SoftFloatSymbols;
        double[] values = [0.0, -0.0, 1.5, -1.5, 2.0, -2.0, 1e300, -1e300, double.PositiveInfinity, double.NegativeInfinity, double.NaN];
        int wrong = 0;
        string first = "";
        foreach (double x in values)
        {
            foreach (double y in values)
            {
                UInt128 a = Quad(x), b = Quad(y);
                bool unordered = double.IsNaN(x) || double.IsNaN(y);
                int order = unordered ? 0 : x.CompareTo(y) is var c && x == y ? 0 : Math.Sign(x.CompareTo(y));
                foreach (string name in new[] { "__eqtf2", "__netf2", "__lttf2", "__letf2", "__cmptf2", "__gttf2", "__getf2", "__unordtf2" })
                {
                    int got = ((delegate* unmanaged<UInt128*, UInt128*, int>)symbols[name])(&a, &b);
                    int expected = name == "__unordtf2" ? (unordered ? 1 : 0) : unordered ? (name is "__gttf2" or "__getf2" ? -1 : 1) : order;
                    if (got != expected && wrong++ == 0)
                        first = $"{name}({x}, {y}) = {got}, not {expected}";
                }
            }
        }
        Check("every routine orders every pair as compiler-rt does", wrong == 0, $"{wrong} differ; {first}");
        UInt128 one = Quad(1.0), next = one + 1;
        Check("the low bits count: 1 < the quad after 1", ((delegate* unmanaged<UInt128*, UInt128*, int>)symbols["__lttf2"])(&one, &next) == -1
            && ((delegate* unmanaged<UInt128*, UInt128*, int>)symbols["__gttf2"])(&next, &one) == 1);
    }

    /// <summary>The wide-integer routines: a zero divisor is a panic in compiled code (not tried here); shifts take their count modulo the width.</summary>
    [Fact]
    public void Wide_integer_routines_divide_and_shift()
    {
        var limbs = stackalloc ulong[12];
        ulong* a = limbs, b = limbs + 4, r = limbs + 8;
        void Set(ulong* at, UInt128 value) { at[0] = (ulong)value; at[1] = (ulong)(value >> 64); at[2] = at[3] = 0; }
        UInt128 Get() => (UInt128)r[1] << 64 | r[0];
        var big = (UInt128)0x1234_5678_9ABC_DEF0 << 64 | 0x0FED_CBA9_8765_4321;
        Set(a, big);
        Set(b, 1000);
        ((delegate* unmanaged<ulong*, ulong*, ulong*, int, void>)Symbol("larva_wide_udiv"))(a, b, r, 2);
        Check("u128 /", Get() == big / 1000);
        ((delegate* unmanaged<ulong*, ulong*, ulong*, int, void>)Symbol("larva_wide_urem"))(a, b, r, 2);
        Check("u128 %", Get() == big % 1000);
        Set(a, unchecked((UInt128)(Int128)(-1001)));
        ((delegate* unmanaged<ulong*, ulong*, ulong*, int, void>)Symbol("larva_wide_sdiv"))(a, b, r, 2);
        Check("i128 / truncates toward zero", (Int128)Get() == -1);
        ((delegate* unmanaged<ulong*, ulong*, ulong*, int, void>)Symbol("larva_wide_srem"))(a, b, r, 2);
        Check("i128 % has the dividend's sign", (Int128)Get() == -1);
        Set(a, big);
        Set(b, 128 + 4);
        ((delegate* unmanaged<ulong*, ulong*, ulong*, int, void>)Symbol("larva_wide_shl"))(a, b, r, 2);
        Check("u128 << (132 mod 128)", Get() == big << 4);
        ((delegate* unmanaged<ulong*, ulong*, ulong*, int, void>)Symbol("larva_wide_lshr"))(a, b, r, 2);
        Check("u128 >> 4", Get() == big >> 4);
        Set(a, unchecked((UInt128)(Int128)(-256)));
        ((delegate* unmanaged<ulong*, ulong*, ulong*, int, void>)Symbol("larva_wide_ashr"))(a, b, r, 2);
        Check("i128 >> 4 keeps the sign", (Int128)Get() == -16);
    }
}

/// <summary>
/// Tests that read the in-process runtime's counters (allocations since the last collection, polls, collections) and swap
/// its collector: no other test may run compiled code meanwhile, so they run apart from the rest.
/// </summary>
[CollectionDefinition(nameof(NativeRuntimeAlone), DisableParallelization = true)]
public sealed class NativeRuntimeAlone;
