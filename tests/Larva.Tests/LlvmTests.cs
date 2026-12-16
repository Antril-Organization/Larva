using System.Numerics;
using Larva.IR;
using Larva.IR.Analysis;
using Larva.Llvm;
using Larva.Runtime.Vm;
using static Larva.IR.Operand;
using Larva.Native;
using static Larva.Tests.NativePrograms;

namespace Larva.Tests;

/// <summary>Native code through LLVM: the test programs compiled, run with the JIT, and compared with the VM.</summary>
public sealed unsafe class LlvmTests : CheckedTest
{
    // ── Programs from the other suites ─────────────────────────────

    [Fact]
    public void Basic_program_runs_natively_like_the_vm()
    {
        InProcess.RequireWindows();
        var module = BasicProgram.Module();
        using var program = Compile(module);
        using var jit = program.Jit();
        var sum = (delegate* unmanaged<int, int>)jit.Address("sum");
        var main = (delegate* unmanaged<int>)jit.Address("main");
        Check("sum(10) = 45, same as the VM", sum(10) == 45 && Equals(Vm(module).Run("sum", 10), 45L));
        Check("main() = 5 (struct fields, &mut, calls)", main() == 5);
        Check("sum(100000) = 704982704 (i32 wraps like the VM)", sum(100000) == 704982704 && Equals(Vm(module).Run("sum", 100000), 704982704L));
    }

    [Fact]
    public void Generic_programs_run_specialized()
    {
        InProcess.RequireWindows();
        using (var program = Compile(GenericsPrograms.ProgramModule()))
        using (var jit = program.Jit())
            Check("generics main() = 8", ((delegate* unmanaged<int>)jit.Address("main"))() == 8);

        using (var program = Compile(SharedGenericsPrograms.ProgramModule()))
        using (var jit = program.Jit())
            Check("shared-generics main() = size_of<f32> = 4 (specialized natively)", ((delegate* unmanaged<ulong>)jit.Address("main"))() == 4);
    }

    [Fact]
    public void Memory_modes_free_release_and_close_regions()
    {
        InProcess.RequireWindows();
        NativeRuntime.Reset();
        using (var program = Compile(GcPrograms.BoxOnlyModule(), GcConfig.Manual))
        using (var jit = program.Jit())
        {
            Check("boxes() = 3", ((delegate* unmanaged<int>)jit.Address("boxes"))() == 3);
            ((delegate* unmanaged<void>)jit.Address("take"))();
            Check("raw() = 5", ((delegate* unmanaged<int>)jit.Address("raw"))() == 5);
            Check("every box freed, no double frees", NativeRuntime.LiveHeap == 0 && NativeRuntime.Errors == 0 && NativeRuntime.Frees == NativeRuntime.Allocations,
                $"allocations {NativeRuntime.Allocations}, frees {NativeRuntime.Frees}, errors {NativeRuntime.Errors}");
        }

        // fn maybe_give(c: bool): the box moves to give() on one path only — drop flags decide at run time.
        NativeRuntime.Reset();
        using (var program = Compile(MaybeGive(), GcConfig.Manual))
        using (var jit = program.Jit())
        {
            var maybeGive = (delegate* unmanaged<int, void>)jit.Address("maybe_give_int");
            maybeGive(1);
            maybeGive(0);
            Check("drop flags: freed exactly once on both paths", NativeRuntime.LiveHeap == 0 && NativeRuntime.Errors == 0 && NativeRuntime.Frees == 2,
                $"frees {NativeRuntime.Frees}, errors {NativeRuntime.Errors}");
        }

        NativeRuntime.Reset();
        using (var program = Compile(RcProgram(), GcConfig.RefCount))
        using (var jit = program.Jit())
        {
            Check("RC: rc_main() = 7", ((delegate* unmanaged<int>)jit.Address("rc_main"))() == 7);
            Check("RC: every handle released", NativeRuntime.LiveGc == 0 && NativeRuntime.Errors == 0,
                $"live {NativeRuntime.LiveGc}, retains {NativeRuntime.Retains}, releases {NativeRuntime.Releases}");
        }

        NativeRuntime.Reset();
        using (var program = Compile(RegionProgram(), GcConfig.Arena))
        using (var jit = program.Jit())
        {
            Check("arena: in_region() = 4", ((delegate* unmanaged<int>)jit.Address("in_region"))() == 4);
            Check("arena: region exit freed its objects", NativeRuntime.LiveGc == 0 && NativeRuntime.Frees == 1);
        }
    }

    /// <summary>A store releases the old value after the new one is in place: a finalizer sees the field (or the global) already changed.</summary>
    [Fact]
    public void Reference_counting_stores_before_releasing_the_old_value()
    {
        InProcess.RequireWindows();
        NativeRuntime.Reset();
        using var program = Compile(NativePrograms.RcStoreOrder(), GcConfig.RefCount);
        using var jit = program.Jit();
        int seen = ((delegate* unmanaged<int>)jit.Address("rc_store_order"))();
        Check("RC: the finalizers of an overwritten field and global find the new values (22)", seen == 22, $"seen {seen}");
        Check("RC: no runtime errors", NativeRuntime.Errors == 0, $"errors {NativeRuntime.Errors}");
    }

