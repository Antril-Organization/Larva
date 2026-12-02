using Larva.IR;
using Larva.Native;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// The native code generators against the interpreter, program by program: what each <c>main</c> prints from the code of
/// the x86-64 back end and of LLVM must be what the VM prints. Owned boxes that move, values a call leaves in a field,
/// unit values, optional references, reference counts through comparisons, exceptions and regions.
/// </summary>
public sealed class NativeProgramTests : NativeVmTest
{
    private static readonly IrType I32 = IrType.I32, I64 = IrType.I64, F64 = IrType.F64, F32 = IrType.F32, Unit = IrType.Unit;
    private static readonly IrType Point = IrType.Struct(0);
    private static readonly StructDef[] Points = [new("Point", I32, I32)];

    /// <summary>The module with a <c>main</c> after its functions that calls each of <paramref name="calls"/> and prints the result.</summary>
    internal static IrModule WithMain(IrModule module, params (int Function, Operand[] Arguments, IrType Result)[] calls)
    {
        var main = new FunctionBuilder("main", Unit);
        foreach (var (function, arguments, result) in calls)
        {
            int r = main.Temp(result);
            WasmVmTest.Invoke(main, function, arguments, new Place(r));
            if (!result.IsUnit)
                ShowAny(main, Copy(r), result);
        }
        main.Return();
        return module with { Functions = [.. module.Functions, main.Build()], Name = "program" };
    }

    /// <summary>
    /// A box moved from a local to another, into a struct's field and out of a function is owned once: read through each
    /// owner in turn and freed with the last one.
    /// </summary>
    [Fact]
    public void Boxes_move_between_locals_and_fields()
    {
        var box = IrType.Box(Point);
        StructDef[] structs = [.. Points, new("Holder", box, I32)];
        // fn make(x: i32) -> box Point { let b = box Point{x, x + 1}; let c = b; c }
        var make = new FunctionBuilder("make", box);
        int x = make.Argument(I32, "x");
        int p = make.Local(Point, "p", mutable: true), b = make.Local(box, "b"), c = make.Local(box, "c");
        make.Assign(new Place(p).Field(0), Copy(x)).Assign(new Place(p).Field(1), Rvalue.Binary(BinaryOp.Add, Copy(x), Int(1)))
            .Assign(b, Rvalue.Box(Move(p))).Assign(c, Move(b)).Assign(FunctionBuilder.ReturnPlace, Move(c)).Return();

        var main = new FunctionBuilder("main", Unit);
        int first = main.Local(box, "first"), second = main.Local(box, "second"), third = main.Local(box, "third", mutable: true);
        int holder = main.Local(IrType.Struct(1), "holder", mutable: true);
        WasmVmTest.Invoke(main, 0, [Int(10)], new Place(first));
        main.Assign(second, Move(first));
        WasmVmTest.Show(main, Copy(new Place(second).Deref().Field(1)), I32);
        main.Assign(new Place(holder).Field(1), Int(5)).Assign(new Place(holder).Field(0), Move(second));
        WasmVmTest.Show(main, Copy(new Place(holder).Field(0).Deref().Field(0)), I32);
        // A box assigned over a box: the old one is freed once the new one is in place.
        WasmVmTest.Invoke(main, 0, [Int(20)], new Place(third));
        WasmVmTest.Invoke(main, 0, [Int(30)], new Place(first));
        main.Assign(third, Move(first));
        WasmVmTest.Show(main, Copy(new Place(third).Deref().Field(0)), I32);
        main.Assign(new Place(third).Deref().Field(1), Int(77));
        WasmVmTest.Show(main, Copy(new Place(third).Deref().Field(1)), I32);
        main.Return();
        var lines = Same("boxes", new IrModule(structs, [make.Build(), main.Build()]) { Name = "boxes" }, GcConfig.Manual);
        Check("11, 10, 30, 77", lines.SequenceEqual(["11", "10", "30", "77"]), string.Join(" ", lines));
        Check("every box was freed once", NativeRuntime.LiveHeap == 0 && NativeRuntime.Allocations == 3 && NativeRuntime.Frees == 3,
            $"live {NativeRuntime.LiveHeap}, allocations {NativeRuntime.Allocations}, frees {NativeRuntime.Frees}");
    }