    [Fact]
    public void Arrays_index_free_and_guard_their_bounds()
    {
        InProcess.RequireWindows();
        NativeRuntime.Reset();
        using (var program = Compile(RuntimeFeaturePrograms.ArrayModule(), GcConfig.Manual))
        using (var jit = program.Jit())
        {
            Check("squares(10) = 285", ((delegate* unmanaged<long, long>)jit.Address("squares"))(10) == 285);
            Check("Len(box [u8; 7]) = 7", ((delegate* unmanaged<long, ulong>)jit.Address("len_of"))(7) == 7);
            Check("array boxes freed", NativeRuntime.LiveHeap == 0 && NativeRuntime.Errors == 0);
            Check("out-of-bounds access is guarded", program.IrText.Contains("larva_panic"));
        }

        NativeRuntime.Reset();
        using (var program = Compile(RuntimeFeaturePrograms.GcArrayModule(), GcConfig.Default))
        using (var jit = program.Jit())
        {
            Check("gc [gc Point; 20] in Default mode = 19", ((delegate* unmanaged<long, long>)jit.Address("gc_array"))(20) == 19);
            // The runtimes' collector is not generational: the barrier the Default mode allows for is empty, so none is called.
            Check("element stores call no write barrier (the collector needs none)", NativeRuntime.Barriers == 0, $"barriers {NativeRuntime.Barriers}");
        }
    }

    [Fact]
    public void Wide_small_and_float_numbers_compute_exactly()
    {
        InProcess.RequireWindows();
        using var program = Compile(NumberProgram());
        using var jit = program.Jit();
        Check("i128: (2^100 + 5) >> 64 = 2^36", ((delegate* unmanaged<long>)jit.Address("wide_high"))() == 1L << 36);
        Check("u8 wraps: 250 + 10 = 4", ((delegate* unmanaged<long>)jit.Address("wrap_u8"))() == 4);
        Check("f16: 1.5 + 1.5 = 3", ((delegate* unmanaged<double>)jit.Address("halves"))() == 3.0);
        Check("f128: 1 + 1 = 2", ((delegate* unmanaged<double>)jit.Address("quad"))() == 2.0);
        var unsignedLess = (delegate* unmanaged<uint, uint, int>)jit.Address("less_u32");
        var signedLess = (delegate* unmanaged<int, int, int>)jit.Address("less_i32");
        Check("comparisons honor signedness", unsignedLess(4_000_000_000, 1) == 0 && signedLess(-5, 1) == 1);
    }

    /// <summary>
    /// LLVM's <c>sdiv</c> / <c>srem</c> leave <c>MIN / -1</c> undefined (a crash at -O0), and its <c>i128</c> division calls
    /// compiler-rt's <c>__divti3</c>, which no executable links: both must compute as the VM does, at every level.
    /// </summary>
    [Fact]
    public void Signed_division_wraps_at_min_and_wide_integers_divide()
    {
        InProcess.RequireWindows();
        var module = DivisionProgram();
        var compiled = Compiler.Compile(module);
        Check("the division program compiles", compiled.Il is not null, string.Join("; ", compiled.TypeErrors.Select(e => e.ToString()).Concat(compiled.Diagnostics.Select(d => d.ToString()))));
        var vm = Vm(module);
        foreach (int level in new[] { 0, 2 })
        {
            using var program = Compile(module, optimize: level);
            using var jit = program.Jit();
            var div32 = (delegate* unmanaged<int, int, int>)jit.Address("div_i32");
            var rem32 = (delegate* unmanaged<int, int, int>)jit.Address("rem_i32");
            var div64 = (delegate* unmanaged<long, long, long>)jit.Address("div_i64");
            var rem64 = (delegate* unmanaged<long, long, long>)jit.Address("rem_i64");
            Check($"O{level}: i32 MIN / -1 wraps to MIN and MIN % -1 is 0, like the VM", div32(int.MinValue, -1) == int.MinValue && rem32(int.MinValue, -1) == 0
                && Equals(vm.Run("div_i32", int.MinValue, -1), (long)int.MinValue) && Equals(vm.Run("rem_i32", int.MinValue, -1), 0L));
            Check($"O{level}: i64 MIN / -1 wraps to MIN and MIN % -1 is 0", div64(long.MinValue, -1) == long.MinValue && rem64(long.MinValue, -1) == 0);
            Check($"O{level}: ordinary signed division is untouched", div32(-7, 2) == -3 && rem32(-7, 2) == -1 && div64(100, -7) == -14 && rem64(100, -7) == 2
                && Equals(vm.Run("div_i64", 100L, -7L), -14L) && Equals(vm.Run("rem_i64", 100L, -7L), 2L));
            var wideDiv = (delegate* unmanaged<long, long>)jit.Address("wide_div");
            var wideRem = (delegate* unmanaged<long, long>)jit.Address("wide_rem");
            var wideMin = (delegate* unmanaged<long, long>)jit.Address("wide_min_div_high");
            Check($"O{level}: i128 (2^100 + 5) / 2^40 = 2^60 and % 2^40 = 5 (the runtime's limb division, no __divti3)",
                wideDiv(1L << 40) == 1L << 60 && wideRem(1L << 40) == 5,
                $"{wideDiv(1L << 40)} {wideRem(1L << 40)}");
            Check($"O{level}: i128 MIN / -1 wraps to MIN (high word), MIN / 1 too", wideMin(-1) == long.MinValue && wideMin(1) == long.MinValue, $"{wideMin(-1)}");
        }
    }

    /// <summary>Reference counting: `==` / `!=` on handles must not retain their operands (nothing would release them).</summary>
    [Fact]
    public void Handle_comparisons_keep_no_reference()
    {
        InProcess.RequireWindows();
        NativeRuntime.Reset();
        using var program = Compile(ComparisonProgram(), GcConfig.RefCount);
        using var jit = program.Jit();
        long k = ((delegate* unmanaged<long, long>)jit.Address("compare"))(1000);
        Check("RC: compare(1000) = 1000 and every compared object died at the end of its pass", k == 1000 && NativeRuntime.LiveGc == 0 && NativeRuntime.Errors == 0,
            $"k {k}, live {NativeRuntime.LiveGc}, retains {NativeRuntime.Retains}, releases {NativeRuntime.Releases}");
    }

    /// <summary>A borrow site inside a loop pins the object once per activation: the previous pass's pin is given back first.</summary>
    [Fact]
    public void Borrow_sites_pin_once_per_activation()
    {
        InProcess.RequireWindows();
        NativeRuntime.Reset();
        using var program = Compile(PinLoopProgram());
        using var jit = program.Jit();
        int y = ((delegate* unmanaged<long, int>)jit.Address("pin_loop"))(5000);
        Check("pin_loop(5000) = 5000 with at most one pin held at a time, none after the return", y == 5000 && NativeRuntime.MaxPinned == 1 && NativeRuntime.Pinned == 0,
            $"y {y}, pins {NativeRuntime.Pins}, most at once {NativeRuntime.MaxPinned}, held {NativeRuntime.Pinned}");
    }

    /// <summary>
    /// Flag exceptions (Linux, WebAssembly): the cleanup takes the exception in flight off the flag while it runs the frame's
    /// destructors (one that throws and catches its own would clear it; one that lets one escape ends the program), and puts
    /// it back before continuing to the caller.
    /// </summary>
    [Fact]
    public void Flag_exception_cleanups_keep_the_exception_in_flight_across_destructors()
    {
        string ir = Ir(MaybeGive(), "x86_64-unknown-linux-gnu", GcConfig.Manual);
        string cleanup = Extract(ir, "cleanup:", null, 60);
        Check("the cleanup saves the exception in flight and clears the flag before the releases", cleanup.Contains("%unwinding.payload = load ptr, ptr @larva_exception")
            && cleanup.Contains("store ptr null, ptr @larva_exception"), cleanup);
        Check("a destructor's escaped exception ends the program (larva_panic 7), else the saved exception is put back",
            ir.Contains("call void @larva_panic(i32 7") && ir.Contains("store ptr %unwinding.payload, ptr @larva_exception") && ir.Contains("store i64 %unwinding.type, ptr @larva_exception_type"), ir);
    }

    [Fact]
    public void A_linked_program_runs_across_modules()
    {
        InProcess.RequireWindows();
        var linked = LinkerPrograms.LinkedProgram();
        var result = LlvmBackend.Compile(linked);
        Check("geom + app compile natively", result.Success, result.ToString());
        if (!result.Success)
            return;
        using var program = result.Program!;
        using var jit = program.Jit();
        Check("app::main() = 7 across modules", ((delegate* unmanaged<int>)jit.Address("app::main"))() == 7);
        Check("& parameters are noalias (from the borrow checker)", Compile(GenericsPrograms.ProgramModule(), optimize: 0).IrText.Contains("noalias"));
    }

    // ── Emission ───────────────────────────────────────────────────

    /// <summary>
    /// Zero-cost exceptions (Windows SEH) against the VM's results. Only paths that end up caught are run: a Larva exception
    /// that escapes into the host is a foreign SEH exception there.
    /// </summary>
    [Fact]
    public void Zero_cost_exceptions_match_the_vm()
    {
        InProcess.RequireWindows();
        var module = RuntimeFeaturePrograms.ExceptionModule();
        var vm = Vm(module);
        NativeRuntime.Reset();
        using (var program = Compile(module))
        {
            Check("no landing pads on calls without handlers or cleanup", !Extract(program.IrText, "define", "@thrower(").Contains("invoke"));
            using var jit = program.Jit();
            var caller = (delegate* unmanaged<int, int>)jit.Address("caller");
            Check("caller(5) = 10, no exception", caller(5) == 10 && Equals(vm.Run("caller", 5), 10L));
            Check("caller(-3) = 3, caught i32 (same as the VM)", caller(-3) == 3 && Equals(vm.Run("caller", -3), 3L));

            var catcher = (delegate* unmanaged<int, int>)jit.Address("catcher");
            Check("catcher(-1) = -1, leaky's box freed by its cleanup pad", catcher(-1) == -1 && NativeRuntime.LiveHeap == 0 && NativeRuntime.Errors == 0,
                $"live {NativeRuntime.LiveHeap}, errors {NativeRuntime.Errors}");
            Check("catcher(1) = 1, normal path frees it too", catcher(1) == 1 && NativeRuntime.LiveHeap == 0);

            Check("resume re-raises to the outer handler: caller2(-4) = 96", ((delegate* unmanaged<int, int>)jit.Address("caller2"))(-4) == 96);
            Check("a box received as argument is freed when the callee unwinds",
                ((delegate* unmanaged<int, int>)jit.Address("owner"))(-1) == -1 && NativeRuntime.LiveHeap == 0 && NativeRuntime.Errors == 0,
                $"live {NativeRuntime.LiveHeap}, errors {NativeRuntime.Errors}");
            Check("catch (e: gc Point) = 9", ((delegate* unmanaged<int>)jit.Address("catch_gc"))() == 9);
            // The thrown gc Point stays until a collection runs (none here: far below the threshold; see Tracing()).
            Check("every exception cell and box freed", NativeRuntime.LiveHeap == 0 && NativeRuntime.Errors == 0 && NativeRuntime.LiveGc == 1,
                $"allocations {NativeRuntime.Allocations}, frees {NativeRuntime.Frees}, live gc {NativeRuntime.LiveGc}, errors {NativeRuntime.Errors}");
        }

        NativeRuntime.Reset();
        using (var program = Compile(RuntimeFeaturePrograms.ArenaExceptionModule(), GcConfig.Arena))
        using (var jit = program.Jit())
        {
            Check("unwinding closes the region it crosses", ((delegate* unmanaged<int>)jit.Address("region_catcher"))() == -1
                && NativeRuntime.LiveGc == 0 && NativeRuntime.Errors == 0, $"live gc {NativeRuntime.LiveGc}, errors {NativeRuntime.Errors}");
        }
    }