    /// <summary>print.bool takes its argument from a constant, a local, a struct's field and a comparison's temp.</summary>
    [Fact]
    public void Bools_are_printed_from_fields_and_temps()
    {
        StructDef[] structs = [new("Flags", IrType.Bool, I32, IrType.Bool)];
        var f = new FunctionBuilder("main", Unit);
        int flags = f.Local(IrType.Struct(0), "flags", mutable: true), flag = f.Local(IrType.Bool, "flag", mutable: true), unit = f.Temp(Unit);
        void Print(Operand value) => f.Assign(unit, new IntrinsicRvalue("print.bool", [value])).Assign(unit, new IntrinsicRvalue("print.line", []));
        f.Assign(new Place(flags).Field(0), Bool(true)).Assign(new Place(flags).Field(1), Int(-1)).Assign(new Place(flags).Field(2), Bool(false));
        Print(Copy(new Place(flags).Field(0)));
        Print(Copy(new Place(flags).Field(2)));
        Print(Bool(true));
        f.Assign(flag, Rvalue.Binary(BinaryOp.Lt, Copy(new Place(flags).Field(1)), Int(0)));
        Print(Copy(flag));
        f.Assign(flag, Rvalue.Unary(UnaryOp.Not, Copy(flag)));
        Print(Move(flag));
        f.Return();
        var lines = Same("bools", new IrModule(structs, [f.Build()]) { Name = "bools" });
        Check("true false true true false", lines.SequenceEqual(["true", "false", "true", "true", "false"]), string.Join(" ", lines));
    }