    /// <summary>
    /// A caught exception reaches its handler through the handling frame's own slots (<c>llvm.localescape</c> in the frame,
    /// <c>llvm.localrecover</c> in the filter), never a process-wide global: with one, two threads throwing at the same time
    /// each got the other's exception about half the time. Flag exceptions (POSIX) keep the exception in flight per thread;
    /// WebAssembly, without threads, keeps the plain globals its host reads.
    /// </summary>
    [Fact]
    public void Exceptions_travel_through_the_handling_frame_not_globals()
    {
        InProcess.RequireWindows();
        var module = RuntimeFeaturePrograms.ExceptionModule();
        using (var program = Compile(module, optimize: 0))
        {
            string ir = program.IrText;
            Check("no process-wide exception slots", !ir.Contains("larva.eh.payload") && !ir.Contains("larva.eh.type"));
            Check("filters store into the frame they handle for", ir.Contains("@llvm.eh.recoverfp(") && ir.Contains("@llvm.localrecover("));
            Check("a filter is the handling function's own", ir.Contains("@larva.filter.caller."));
            Check("the handling frame escapes its slots", Extract(ir, "define", "@caller(", 200).Contains("@llvm.localescape("));
            using var jit = program.Jit();
            Check("caller(-3) = 3 through the frame's slots", ((delegate* unmanaged<int, int>)jit.Address("caller"))(-3) == 3);
            Check("caller2(-4) = 96: resume re-raises what the frame took", ((delegate* unmanaged<int, int>)jit.Address("caller2"))(-4) == 96);
        }

        string linux = Ir(module, LlvmBackend.LinuxX64);
        Check("Linux: one exception in flight per thread", linux.Contains("thread_local") && linux.Contains("@larva_exception"));
        string wasm = Ir(module, LlvmBackend.Wasm64);
        Check("WebAssembly: the host reads plain globals", !wasm.Contains("thread_local") && wasm.Contains("@larva_exception"));
    }

    /// <summary>Tracing collection with stack maps, under GC stress (a collection at every safepoint).</summary>
    [Fact]
    public void Tracing_gc_finds_roots_through_stack_maps()
    {
        InProcess.RequireWindows();
        foreach (int level in new[] { 0, 2 })
        {
            NativeRuntime.Reset();
            using var program = Compile(TracingProgram(), optimize: level);
            Check($"O{level}: functions with gc slots get a stack map", program.IrText.Contains("llvm.experimental.stackmap") && !program.IrText.Contains(StackMapsMarker));
            using var jit = program.Jit();
            NativeRuntime.StressGc = true;
            long churned = ((delegate* unmanaged<long, long>)jit.Address("churn"))(50);
            Check($"O{level}: churn(50) reclaims its garbage", churned == 50 && NativeRuntime.Collections >= 50 && NativeRuntime.LiveGc <= 1,
                $"collections {NativeRuntime.Collections}, collected {NativeRuntime.Collected}, live {NativeRuntime.LiveGc}");
            int kept = ((delegate* unmanaged<long, int>)jit.Address("keep"))(30);
            Check($"O{level}: keep(30) = 8, the caller's object survives collections inside the callee", kept == 8 && NativeRuntime.Errors == 0,
                $"got {kept}, frames {NativeRuntime.LastFrames}, stack roots {NativeRuntime.LastStackRoots}");
            NativeRuntime.StressGc = false;
            NativeRuntime.Collect();
            Check($"O{level}: after returning, everything is garbage", NativeRuntime.LiveGc == 0 && NativeRuntime.LiveHeap == 0, $"live gc {NativeRuntime.LiveGc}");
        }

        NativeRuntime.Reset();
        using (var program = Compile(RuntimeFeaturePrograms.GcArrayModule()))
        using (var jit = program.Jit())
        {
            NativeRuntime.StressGc = true;
            long last = ((delegate* unmanaged<long, long>)jit.Address("gc_array"))(20);
            NativeRuntime.StressGc = false;
            Check("gc_array(20) = 19 under stress: elements are traced through the array", last == 19 && NativeRuntime.Collections > 0 && NativeRuntime.Collected == 0,
                $"collections {NativeRuntime.Collections}, collected {NativeRuntime.Collected}");
            NativeRuntime.Collect();
            Check("the array and its 20 points are reclaimed afterwards", NativeRuntime.LiveGc == 0 && NativeRuntime.Collected == 21, $"collected {NativeRuntime.Collected}");
        }

        NativeRuntime.Reset();
        using (var program = Compile(RuntimeFeaturePrograms.ExceptionModule()))
        using (var jit = program.Jit())
        {
            NativeRuntime.StressGc = true;
            int caught = ((delegate* unmanaged<int>)jit.Address("catch_gc"))();
            NativeRuntime.StressGc = false;
            Check("catch (e: gc Point) = 9 under stress: the payload cell keeps the object alive in flight", caught == 9 && NativeRuntime.Collections > 0,
                $"got {caught}, collections {NativeRuntime.Collections}");
            NativeRuntime.Collect();
            Check("the caught object is reclaimed afterwards", NativeRuntime.LiveGc == 0 && NativeRuntime.LiveHeap == 0);
        }
        NativeRuntime.Reset();
    }