    /// <summary>A unit takes no room: as a parameter among others (which keep their registers), as a local, a field and a result.</summary>
    [Fact]
    public void Unit_values_take_no_room()
    {
        StructDef[] structs = [new("Mixed", I32, Unit, I64)];
        // fn pick(u: unit, a: i64, v: unit, b: f64, c: i64) -> i64 { a * 100 + (b as i64) * 10 + c }
        var pick = new FunctionBuilder("pick", I64);
        pick.Argument(Unit, "u");
        int a = pick.Argument(I64, "a");
        pick.Argument(Unit, "v");
        int b = pick.Argument(F64, "b"), c = pick.Argument(I64, "c");
        int t = pick.Temp(I64), whole = pick.Temp(I64);
        pick.Assign(t, Rvalue.Binary(BinaryOp.Mul, Copy(a), Int(100, I64))).Assign(whole, Rvalue.Cast(Copy(b), I64))
            .Assign(whole, Rvalue.Binary(BinaryOp.Mul, Copy(whole), Int(10, I64))).Assign(t, Rvalue.Binary(BinaryOp.Add, Copy(t), Copy(whole)))
            .Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(t), Copy(c))).Return();
        // fn nothing(u: unit) -> unit { u }
        var nothing = new FunctionBuilder("nothing", Unit);
        int given = nothing.Argument(Unit, "u");
        nothing.Assign(FunctionBuilder.ReturnPlace, Copy(given)).Return();

        var main = new FunctionBuilder("main", Unit);
        int u = main.Local(Unit, "u", mutable: true), r = main.Local(I64, "r"), mixed = main.Local(IrType.Struct(0), "mixed", mutable: true);
        main.Assign(u, Const(0, Unit));
        WasmVmTest.Invoke(main, 0, [Copy(u), Int(1, I64), Copy(u), Float(2.5), Int(3, I64)], new Place(r));
        WasmVmTest.Show(main, Copy(r), I64);
        WasmVmTest.Invoke(main, 1, [Copy(u)], new Place(u));
        main.Assign(new Place(mixed).Field(0), Int(7)).Assign(new Place(mixed).Field(1), Copy(u)).Assign(new Place(mixed).Field(2), Int(9, I64));
        WasmVmTest.Invoke(main, 1, [Copy(new Place(mixed).Field(1))], new Place(mixed).Field(1));
        WasmVmTest.Show(main, Copy(new Place(mixed).Field(0)), I32);
        WasmVmTest.Show(main, Copy(new Place(mixed).Field(2)), I64);
        int size = main.Temp(IrType.U64);
        main.Assign(size, Rvalue.SizeOf(IrType.Struct(0)));
        WasmVmTest.Show(main, Copy(size), IrType.U64);
        main.Return();
        var lines = Same("units", new IrModule(structs, [pick.Build(), nothing.Build(), main.Build()]) { Name = "units" });
        Check("123, 7, 9 and 16 bytes", lines.SequenceEqual(["123", "7", "9", "16"]), string.Join(" ", lines));
    }

    /// <summary>
    /// A call's result goes where its destination is: a struct's field, an inline array's element, a local whose address
    /// was taken and the pointee of a reference; an f64, an f32, an i64, a bool and a struct.
    /// </summary>
    [Fact]
    public void Call_results_go_into_fields_elements_and_referents()
    {
        var record = IrType.Struct(1);
        StructDef[] structs = [.. Points, new("Record", F64, F32, I64, IrType.Bool, Point, new FixedArrayType(F64, 3))];
        var functions = new List<IrFunction>();
        IrFunction Unary(string name, IrType type, Func<Operand, Rvalue> body)
        {
            var f = new FunctionBuilder(name, type);
            int x = f.Argument(type, "x");
            f.Assign(FunctionBuilder.ReturnPlace, body(Copy(x))).Return();
            return f.Build();
        }
        functions.Add(Unary("half", F64, x => Rvalue.Binary(BinaryOp.Div, x, Float(2))));                    // 0
        functions.Add(Unary("twice", F32, x => Rvalue.Binary(BinaryOp.Mul, x, Float32(2))));                 // 1
        functions.Add(Unary("next", I64, x => Rvalue.Binary(BinaryOp.Add, x, Int(1, I64))));                 // 2
        functions.Add(Unary("not", IrType.Bool, x => Rvalue.Unary(UnaryOp.Not, x)));                          // 3
        var swap = new FunctionBuilder("swap", Point);
        int given = swap.Argument(Point, "p");
        swap.Assign(FunctionBuilder.ReturnPlace.Field(0), Copy(new Place(given).Field(1))).Assign(FunctionBuilder.ReturnPlace.Field(1), Copy(new Place(given).Field(0))).Return();
        functions.Add(swap.Build());                                                                          // 4

        var main = new FunctionBuilder("main", Unit);
        int r = main.Local(record, "r", mutable: true), p = main.Local(Point, "p", mutable: true), index = main.Local(I64, "i", mutable: true);
        int d = main.Local(F64, "d", mutable: true), reference = main.Local(IrType.RefMut(F64), "ref"), whole = main.Local(IrType.RefMut(record), "whole");
        main.Assign(r, Rvalue.Zero(record)).Assign(new Place(p).Field(0), Int(3)).Assign(new Place(p).Field(1), Int(4));
        WasmVmTest.Invoke(main, 0, [Float(5)], new Place(r).Field(0));
        WasmVmTest.Invoke(main, 1, [Float32(1.25f)], new Place(r).Field(1));
        WasmVmTest.Invoke(main, 2, [Int(41, I64)], new Place(r).Field(2));
        WasmVmTest.Invoke(main, 3, [Bool(false)], new Place(r).Field(3));
        WasmVmTest.Invoke(main, 4, [Copy(p)], new Place(r).Field(4));
        main.Assign(index, Int(2, I64));
        WasmVmTest.Invoke(main, 0, [Float(9)], new Place(r).Field(5).Index(index));
        main.Assign(d, Float(1)).Assign(reference, Rvalue.RefMut(d));
        WasmVmTest.Invoke(main, 0, [Float(3)], new Place(d));
        ShowBits(main, Copy(new Place(reference).Deref()));
        WasmVmTest.Invoke(main, 0, [Float(7)], new Place(reference).Deref());
        ShowBits(main, Copy(d));
        main.Assign(whole, Rvalue.RefMut(r));
        WasmVmTest.Invoke(main, 0, [Copy(new Place(whole).Deref().Field(0))], new Place(whole).Deref().Field(0));
        ShowBits(main, Copy(new Place(r).Field(0)));
        ShowBits(main, Copy(new Place(r).Field(1)));
        WasmVmTest.Show(main, Copy(new Place(r).Field(2)), I64);
        WasmVmTest.Show(main, Copy(new Place(r).Field(3)), IrType.Bool);
        WasmVmTest.Show(main, Copy(new Place(r).Field(4).Field(0)), I32);
        WasmVmTest.Show(main, Copy(new Place(r).Field(4).Field(1)), I32);
        ShowBits(main, Copy(new Place(r).Field(5).Index(index)));
        main.Return();
        functions.Add(main.Build());
        var lines = Same("results", new IrModule(structs, [.. functions]) { Name = "results" });
        string Bits(double value) => BitConverter.DoubleToInt64Bits(value).ToString();
        Check("1.5, 3.5, 1.25, 2.5, 42, true, 4, 3, 4.5", lines.SequenceEqual([Bits(1.5), Bits(3.5), Bits(1.25), Bits(2.5), "42", "1", "4", "3", Bits(4.5)]), string.Join(" ", lines));
    }

    /// <summary>An optional reference that holds one is read and written through, and tested against null.</summary>
    [Fact]
    public void Optional_references_are_read_and_written_through()
    {
        var optional = new OptionalType(IrType.RefMut(Point));
        var f = new FunctionBuilder("main", Unit);
        int p = f.Local(Point, "p", mutable: true), reference = f.Local(IrType.RefMut(Point), "r"), maybe = f.Local(optional, "maybe", mutable: true);
        int none = f.Local(optional, "none", mutable: true), isNull = f.Local(IrType.Bool, "null", mutable: true);
        f.Assign(new Place(p).Field(0), Int(3)).Assign(new Place(p).Field(1), Int(4))
         .Assign(reference, Rvalue.RefMut(p)).Assign(maybe, Rvalue.Wrap(Copy(reference))).Assign(none, Rvalue.Zero(optional));
        WasmVmTest.Show(f, Copy(new Place(maybe).Deref().Field(1)), I32);
        f.Assign(new Place(maybe).Deref().Field(0), Int(30));
        WasmVmTest.Show(f, Copy(new Place(p).Field(0)), I32);
        f.Assign(isNull, Rvalue.IsNull(maybe));
        WasmVmTest.Show(f, Copy(isNull), IrType.Bool);
        f.Assign(isNull, Rvalue.IsNull(none));
        WasmVmTest.Show(f, Copy(isNull), IrType.Bool);
        int unwrapped = f.Local(IrType.RefMut(Point), "u");
        f.Assign(unwrapped, Rvalue.Unwrap(Copy(maybe)));
        WasmVmTest.Show(f, Copy(new Place(unwrapped).Deref().Field(0)), I32);
        f.Return();
        var lines = Same("optional references", new IrModule(Points, [f.Build()]) { Name = "optionals" });
        Check("4, 30, not null, null, 30", lines.SequenceEqual(["4", "30", "0", "1", "30"]), string.Join(" ", lines));
    }

    /// <summary>
    /// Reference counting: <c>==</c> and <c>!=</c> on handles keep no reference, and one that takes a handle's last use (a
    /// move) releases it: nothing is left alive.
    /// </summary>
    [Fact]
    public void Handle_comparisons_release_what_they_move()
    {
        var handle = IrType.Gc(Point);
        var f = new FunctionBuilder("main", Unit);
        int p = f.Local(Point, "p", mutable: true), a = f.Local(handle, "a"), b = f.Local(handle, "b"), c = f.Local(handle, "c"), same = f.Local(IrType.Bool, "same", mutable: true);
        f.Assign(new Place(p).Field(0), Int(1)).Assign(new Place(p).Field(1), Int(2)).Assign(a, Rvalue.Gc(Copy(p))).Assign(b, Copy(a)).Assign(c, Rvalue.Gc(Copy(p)));
        f.Assign(same, Rvalue.Binary(BinaryOp.Eq, Copy(a), Copy(b)));
        WasmVmTest.Show(f, Copy(same), IrType.Bool);
        f.Assign(same, Rvalue.Binary(BinaryOp.Ne, Copy(a), Copy(c)));
        WasmVmTest.Show(f, Copy(same), IrType.Bool);
        f.Assign(same, Rvalue.Binary(BinaryOp.Eq, Move(a), Copy(c)));
        WasmVmTest.Show(f, Copy(same), IrType.Bool);
        f.Assign(same, Rvalue.Binary(BinaryOp.Ne, Move(b), Move(c)));
        WasmVmTest.Show(f, Copy(same), IrType.Bool);
        f.Return();
        var lines = Same("handle comparisons", new IrModule(Points, [f.Build()]) { Name = "handles" }, GcConfig.RefCount);
        Check("equal, different, not equal, different", lines.SequenceEqual(["1", "1", "0", "1"]), string.Join(" ", lines));
        Check("both objects were released", NativeRuntime.LiveGc == 0, $"live {NativeRuntime.LiveGc}, retains {NativeRuntime.Retains}, releases {NativeRuntime.Releases}");
    }

    /// <summary>
    /// The exception programs: caught by type, re-raised to an outer handler, cleanups that free a box on the way, a
    /// collected object as the exception (under GC stress too).
    /// </summary>
    [Fact]
    public void Exceptions_are_caught_resumed_and_cleaned_up_after()
    {
        var module = WithMain(RuntimeFeaturePrograms.ExceptionModule(),
            (RuntimeFeaturePrograms.CallerFn, [Int(5)], I32), (RuntimeFeaturePrograms.CallerFn, [Int(-3)], I32),
            (RuntimeFeaturePrograms.CatcherFn, [Int(-1)], I32), (RuntimeFeaturePrograms.CatcherFn, [Int(1)], I32),
            (RuntimeFeaturePrograms.Caller2Fn, [Int(-4)], I32), (RuntimeFeaturePrograms.Caller2Fn, [Int(4)], I32),
            (RuntimeFeaturePrograms.OwnerFn, [Int(-1)], I32), (RuntimeFeaturePrograms.OwnerFn, [Int(2)], I32),
            (RuntimeFeaturePrograms.CatchGcFn, [], I32));
        var lines = Same("exceptions", module);
        Check("10 3 -1 1 96 8 -1 … 9", lines.Take(7).SequenceEqual(["10", "3", "-1", "1", "96", "8", "-1"]) && lines[^1] == "9", string.Join(" ", lines));
        Check("every box was freed", NativeRuntime.LiveHeap == 0, $"live {NativeRuntime.LiveHeap}");
        Same("exceptions under GC stress", module, stress: true);
    }

    /// <summary>An exception that crosses an open region closes it (arena mode), and a region left normally frees its objects.</summary>
    [Fact]
    public void Regions_are_left_and_unwound()
    {
        var lines = Same("region unwinding", WithMain(RuntimeFeaturePrograms.ArenaExceptionModule(), (2, [], I32)), GcConfig.Arena);
        Check("the catcher gives -1", lines.SequenceEqual(["-1"]), string.Join(" ", lines));
        Check("the region's objects were freed", NativeRuntime.LiveGc == 0, $"live {NativeRuntime.LiveGc}");
        // fn owner(n: i32) -> i32 { let b = box Point{1, 2}; region { let g = gc Point{3, 4}; let t = thrower(n); } b.x + t }
        // — an exception from thrower leaves the region open and the box owned: the cleanup closes one and frees the other.
        var owner = new FunctionBuilder("owner", I32);
        int n = owner.Argument(I32, "n");
        int p = owner.Local(Point, "p", mutable: true), b = owner.Local(IrType.Box(Point), "b"), g = owner.Local(IrType.Gc(Point), "g"), t = owner.Local(I32, "t");
        int after = owner.NewBlock();
        owner.Assign(new Place(p).Field(0), Int(1)).Assign(new Place(p).Field(1), Int(2)).Assign(b, Rvalue.Box(Copy(p)))
             .RegionEnter(0).Assign(g, Rvalue.Gc(Copy(p)))
             .Call(RuntimeFeaturePrograms.ThrowerFn, [Copy(n)], t, after);
        owner.At(after).RegionExit(0).Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(new Place(b).Deref().Field(0)), Copy(t))).Return();
        // fn guarded(n: i32) -> i32 { try { owner(n) } catch (e: i32) { e } }
        var guarded = new FunctionBuilder("guarded", I32);
        int gn = guarded.Argument(I32, "n"), e = guarded.Local(I32, "e");
        int ok = guarded.NewBlock(), handler = guarded.NewBlock();
        guarded.Call(1, [], [Copy(gn)], FunctionBuilder.ReturnPlace, ok, [new CatchClause(I32, handler)]);
        guarded.At(ok).Return();
        guarded.At(handler).Assign(e, Rvalue.Caught).Assign(FunctionBuilder.ReturnPlace, Copy(e)).Return();
        var owning = new IrModule(RuntimeFeaturePrograms.Structs, [RuntimeFeaturePrograms.Thrower(), owner.Build(), guarded.Build()]);
        lines = Same("region and box unwound together", WithMain(owning, (2, [Int(4)], I32), (2, [Int(-6)], I32), (2, [Int(5)], I32)), GcConfig.Arena);
        Check("guarded(4) = 9, guarded(-6) = -6, guarded(5) = 11", lines.SequenceEqual(["9", "-6", "11"]), string.Join(" ", lines));
        Check("nothing is left: the region's objects and the boxes are freed", NativeRuntime.LiveGc == 0 && NativeRuntime.LiveHeap == 0, $"live gc {NativeRuntime.LiveGc}, heap {NativeRuntime.LiveHeap}");
        lines = Same("region", WithMain(NativePrograms.RegionProgram(), (0, [], I32)), GcConfig.Arena);
        Check("in_region() = 4", lines.SequenceEqual(["4"]), string.Join(" ", lines));
        Check("the region's object was freed", NativeRuntime.LiveGc == 0 && NativeRuntime.Frees == 1, $"live {NativeRuntime.LiveGc}, frees {NativeRuntime.Frees}");
    }

    /// <summary>The memory programs of the other suites, printed: reference counts, drop flags and the tracing collector under stress.</summary>
    [Fact]
    public void Memory_programs_print_the_vms_results()
    {
        var counted = NativePrograms.RcProgram();
        var lines = Same("reference counting", WithMain(counted, (counted.Functions.Length - 1, [], I32)), GcConfig.RefCount);
        Check("rc_main() = 7, every handle released", lines.SequenceEqual(["7"]) && NativeRuntime.LiveGc == 0, $"{string.Join(" ", lines)}, live {NativeRuntime.LiveGc}");
        lines = Same("comparisons", WithMain(NativePrograms.ComparisonProgram(), (0, [Int(50, I64)], I64)), GcConfig.RefCount);
        Check("compare(50) = 50", lines.SequenceEqual(["50"]) && NativeRuntime.LiveGc == 0, $"{string.Join(" ", lines)}, live {NativeRuntime.LiveGc}");
        lines = Same("tracing", WithMain(NativePrograms.TracingProgram(), (0, [Int(40, I64)], I64), (1, [Int(30, I64)], I32)), stress: true);
        Check("churn(40) = 40, keep(30) = 8", lines.SequenceEqual(["40", "8"]), string.Join(" ", lines));
        Check("collections ran", NativeRuntime.Collections > 0, $"collections {NativeRuntime.Collections}");
    }

    /// <summary>
    /// Function values: taken, stored in a struct and an array, passed and called with integers, floats, a struct by
    /// reference and one in a register.
    /// </summary>
    [Fact]
    public void Function_values_are_stored_passed_and_called()
    {
        var binary = new FunctionType([F64, I64], F64);
        var onPoint = new FunctionType([Point], I32);
        StructDef[] structs = [.. Points, new("Table", binary, onPoint), new("Triple", I64, I64, I64)];
        var triple = IrType.Struct(2);
        var functions = new List<IrFunction>();
        var scale = new FunctionBuilder("scale", F64);
        int sx = scale.Argument(F64, "x"), sn = scale.Argument(I64, "n"), st = scale.Temp(F64);
        scale.Assign(st, Rvalue.Cast(Copy(sn), F64)).Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Mul, Copy(sx), Copy(st))).Return();
        functions.Add(scale.Build());                                                                          // 0
        var shift = new FunctionBuilder("shift", F64);
        int hx = shift.Argument(F64, "x"), hn = shift.Argument(I64, "n"), ht = shift.Temp(F64);
        shift.Assign(ht, Rvalue.Cast(Copy(hn), F64)).Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Sub, Copy(hx), Copy(ht))).Return();
        functions.Add(shift.Build());                                                                          // 1
        var sum = new FunctionBuilder("sum", I32);
        int sp = sum.Argument(Point, "p");
        sum.Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(new Place(sp).Field(0)), Copy(new Place(sp).Field(1)))).Return();
        functions.Add(sum.Build());                                                                            // 2
        // fn apply(f: fn(f64, i64) -> f64, x: f64, n: i64) -> f64 { f(f(x, n), n) }
        var apply = new FunctionBuilder("apply", F64);
        int af = apply.Argument(binary, "f"), ax = apply.Argument(F64, "x"), an = apply.Argument(I64, "n"), once = apply.Temp(F64);
        int afterFirst = apply.NewBlock(), afterSecond = apply.NewBlock();
        apply.CallIndirect(Copy(af), [Copy(ax), Copy(an)], new Place(once), afterFirst);
        apply.At(afterFirst).CallIndirect(Copy(af), [Copy(once), Copy(an)], FunctionBuilder.ReturnPlace, afterSecond);
        apply.At(afterSecond).Return();
        functions.Add(apply.Build());                                                                          // 3
        // fn rotate(t: Triple) -> Triple { Triple { t.b, t.c, t.a } }  — by reference, back through a hidden pointer
        var rotate = new FunctionBuilder("rotate", triple);
        int rt = rotate.Argument(triple, "t");
        rotate.Assign(FunctionBuilder.ReturnPlace.Field(0), Copy(new Place(rt).Field(1))).Assign(FunctionBuilder.ReturnPlace.Field(1), Copy(new Place(rt).Field(2)))
              .Assign(FunctionBuilder.ReturnPlace.Field(2), Copy(new Place(rt).Field(0))).Return();
        functions.Add(rotate.Build());                                                                         // 4

        var main = new FunctionBuilder("main", Unit);
        int table = main.Local(IrType.Struct(1), "table", mutable: true), p = main.Local(Point, "p", mutable: true), r = main.Local(F64, "r"), n = main.Local(I32, "n");
        int turn = main.Local(new FunctionType([triple], triple), "turn"), t3 = main.Local(triple, "t", mutable: true);
        main.Assign(new Place(table).Field(0), Rvalue.FunctionRef(0)).Assign(new Place(table).Field(1), Rvalue.FunctionRef(2))
            .Assign(new Place(p).Field(0), Int(30)).Assign(new Place(p).Field(1), Int(12));
        int next = main.NewBlock();
        main.CallIndirect(Copy(new Place(table).Field(0)), [Float(1.5), Int(4, I64)], new Place(r), next);
        main.At(next);
        ShowBits(main, Copy(r));
        WasmVmTest.Invoke(main, 3, [Copy(new Place(table).Field(0)), Float(1.5), Int(4, I64)], new Place(r));
        ShowBits(main, Copy(r));
        main.Assign(new Place(table).Field(0), Rvalue.FunctionRef(1));
        WasmVmTest.Invoke(main, 3, [Copy(new Place(table).Field(0)), Float(1.5), Int(4, I64)], new Place(r));
        ShowBits(main, Copy(r));
        next = main.NewBlock();
        main.CallIndirect(Copy(new Place(table).Field(1)), [Copy(p)], new Place(n), next);
        main.At(next);
        WasmVmTest.Show(main, Copy(n), I32);
        main.Assign(turn, Rvalue.FunctionRef(4)).Assign(new Place(t3).Field(0), Int(1, I64)).Assign(new Place(t3).Field(1), Int(2, I64)).Assign(new Place(t3).Field(2), Int(3, I64));
        next = main.NewBlock();
        main.CallIndirect(Copy(turn), [Copy(t3)], new Place(t3), next);
        main.At(next);
        for (int field = 0; field < 3; field++)
            WasmVmTest.Show(main, Copy(new Place(t3).Field(field)), I64);
        main.Return();
        functions.Add(main.Build());
        var lines = Same("function values", new IrModule(structs, [.. functions]) { Name = "functions" });
        string Bits(double value) => BitConverter.DoubleToInt64Bits(value).ToString();
        Check("6, 24, -6.5, 42, then 2 3 1", lines.SequenceEqual([Bits(6), Bits(24), Bits(-6.5), "42", "2", "3", "1"]), string.Join(" ", lines));
    }

    /// <summary>A unit written as a constant is an argument like one read from a local.</summary>
    [Fact]
    public void A_unit_constant_is_an_argument()
    {
        var first = new FunctionBuilder("first", I64);
        first.Argument(Unit, "u");
        int a = first.Argument(I64, "a");
        first.Assign(FunctionBuilder.ReturnPlace, Copy(a)).Return();
        var main = new FunctionBuilder("main", Unit);
        int r = main.Local(I64, "r");
        WasmVmTest.Invoke(main, 0, [Const(0, Unit), Int(5, I64)], new Place(r));
        WasmVmTest.Show(main, Copy(r), I64);
        main.Return();
        var lines = Same("unit constant", new IrModule([], [first.Build(), main.Build()]) { Name = "unitconst" });
        Check("first((), 5) = 5", lines.SequenceEqual(["5"]), string.Join(" ", lines));
    }
}