    private const string StackMapsMarker = "larva.gc.root";

    /// <summary>Bounds-check elimination: the analysis on small loops, then its effect on native code.</summary>
    [Fact]
    public void Bounds_checks_are_eliminated_only_when_proven()
    {
        InProcess.RequireWindows();
        var n = Copy(new Place(1));
        var m = Copy(new Place(2));
        Expect("for i in 0..n { a[i] } with a: [_; n]", Loop(Int(0, IrType.I64), BinaryOp.Lt, n, n), 1);
        Expect("n > i (operands swapped)", Loop(Int(0, IrType.I64), BinaryOp.Gt, n, n, swap: true), 1);
        Expect("constant length 10, i < 10", Loop(Int(0, IrType.I64), BinaryOp.Lt, Int(10, IrType.I64), Int(10, IrType.I64)), 1);
        Expect("kept: i <= n", Loop(Int(0, IrType.I64), BinaryOp.Le, n, n), 0);
        Expect("kept: i starts at -1", Loop(Int(-1, IrType.I64), BinaryOp.Lt, n, n), 0);
        Expect("kept: bound m is not the length n", Loop(Int(0, IrType.I64), BinaryOp.Lt, m, n), 0);
        Expect("kept: constant length 10, i < 11", Loop(Int(0, IrType.I64), BinaryOp.Lt, Int(11, IrType.I64), Int(10, IrType.I64)), 0);
        Expect("kept: n reassigned in the loop", Loop(Int(0, IrType.I64), BinaryOp.Lt, n, n, reassignBound: true), 0);
        Expect("kept: i borrowed mutably", Loop(Int(0, IrType.I64), BinaryOp.Lt, n, n, borrowIndex: true), 0);

        NativeRuntime.Reset();
        using (var program = Compile(RuntimeFeaturePrograms.ArrayModule(), GcConfig.Manual))
        using (var jit = program.Jit())
        {
            string squares = Extract(program.IrText, "define", "@squares(", 200);
            Check("squares: both loops' checks eliminated", program.BoundsChecksEliminated == 2 && !squares.Contains("larva_panic(i32 1"),
                $"{program.BoundsChecksEliminated} eliminated, {program.BoundsChecks} kept");
            Check("oob: the out-of-bounds access keeps its check", Extract(program.IrText, "define", "@oob(", 40).Contains("larva_panic(i32 1"));
            Check("squares(1000) = 332833500 without checks", ((delegate* unmanaged<long, long>)jit.Address("squares"))(1000) == 332833500);
            Check("new arrays reject negative lengths (panic 4)", program.IrText.Contains("larva_panic(i32 4"));
        }
        var all = LlvmBackend.Compile(RuntimeFeaturePrograms.ArrayModule(), new LlvmOptions
        {
            Compilation = CompilationOptions.Default with { Gc = GcConfig.Manual },
            BoundsCheckElimination = false,
        });
        using (var program = all.Program!)
        {
            Check("with elimination off every access is checked", program.BoundsChecksEliminated == 0 && program.BoundsChecks >= 3,
                $"{program.BoundsChecks} checks");
        }
    }

    private void Expect(string name, IrFunction function, int eliminated)
    {
        var analysis = BoundsAnalysis.Run(function, new IrModule([], [function]));
        Check($"BCE {name}: {eliminated} of {analysis.Accesses} eliminated", analysis.Eliminated == eliminated && analysis.Accesses == 1,
            $"{analysis.Eliminated} eliminated");
    }

    /// <summary>fn loop(n: i64, m: i64) -> i64 { a = box [i64; length]; i = start; while i OP bound { a[i] = i; i += 1 } 0 }</summary>
    private static IrFunction Loop(Operand start, BinaryOp op, Operand bound, Operand length,
        bool swap = false, bool reassignBound = false, bool borrowIndex = false)
    {
        var f = new FunctionBuilder("loop", IrType.I64);
        int n = f.Argument(IrType.I64, "n");
        f.Argument(IrType.I64, "m");
        int a = f.Local(IrType.Box(new ArrayType(IrType.I64)), "a", mutable: true);
        int i = f.Local(IrType.I64, "i", mutable: true);
        int c = f.Local(IrType.Bool, "c", mutable: true);
        int r = f.Local(IrType.RefMut(IrType.I64), "r");
        int head = f.NewBlock(), body = f.NewBlock(), exit = f.NewBlock();
        f.Assign(a, Rvalue.NewArray(AllocKind.Box, IrType.I64, length)).Assign(i, start);
        if (borrowIndex)
            f.Assign(r, Rvalue.RefMut(new Place(i)));
        f.Goto(head);
        f.At(head).Assign(c, swap ? Rvalue.Binary(op, bound, Copy(i)) : Rvalue.Binary(op, Copy(i), bound)).If(Copy(c), body, exit);
        f.At(body).Assign(new Place(a).Deref().Index(i), Copy(i));
        if (reassignBound)
            f.Assign(n, Rvalue.Binary(BinaryOp.Add, Copy(n), Int(1, IrType.I64)));
        f.Assign(i, Rvalue.Binary(BinaryOp.Add, Copy(i), Int(1, IrType.I64))).Goto(head);
        f.At(exit).Assign(FunctionBuilder.ReturnPlace, Int(0, IrType.I64)).Return();
        return f.Build();
    }

    /// <summary>Polly through an external <c>opt</c>: a missing tool, and the round trip with a stand-in (this executable).</summary>
    [Fact]
    public void Polly_without_opt_is_a_clear_error()
    {
        var missing = LlvmBackend.Compile(RuntimeFeaturePrograms.ArrayModule(), new LlvmOptions
        {
            Compilation = CompilationOptions.Default with { Gc = GcConfig.Manual },
            Polly = new PollyOptions(Tool: "larva-no-such-opt"),
        });
        Check("without opt, asking for Polly is a clear error", !missing.Success && missing.Error!.Contains("Polly needs LLVM's `opt`"), missing.Error);
    }

    /// <summary>The round trip through an <c>opt</c> stand-in (tests/FakeOpt) that checks the command line and copies the module.</summary>
    [Fact]
    public void Polly_round_trips_through_opt()
    {
        InProcess.RequireWindows();
        string? standIn = Repository.FakeOpt;
        Assert.SkipWhen(standIn is null, "Polly round trip: tests/FakeOpt is not built (no stand-in for opt)");
        NativeRuntime.Reset();
        var result = LlvmBackend.Compile(RuntimeFeaturePrograms.ArrayModule(), new LlvmOptions
        {
            Compilation = CompilationOptions.Default with { Gc = GcConfig.Manual },
            Polly = new PollyOptions(standIn, Plugin: "LLVMPolly.dll", Arguments: ["-polly-vectorizer=stripmine"]),
        });
        Check("the module goes through opt (plugin, pipeline, extra flags) and comes back", result.Success && result.Program!.Polly, result.ToString());
        if (!result.Success)
            return;
        using var program = result.Program!;
        using var jit = program.Jit();
        Check("and still runs: squares(10) = 285", ((delegate* unmanaged<long, long>)jit.Address("squares"))(10) == 285);

        // The stack maps are made on the module that came back from opt, not on the one it replaced (and disposed).
        NativeRuntime.Reset();
        var traced = LlvmBackend.Compile(TracingProgram(), new LlvmOptions
        {
            Compilation = CompilationOptions.Default with { Gc = GcConfig.Default },
            Polly = new PollyOptions(standIn, Plugin: "LLVMPolly.dll", Arguments: ["-polly-vectorizer=stripmine"]),
        });
        Check("a tracing program goes through opt", traced.Success && traced.Program!.Polly, traced.ToString());
        if (!traced.Success)
            return;
        using var tracedProgram = traced.Program!;
        string ir = tracedProgram.IrText;
        Check("its root markers were lowered to stack maps in the module that came back", !ir.Contains("@larva.gc.root(") && ir.Contains("llvm.experimental.stackmap"),
            Extract(ir, "define", "keep"));
        using var tracedJit = tracedProgram.Jit();
        Check("and keep(50) = 8 with its roots found", ((delegate* unmanaged<long, int>)tracedJit.Address("keep"))(50) == 8 && NativeRuntime.Errors == 0);
    }

    [Fact]
    public void Optimized_code_emits_assembly_objects_and_ir()
    {
        var module = BasicProgram.Module();
        using var unoptimized = Compile(module, optimize: 0);
        using var optimized = Compile(module, optimize: 2);
        Check("O2 is smaller than O0", optimized.IrText.Length < unoptimized.IrText.Length,
            $"{unoptimized.IrText.Length} → {optimized.IrText.Length} chars of IR");

        using (var boxes = Compile(GcPrograms.BoxOnlyModule(), GcConfig.Manual))
            Check("constant drop flags are folded away at O2", !boxes.IrText.Contains(".owned"));

        string assembly = optimized.Assembly();
        Check("assembly listing for x86-64", assembly.Contains("sum:") && assembly.Contains("ret"));

        string directory = TestEnvironment.TempFolder("llvm-emission");
        string obj = Path.Combine(directory, "basics.obj");
        optimized.EmitObject(obj);
        var bytes = File.ReadAllBytes(obj);
        if (OperatingSystem.IsWindows())
            Check("COFF object for x86-64 (machine 0x8664)", bytes.Length > 20 && BitConverter.ToUInt16(bytes, 0) == 0x8664, $"{bytes.Length} bytes");
        else if (OperatingSystem.IsLinux())
            Check("ELF object", bytes.Length > 20 && bytes[0] == 0x7F && bytes[1] == (byte)'E' && bytes[2] == (byte)'L' && bytes[3] == (byte)'F', $"{bytes.Length} bytes");
        optimized.EmitIr(Path.Combine(directory, "basics.ll"));
        Check(".ll written", File.Exists(Path.Combine(directory, "basics.ll")));
    }

    /// <summary>The CLI: the linker tests' objects (geom.lvo, app.lvo), compiled natively.</summary>
    [Fact]
    public void Larva_native_emits_assembly_for_object_files()
    {
        string directory = TestEnvironment.TempFolder("llvm-native");
        var (geom, app) = LinkerPrograms.SaveObjects(directory);
        string output = Path.Combine(directory, "program.s");
        var (code, text) = Repository.Cli("native", "--emit", "asm", "-O2", "-o", output, geom, app);
        Check("larva native --emit asm geom.lvo app.lvo", code == 0 && File.Exists(output) && File.ReadAllText(output).Contains("app::main"), text.Trim());
    }

    [Fact]
    public void Every_primitive_compiles()
    {
        var f = new FunctionBuilder("f256", IrType.F256);
        f.Assign(FunctionBuilder.ReturnPlace, FloatBits(0, IrType.F256)).Return();
        var f256 = LlvmBackend.Compile(new IrModule([], [f.Build()]));
        Check("f256 is compiled (its bits as i256; the runtime's soft float computes it)", !f256.Skipped.ContainsKey("f256") && f256.Error is null, f256.Error);
    }

    // ── Small programs ─────────────────────────────────────────────

    private static IrModule NumberProgram()
    {
        var high = new FunctionBuilder("wide_high", IrType.I64);
        int x = high.Local(IrType.I128, "x");
        int y = high.Local(IrType.I128, "y");
        high.Assign(x, Rvalue.Binary(BinaryOp.Add, Int(BigInteger.Pow(2, 100), IrType.I128), Int(5, IrType.I128)))
            .Assign(y, Rvalue.Binary(BinaryOp.Shr, Copy(x), Int(64, IrType.I128)))
            .Assign(FunctionBuilder.ReturnPlace, Rvalue.Cast(Copy(y), IrType.I64))
            .Return();

        var wrap = new FunctionBuilder("wrap_u8", IrType.I64);
        int u = wrap.Local(IrType.U8, "u");
        wrap.Assign(u, Rvalue.Binary(BinaryOp.Add, Int(250, IrType.U8), Int(10, IrType.U8)))
            .Assign(FunctionBuilder.ReturnPlace, Rvalue.Cast(Copy(u), IrType.I64))
            .Return();

        var halves = new FunctionBuilder("halves", IrType.F64);
        int h = halves.Local(IrType.F16, "h");
        int s = halves.Local(IrType.F16, "s");
        halves.Assign(h, Half((Half)1.5)).Assign(s, Rvalue.Binary(BinaryOp.Add, Copy(h), Copy(h)))
            .Assign(FunctionBuilder.ReturnPlace, Rvalue.Cast(Copy(s), IrType.F64)).Return();

        var one128 = BigInteger.Parse("3FFF", System.Globalization.NumberStyles.HexNumber) << 112;
        var quad = new FunctionBuilder("quad", IrType.F64);
        int q = quad.Local(IrType.F128, "q");
        int sq = quad.Local(IrType.F128, "sq");
        quad.Assign(q, FloatBits(one128, IrType.F128)).Assign(sq, Rvalue.Binary(BinaryOp.Add, Copy(q), Copy(q)))
            .Assign(FunctionBuilder.ReturnPlace, Rvalue.Cast(Copy(sq), IrType.F64)).Return();

        return new IrModule([], [high.Build(), wrap.Build(), halves.Build(), quad.Build(), Less("less_u32", IrType.U32), Less("less_i32", IrType.I32)]);
    }

    /// <summary>div_i32, rem_i32, div_i64, rem_i64 (a / b), and i128 divisions of (2^100 + 5) and MIN by an i64 argument.</summary>
    private static IrModule DivisionProgram()
    {
        static IrFunction Divide(string name, IrType type, BinaryOp op)
        {
            var f = new FunctionBuilder(name, type);
            int a = f.Argument(type, "a"), b = f.Argument(type, "b");
            f.Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(op, Copy(a), Copy(b))).Return();
            return f.Build();
        }
        static IrFunction Wide(string name, BigInteger dividend, BinaryOp op, int shift)
        {
            var f = new FunctionBuilder(name, IrType.I64);
            int n = f.Argument(IrType.I64, "n");
            int d = f.Local(IrType.I128, "d");
            int r = f.Local(IrType.I128, "r", mutable: true);
            f.Assign(d, Rvalue.Cast(Copy(n), IrType.I128))
             .Assign(r, Rvalue.Binary(op, Int(dividend, IrType.I128), Copy(d)));
            if (shift > 0)
                f.Assign(r, Rvalue.Binary(BinaryOp.Shr, Copy(r), Int(shift, IrType.I128)));
            f.Assign(FunctionBuilder.ReturnPlace, Rvalue.Cast(Copy(r), IrType.I64)).Return();
            return f.Build();
        }
        var big = BigInteger.Pow(2, 100) + 5;
        var min = -BigInteger.Pow(2, 127);
        return new IrModule([], [Divide("div_i32", IrType.I32, BinaryOp.Div), Divide("rem_i32", IrType.I32, BinaryOp.Rem),
            Divide("div_i64", IrType.I64, BinaryOp.Div), Divide("rem_i64", IrType.I64, BinaryOp.Rem),
            Wide("wide_div", big, BinaryOp.Div, 0), Wide("wide_rem", big, BinaryOp.Rem, 0), Wide("wide_min_div_high", min, BinaryOp.Div, 64)]);
    }

    private static IrFunction Less(string name, IrType type)
    {
        var f = new FunctionBuilder(name, IrType.I32);
        int a = f.Argument(type, "a"), b = f.Argument(type, "b");
        int r = f.Temp(IrType.Bool);
        f.Assign(r, Rvalue.Binary(BinaryOp.Lt, Copy(a), Copy(b)))
         .Assign(FunctionBuilder.ReturnPlace, Rvalue.Cast(Copy(r), IrType.I32)).Return();
        return f.Build();
    }

    /// <summary>
    /// Reference counting in a function full of counts (a type's description, a big switch over strings): the first
    /// counts are written inline, the rest call the runtime, so the function's blocks stay bounded. Each inline count is
    /// 3–5 blocks, and System.Core as a refcount plugin took 447 s at -O3 before (LLVM's passes are slower than linear
    /// in blocks).
    /// </summary>
    [Fact]
    public void A_function_full_of_reference_counts_calls_the_runtime_past_a_bound()
    {
        var point = IrType.Struct(0);
        var gcPoint = IrType.Gc(point);
        StructDef[] structs = [new("Point", IrType.I32, IrType.I32), new("Holder", gcPoint, IrType.I32)];
        // fn many(h: gc Point, holder: &mut Holder) { holder.0 = h; ... 200 times }: each store retains h and releases the old.
        var many = new FunctionBuilder("many", IrType.Unit);
        int h = many.Argument(gcPoint, "h");
        int holder = many.Argument(IrType.RefMut(IrType.Struct(1)), "holder");
        for (int k = 0; k < 200; k++)
            many.Assign(new Place(holder).Deref().Field(0), Copy(new Place(h)));
        many.Return();
        using var program = Compile(new IrModule(structs, [many.Build()]), GcConfig.RefCount, optimize: 0);
        string body = Extract(program.IrText, "define", "@many(", maxLines: int.MaxValue);
        // An inline retain is its block `retain`; an inline release ends in a block `dead` (the call that frees at 0).
        int inline = System.Text.RegularExpressions.Regex.Matches(body, @"^(retain|dead)\d*:", System.Text.RegularExpressions.RegexOptions.Multiline).Count;
        int calls = System.Text.RegularExpressions.Regex.Matches(body, @"call void @larva_gc_(retain|release)\(").Count;
        Check($"at most {LlvmBackend.InlineCountsPerFunction} counts inline, the rest call the runtime",
            inline > 0 && inline <= LlvmBackend.InlineCountsPerFunction && calls >= 400 - 2 * LlvmBackend.InlineCountsPerFunction,
            $"{inline} inline, {calls} calls");
    }

    // ── Helpers ────────────────────────────────────────────────────

    private static LlvmProgram Compile(IrModule module, GcConfig? gc = null, int optimize = 2)
    {
        var result = LlvmBackend.Compile(module, new LlvmOptions
        {
            Compilation = CompilationOptions.Default with { Gc = gc ?? GcConfig.Default },
            OptimizationLevel = optimize,
        });
        if (!result.Success)
            throw new InvalidOperationException(result.ToString());
        return result.Program!;
    }

    private static Interpreter Vm(IrModule module) => new(Compiler.Compile(module).Il!);

    /// <summary>The LLVM IR of <paramref name="module"/> for another target (not run).</summary>
    private static string Ir(IrModule module, string triple, GcConfig? gc = null)
    {
        var result = LlvmBackend.Compile(module, new LlvmOptions { Compilation = CompilationOptions.Default with { Gc = gc ?? GcConfig.Default }, OptimizationLevel = 0, Triple = triple });
        if (!result.Success)
            throw new InvalidOperationException(result.ToString());
        using var program = result.Program!;
        return program.IrText;
    }

    /// <summary>The lines of <paramref name="text"/> from the first line containing both markers.</summary>
    private static string Extract(string text, string marker, string? also, int maxLines = 30)
    {
        var lines = text.Split('\n');
        int start = Array.FindIndex(lines, l => l.Contains(marker) && (also is null || l.Contains(also)));
        if (start < 0)
            return "";
        int end = Array.FindIndex(lines, start + 1, l => l.StartsWith('}'));
        int count = Math.Min(maxLines, (end < 0 ? lines.Length : end + 1) - start);
        return string.Join('\n', lines.Skip(start).Take(count));
    }
}
