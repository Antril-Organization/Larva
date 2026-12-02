using System.Numerics;
using Larva.IR;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// The WebAssembly back end against the interpreter, on what programs are made of: calls (every kind of argument and
/// result, function values), structs and inline arrays, arrays and static data, optionals, globals, exceptions, and the
/// ownership each GC mode asks of the code (boxes and drop flags, reference counts and finalizers, pins, regions).
/// </summary>
public sealed class WasmProgramTests : WasmVmTest
{
    private static readonly IrType Unit = IrType.Unit, Bool = IrType.Bool, I8 = IrType.I8, I16 = IrType.I16, I32 = IrType.I32, I64 = IrType.I64,
        U8 = IrType.U8, U16 = IrType.U16, U32 = IrType.U32, U64 = IrType.U64, F32 = IrType.F32, F64 = IrType.F64, I128 = IrType.I128, U128 = IrType.U128;

    private static Place Ret => FunctionBuilder.ReturnPlace;

    // ── Calls ──────────────────────────────────────────────────────

    /// <summary>
    /// Arguments are laid out in the caller's frame and results written where the caller asks: narrow integers, bools and
    /// singles (in wasm locals in the callee), structs small and large (copied), 128-bit integers, a unit argument (no
    /// slot), arguments whose address is taken (kept in the frame), and results of every shape.
    /// </summary>
    [Fact]
    public void Calls_pass_and_return_every_kind_of_value()
    {
        var pair = IrType.Struct(0);
        var big = IrType.Struct(1);
        StructDef[] structs = [new("Pair", I8, F64), new("Big", I64, I32, I64, U8)];
        const int Narrow = 0, Flip = 1, Grow = 2, Wide = 3, UnitArg = 4, Addressed = 5, Half = 6, Small = 7, Flag = 8, Unsigned = 9;

        var narrow = new FunctionBuilder("narrow", I16);
        {
            int a = narrow.Argument(I8, "a"), b = narrow.Argument(U16, "b"), c = narrow.Argument(Bool, "c"), d = narrow.Argument(F32, "d");
            int t = narrow.Temp(I16);
            narrow.Assign(Ret, Rvalue.Cast(Copy(a), I16));
            foreach (int argument in new[] { b, c, d })
                narrow.Assign(t, Rvalue.Cast(Copy(argument), I16)).Assign(Ret, Rvalue.Binary(BinaryOp.Add, Copy(Ret), Copy(t)));
            narrow.Return();
        }
        var flip = new FunctionBuilder("flip", pair);
        {
            int p = flip.Argument(pair, "p");
            flip.Assign(Ret.Field(0), Rvalue.Unary(UnaryOp.Neg, Copy(new Place(p).Field(0))))
                .Assign(Ret.Field(1), Rvalue.Binary(BinaryOp.Mul, Copy(new Place(p).Field(1)), Float(2))).Return();
        }
        var grow = new FunctionBuilder("grow", big);
        {
            int b = grow.Argument(big, "b"), k = grow.Argument(I64, "k");
            grow.Assign(Ret, Copy(b))
                .Assign(Ret.Field(0), Rvalue.Binary(BinaryOp.Add, Copy(new Place(b).Field(0)), Copy(k)))
                .Assign(Ret.Field(3), Rvalue.Cast(Copy(k), U8)).Return();
        }
        var wide = new FunctionBuilder("wide", I128);
        {
            int a = wide.Argument(I128, "a"), b = wide.Argument(U128, "b");
            int t = wide.Temp(I128);
            wide.Assign(t, Rvalue.Cast(Copy(b), I128)).Assign(Ret, Rvalue.Binary(BinaryOp.Add, Copy(a), Copy(t))).Return();
        }
        var unitArg = new FunctionBuilder("unit_arg", I32);
        {
            unitArg.Argument(Unit, "nothing");
            int count = unitArg.Argument(I32, "n");
            unitArg.Assign(Ret, Rvalue.Binary(BinaryOp.Add, Copy(count), Int(1))).Return();
        }
        var addressed = new FunctionBuilder("addressed", I64) { Unsafe = true };
        {
            int a = addressed.Argument(I8, "a", mutable: true), b = addressed.Argument(U32, "b"), s = addressed.Argument(U16, "s"), longer = addressed.Argument(I64, "l");
            int p = addressed.Local(IrType.RefMut(I8), "p"), q = addressed.Local(IrType.Ref(U32), "q"), ps = addressed.Local(IrType.Ref(U16), "ps"), pl = addressed.Local(IrType.Ref(I64), "pl");
            int t = addressed.Temp(I64);
            addressed.Assign(p, Rvalue.RefMut(a)).Assign(q, Rvalue.Ref(b)).Assign(ps, Rvalue.Ref(s)).Assign(pl, Rvalue.Ref(longer))
                .Assign(new Place(p).Deref(), Rvalue.Binary(BinaryOp.Add, Copy(new Place(p).Deref()), Int(1, I8)))
                .Assign(Ret, Rvalue.Cast(Copy(a), I64));
            foreach (var place in new[] { new Place(q).Deref(), new Place(ps).Deref() })
                addressed.Assign(t, Rvalue.Cast(Copy(place), I64)).Assign(Ret, Rvalue.Binary(BinaryOp.Add, Copy(Ret), Copy(t)));
            addressed.Assign(Ret, Rvalue.Binary(BinaryOp.Add, Copy(Ret), Copy(new Place(pl).Deref()))).Return();
        }
        var half = new FunctionBuilder("half", F32);
        {
            int x = half.Argument(F32, "x");
            half.Assign(Ret, Rvalue.Binary(BinaryOp.Mul, Copy(x), Float32(0.5f))).Return();
        }
        var small = new FunctionBuilder("small", I8);
        small.Assign(Ret, Int(-5, I8)).Return();
        var flag = new FunctionBuilder("flag", Bool);
        {
            int x = flag.Argument(I32, "x");
            flag.Assign(Ret, Rvalue.Binary(BinaryOp.Gt, Copy(x), Int(3))).Return();
        }
        var unsigned = new FunctionBuilder("unsigned", U16);
        unsigned.Assign(Ret, Int(65535, U16)).Return();

        var f = new FunctionBuilder("main", Unit);
        int r16 = f.Local(I16, "r16"), p1 = f.Local(pair, "p1", mutable: true), p2 = f.Local(pair, "p2"), b1 = f.Local(big, "b1", mutable: true), b2 = f.Local(big, "b2");
        int w = f.Local(I128, "w"), exact = f.Local(Bool, "exact"), nothing = f.Local(Unit, "nothing"), n = f.Local(I32, "n"), l = f.Local(I64, "l"), h = f.Local(F32, "h");
        int s8 = f.Local(I8, "s8"), truth = f.Local(Bool, "truth"), u16 = f.Local(U16, "u16");
        Invoke(f, Narrow, [Int(-100, I8), Int(40000, U16), Bool(true), Float32(2.75f)], r16);
        Show(f, Copy(r16), I16);                                                // -100 + (40000 as i16 = -25536) + 1 + 2
        f.Assign(new Place(p1).Field(0), Int(7, I8)).Assign(new Place(p1).Field(1), Float(1.25));
        Invoke(f, Flip, [Copy(p1)], p2);
        Show(f, Copy(new Place(p2).Field(0)), I8);
        Show(f, Copy(new Place(p2).Field(1)), F64);
        f.Assign(new Place(b1).Field(0), Int(1L << 40, I64)).Assign(new Place(b1).Field(1), Int(-2)).Assign(new Place(b1).Field(2), Int(long.MinValue, I64)).Assign(new Place(b1).Field(3), Int(9, U8));
        Invoke(f, Grow, [Copy(b1), Int(300, I64)], b2);
        Show(f, Copy(new Place(b2).Field(0)), I64);
        Show(f, Copy(new Place(b2).Field(1)), I32);
        Show(f, Copy(new Place(b2).Field(2)), I64);
        Show(f, Copy(new Place(b2).Field(3)), U8);
        var sum = BigInteger.Pow(2, 64) + 3 - 5;
        Invoke(f, Wide, [Int(-5, I128), Int(BigInteger.Pow(2, 64) + 3, U128)], w);
        f.Assign(exact, Rvalue.Binary(BinaryOp.Eq, Copy(w), Int(sum, I128)));
        Show(f, Copy(exact), Bool);
        Invoke(f, UnitArg, [Copy(nothing), Int(41)], n);
        Show(f, Copy(n), I32);
        Invoke(f, Addressed, [Int(127, I8), Int(4_000_000_000, U32), Int(65535, U16), Int(-7, I64)], l);
        Show(f, Copy(l), I64);                                                  // -128 + 4000000000 + 65535 - 7
        Invoke(f, Half, [Float32(3f)], h);
        Show(f, Copy(h), F32);
        Invoke(f, Small, [], s8);
        Show(f, Copy(s8), I8);
        Invoke(f, Flag, [Int(4)], truth);
        Show(f, Copy(truth), Bool);
        Invoke(f, Unsigned, [], u16);
        Show(f, Copy(u16), U16);
        f.Return();
        var module = new IrModule(structs, [narrow.Build(), flip.Build(), grow.Build(), wide.Build(), unitArg.Build(), addressed.Build(), half.Build(), small.Build(), flag.Build(), unsigned.Build(), f.Build()]) { Name = "calls" };
        var lines = Same("calls", module);
        string[] expected = ["-25633", "-7", BitConverter.DoubleToInt64Bits(2.5).ToString(), ((1L << 40) + 300).ToString(), "-2", long.MinValue.ToString(), "44", "1", "42",
            (-128L + 4_000_000_000 + 65535 - 7).ToString(), BitConverter.DoubleToInt64Bits(1.5).ToString(), "-5", "1", "65535"];
        Check("the results are the expected ones", lines.SequenceEqual(expected), string.Join(" ", lines));
    }

    /// <summary>
    /// A function value is its slot in the module's table (made on first use, one per function) and a call through it a
    /// <c>call_indirect</c> of the one function type: stored, passed to another function and called.
    /// </summary>
    [Fact]
    public void Function_values_are_called_through_the_table()
    {
        var signature = new FunctionType([I64], I64);
        const int Twice = 0, Negate = 1, Apply = 2;
        var twice = new FunctionBuilder("twice", I64);
        twice.Assign(Ret, Rvalue.Binary(BinaryOp.Mul, Copy(twice.Argument(I64, "x")), Int(2, I64))).Return();
        var negate = new FunctionBuilder("negate", I64);
        negate.Assign(Ret, Rvalue.Unary(UnaryOp.Neg, Copy(negate.Argument(I64, "x")))).Return();
        var apply = new FunctionBuilder("apply", I64);
        {
            int g = apply.Argument(signature, "g"), x = apply.Argument(I64, "x");
            int done = apply.NewBlock();
            apply.CallIndirect(Copy(g), [Copy(x)], Ret, done);
            apply.At(done).Return();
        }
        var f = new FunctionBuilder("main", Unit);
        int fn = f.Local(signature, "fn", mutable: true), r = f.Local(I64, "r", mutable: true);
        foreach (int function in new[] { Twice, Negate, Twice })
        {
            f.Assign(fn, Rvalue.FunctionRef(function));
            Invoke(f, Apply, [Copy(fn), Int(21, I64)], r);
            Show(f, Copy(r), I64);
        }
        int next = f.NewBlock();
        f.CallIndirect(Copy(fn), [Copy(r)], r, next);
        f.At(next);
        Show(f, Copy(r), I64);
        f.Return();
        var lines = Same("function values", new IrModule([], [twice.Build(), negate.Build(), apply.Build(), f.Build()]) { Name = "values" });
        Check("apply(twice, 21), apply(negate, 21), apply(twice, 21), twice(42) = 42 -21 42 84", lines.SequenceEqual(["42", "-21", "42", "84"]), string.Join(" ", lines));
    }

    // ── Structs and arrays ─────────────────────────────────────────

    private static readonly StructDef[] Shapes = [new("Inner", I16, U8), new("Outer", I32, IrType.Struct(0), new FixedArrayType(I32, 4), F32)];
    private static readonly IrType Inner = IrType.Struct(0), Outer = IrType.Struct(1);

    /// <summary>
    /// Fields at their offsets (nested structs, narrow fields), inline arrays in a struct and of structs, indexed by
    /// integers of several widths (one of them kept in the frame), each index checked against the array's length;
    /// a struct is copied whole.
    /// </summary>
    [Fact]
    public void Structs_and_inline_arrays()
    {
        var f = new FunctionBuilder("main", Unit) { Unsafe = true };
        int o = f.Local(Outer, "o", mutable: true), copy = f.Local(Outer, "copy", mutable: true);
        int i = f.Local(I64, "i", mutable: true), j = f.Local(U8, "j", mutable: true), k = f.Local(I32, "k", mutable: true), pj = f.Local(IrType.RefMut(U8), "pj");
        var rows = new FixedArrayType(Inner, 3);
        int table = f.Local(rows, "table", mutable: true);
        f.Assign(o, Rvalue.Zero(Outer)).Assign(table, Rvalue.Zero(rows))
         .Assign(new Place(o).Field(0), Int(-9)).Assign(new Place(o).Field(1).Field(0), Int(-300, I16)).Assign(new Place(o).Field(1).Field(1), Int(200, U8))
         .Assign(new Place(o).Field(3), Float32(1.5f));
        for (int n = 0; n < 4; n++)
            f.Assign(i, Int(n, I64)).Assign(new Place(o).Field(2).Index(i), Int(n * n + 1));
        f.Assign(copy, Copy(o)).Assign(i, Int(3, I64)).Assign(new Place(copy).Field(2).Index(i), Int(99));
        Show(f, Copy(new Place(o).Field(0)), I32);
        Show(f, Copy(new Place(o).Field(1).Field(0)), I16);
        Show(f, Copy(new Place(o).Field(1).Field(1)), U8);
        Show(f, Copy(new Place(o).Field(3)), F32);
        f.Assign(pj, Rvalue.RefMut(j)); // j lives in the frame: the index is loaded from its slot
        for (int n = 0; n < 4; n++)
        {
            f.Assign(j, Int(n, U8));
            Show(f, Copy(new Place(o).Field(2).Index(j)), I32);
            Show(f, Copy(new Place(copy).Field(2).Index(j)), I32);
        }
        for (int n = 0; n < 3; n++)
        {
            f.Assign(k, Int(n))
             .Assign(new Place(table).Index(k).Field(0), Int(-n * 1000, I16)).Assign(new Place(table).Index(k).Field(1), Int(250 + n, U8));
        }
        for (int n = 2; n >= 0; n--)
        {
            f.Assign(k, Int(n));
            Show(f, Copy(new Place(table).Index(k).Field(0)), I16);
            Show(f, Copy(new Place(table).Index(k).Field(1)), U8);
        }
        f.Assign(new Place(table).Index(k), Copy(new Place(o).Field(1)));
        Show(f, Copy(new Place(table).Index(k).Field(0)), I16);
        f.Return();
        var lines = Same("structs", new IrModule(Shapes, [f.Build()]) { Name = "structs" });
        string[] expected = ["-9", "-300", "200", BitConverter.DoubleToInt64Bits(1.5).ToString(), "1", "1", "2", "2", "5", "5", "10", "99", "-2000", "252", "-1000", "251", "0", "250", "-300"];
        Check("the fields and elements are the expected ones", lines.SequenceEqual(expected), string.Join(" ", lines));
    }

    /// <summary>An index past an inline array's length is a panic that names the index and the length (the VM's error too).</summary>
    [Fact]
    public void Inline_array_indices_are_checked()
    {
        foreach (var (index, type) in new[] { (4L, I64), (200L, U8), (-1L, I32) })
        {
            var f = new FunctionBuilder("main", Unit);
            int o = f.Local(Outer, "o", mutable: true), i = f.Local(type, "i", mutable: true);
            f.Assign(o, Rvalue.Zero(Outer)).Assign(i, Int(3, type)).Assign(new Place(o).Field(2).Index(i), Int(8));
            Show(f, Copy(new Place(o).Field(2).Index(i)), I32);
            f.Assign(i, Int(index, type));
            Show(f, Copy(new Place(o).Field(2).Index(i)), I32);
            f.Return();
            // A negative index is a huge unsigned one: the runtime prints it as the i64 it was given.
            Panics($"index {index}", new IrModule(Shapes, [f.Build()]) { Name = "inline" }, $"index {index} out of bounds for length 4", ["8"], vmMessage: "out of bounds for inline array of length 4");
        }
    }

    /// <summary>
    /// Arrays: boxed and collected ones, of integers, bytes (stride 1) and structs (stride the padded size), indexed by
    /// i64 and i32 locals, their length; static data (the same layout, in the module's data segments).
    /// </summary>
    [Fact]
    public void Arrays_and_static_data()
    {
        var item = IrType.Struct(RuntimeFeaturePrograms.Structs.Length);
        var f = new FunctionBuilder("main", Unit) { Unsafe = true };
        int total = f.Local(I64, "total"), length = f.Local(U64, "length");
        int items = f.Local(IrType.Gc(new ArrayType(item)), "items"), bytes = f.Local(IrType.Box(new ArrayType(U8)), "bytes");
        int i = f.Local(I32, "i", mutable: true), l = f.Local(I64, "l", mutable: true), count = f.Local(U64, "count", mutable: true);
        int text = f.Local(IrType.Ref(new ArrayType(U8)), "text"), numbers = f.Local(IrType.Ref(new ArrayType(I64)), "numbers"), singles = f.Local(IrType.Ref(new ArrayType(F32)), "singles");
        Invoke(f, 0, [Int(10, I64)], total);
        Show(f, Copy(total), I64);                                              // squares(10) = 285
        Invoke(f, 1, [Int(77, I64)], length);
        Show(f, Copy(length), U64);
        f.Assign(items, Rvalue.NewArray(AllocKind.Gc, item, Int(5, I64))).Assign(bytes, Rvalue.NewArray(AllocKind.Box, U8, Int(4, I64)));
        for (int n = 0; n < 5; n++)
        {
            f.Assign(i, Int(n))
             .Assign(new Place(items).Deref().Index(i).Field(0), Int(n - 2, I8)).Assign(new Place(items).Deref().Index(i).Field(1), Float(n * 0.5));
        }
        for (int n = 4; n >= 0; n--)
        {
            f.Assign(i, Int(n));
            Show(f, Copy(new Place(items).Deref().Index(i).Field(0)), I8);
            Show(f, Copy(new Place(items).Deref().Index(i).Field(1)), F64);
        }
        f.Assign(count, Rvalue.Len(new Place(items).Deref()));
        Show(f, Copy(count), U64);
        for (int n = 0; n < 4; n++)
            f.Assign(l, Int(n, I64)).Assign(new Place(bytes).Deref().Index(l), Int(253 + n & 0xFF, U8));
        for (int n = 0; n < 4; n++)
        {
            f.Assign(l, Int(n, I64));
            Show(f, Copy(new Place(bytes).Deref().Index(l)), U8);
        }
        f.Assign(text, Rvalue.Static(0)).Assign(numbers, Rvalue.Static(1)).Assign(singles, Rvalue.Static(2));
        for (int n = 0; n < 3; n++)
        {
            f.Assign(l, Int(n, I64));
            Show(f, Copy(new Place(text).Deref().Index(l)), U8);
            Show(f, Copy(new Place(numbers).Deref().Index(l)), I64);
            Show(f, Copy(new Place(singles).Deref().Index(l)), F32);
        }
        f.Assign(count, Rvalue.Len(new Place(text).Deref()));
        Show(f, Copy(count), U64);
        f.Return();
        var module = new IrModule([.. RuntimeFeaturePrograms.Structs, new StructDef("Item", I8, F64)], [.. RuntimeFeaturePrograms.ArrayModule().Functions, f.Build()])
        {
            Name = "arrays",
            Data =
            [
                new StaticData(U8, [72, 105, 33]), new StaticData(I64, [-1, 1L << 40, 7]),
                new StaticData(F32, [BitConverter.SingleToUInt32Bits(1.5f), BitConverter.SingleToUInt32Bits(-2f), BitConverter.SingleToUInt32Bits(0.25f)]),
            ],
        };
        var lines = Same("arrays", module);
        Check("squares(10) = 285, len_of(77) = 77, then the elements", lines.Take(2).SequenceEqual(["285", "77"]) && lines.Length == 2 + 10 + 1 + 4 + 9 + 1, string.Join(" ", lines));
        Check("the bytes wrap (253 254 255 0) and the static text is H i !", lines.Skip(13).Take(4).SequenceEqual(["253", "254", "255", "0"]) && lines[17] == "72" && lines[20] == "105" && lines[^1] == "3",
            string.Join(" ", lines));
    }

    /// <summary>An index past an array's length, and a negative length, are panics that name the numbers.</summary>
    [Fact]
    public void Array_indices_and_lengths_are_checked()
    {
        var f = new FunctionBuilder("main", Unit);
        int r = f.Local(I64, "r");
        Show(f, Int(1, I64), I64);
        Invoke(f, 2, [], r);
        Show(f, Copy(r), I64);
        f.Return();
        Panics("oob()", new IrModule(RuntimeFeaturePrograms.Structs, [.. RuntimeFeaturePrograms.ArrayModule().Functions, f.Build()]) { Name = "oob" },
            "index 5 out of bounds for length 3", ["1"], vmMessage: "index 5 out of bounds for array of length 3");

        foreach (var kind in new[] { AllocKind.Box, AllocKind.Gc })
        {
            var g = new FunctionBuilder("main", Unit);
            int n = g.Local(I64, "n", mutable: true), array = g.Local(kind == AllocKind.Box ? IrType.Box(new ArrayType(I32)) : IrType.Gc(new ArrayType(I32)), "array");
            g.Assign(n, Int(-1, I64));
            Show(g, Copy(n), I64);
            g.Assign(array, Rvalue.NewArray(kind, I32, Copy(n)));
            Show(g, Copy(n), I64);
            g.Return();
            Panics($"{kind} [i32; -1]", new IrModule([], [g.Build()]) { Name = "negative" }, "invalid array length -1", ["-1"]);
        }
    }

    // ── Optionals ──────────────────────────────────────────────────

    /// <summary>A <c>?T</c> is its handle or zero: wrap, the null test, unwrap, and a use through it.</summary>
    [Fact]
    public void Optionals_wrap_test_and_unwrap()
    {
        var optional = new OptionalType(IrType.Gc(I64));
        var f = new FunctionBuilder("main", Unit) { Unsafe = true };
        int g = f.Local(IrType.Gc(I64), "g"), o = f.Local(optional, "o", mutable: true), u = f.Local(IrType.Gc(I64), "u"), isNull = f.Local(Bool, "isNull", mutable: true);
        f.Assign(g, Rvalue.Gc(Int(5, I64))).Assign(o, Rvalue.Wrap(Copy(g))).Assign(isNull, Rvalue.IsNull(o));
        Show(f, Copy(isNull), Bool);
        f.Assign(u, Rvalue.Unwrap(Copy(o))).Assign(new Place(u).Deref(), Int(6, I64));
        Show(f, Copy(new Place(g).Deref()), I64);
        Show(f, Copy(new Place(o).Deref()), I64);
        f.Assign(o, Rvalue.Zero(optional)).Assign(isNull, Rvalue.IsNull(o));
        Show(f, Copy(isNull), Bool);
        f.Return();
        var lines = Same("optionals", new IrModule([], [f.Build()]) { Name = "optionals" });
        Check("not null, 6 through both handles, then null", lines.SequenceEqual(["0", "6", "6", "1"]), string.Join(" ", lines));
    }

    /// <summary>Unwrapping a null, and using one, are "null reference" panics.</summary>
    [Fact]
    public void Null_optionals_panic_when_used()
    {
        var optional = new OptionalType(IrType.Gc(I64));
        foreach (bool unwrap in new[] { true, false })
        {
            var f = new FunctionBuilder("main", Unit) { Unsafe = true };
            int o = f.Local(optional, "o", mutable: true), u = f.Local(IrType.Gc(I64), "u"), x = f.Local(I64, "x");
            f.Assign(o, Rvalue.Zero(optional));
            Show(f, Int(3, I64), I64);
            if (unwrap)
                f.Assign(u, Rvalue.Unwrap(Copy(o))).Assign(x, Copy(new Place(u).Deref()));
            else
                f.Assign(x, Copy(new Place(o).Deref()));
            Show(f, Copy(x), I64);
            f.Return();
            Panics(unwrap ? "unwrap null" : "*null", new IrModule([], [f.Build()]) { Name = "null" }, "null reference", ["3"], vmMessage: "null");
        }
    }

    // ── Globals ────────────────────────────────────────────────────

    /// <summary>
    /// Globals of plain data live in the module's memory, with their initial values in data segments: integers of several
    /// widths, a double, a struct (copied whole) and a 128-bit integer, read and written from two functions.
    /// </summary>
    [Fact]
    public void Globals_are_read_and_written()
    {
        var pair = IrType.Struct(0);
        const int Count = 0, Ratio = 1, PairGlobal = 2, Small = 3, Big = 4, WideGlobal = 5;
        var huge = BigInteger.Pow(2, 100) + 1;
        var bump = new FunctionBuilder("bump", Unit);
        {
            int t = bump.Temp(I32);
            bump.Assign(t, Rvalue.ReadGlobal(Count)).Assign(t, Rvalue.Binary(BinaryOp.Add, Copy(t), Int(1))).StoreGlobal(Count, Copy(t)).Return();
        }
        var f = new FunctionBuilder("main", Unit);
        int count = f.Local(I32, "count", mutable: true), ratio = f.Local(F64, "ratio", mutable: true), p = f.Local(pair, "p", mutable: true), small = f.Local(I8, "small", mutable: true);
        int big = f.Local(U64, "big", mutable: true), w = f.Local(I128, "w", mutable: true), same = f.Local(Bool, "same", mutable: true), unit = f.Local(Unit, "unit");
        f.Assign(count, Rvalue.ReadGlobal(Count));
        Show(f, Copy(count), I32);
        Invoke(f, 0, [], unit);
        Invoke(f, 0, [], unit);
        f.Assign(count, Rvalue.ReadGlobal(Count));
        Show(f, Copy(count), I32);
        f.StoreGlobal(Count, Int(-7)).Assign(count, Rvalue.ReadGlobal(Count));
        Show(f, Copy(count), I32);
        f.Assign(ratio, Rvalue.ReadGlobal(Ratio));
        Show(f, Copy(ratio), F64);
        f.StoreGlobal(Ratio, Float(-0.5)).Assign(ratio, Rvalue.ReadGlobal(Ratio));
        Show(f, Copy(ratio), F64);
        f.Assign(p, Rvalue.ReadGlobal(PairGlobal));
        Show(f, Copy(new Place(p).Field(0)), I8);
        f.Assign(new Place(p).Field(0), Int(-4, I8)).Assign(new Place(p).Field(1), Float(8.5)).StoreGlobal(PairGlobal, Copy(p))
         .Assign(new Place(p).Field(0), Int(0, I8)).Assign(p, Rvalue.ReadGlobal(PairGlobal));
        Show(f, Copy(new Place(p).Field(0)), I8);
        Show(f, Copy(new Place(p).Field(1)), F64);
        f.Assign(small, Rvalue.ReadGlobal(Small));
        Show(f, Copy(small), I8);
        f.Assign(big, Rvalue.ReadGlobal(Big));
        Show(f, Copy(big), U64);
        f.StoreGlobal(Big, Int(ulong.MaxValue, U64)).Assign(big, Rvalue.ReadGlobal(Big));
        Show(f, Copy(big), U64);
        f.Assign(w, Rvalue.ReadGlobal(WideGlobal)).Assign(same, Rvalue.Binary(BinaryOp.Eq, Copy(w), Int(0, I128)));
        Show(f, Copy(same), Bool);
        f.StoreGlobal(WideGlobal, Int(huge, I128)).Assign(w, Rvalue.ReadGlobal(WideGlobal)).Assign(same, Rvalue.Binary(BinaryOp.Eq, Copy(w), Int(huge, I128)));
        Show(f, Copy(same), Bool);
        f.Return();
        var module = new IrModule([new StructDef("Pair", I8, F64)], [bump.Build(), f.Build()])
        {
            Name = "globals",
            Globals =
            [
                new GlobalDef("count", I32, 42), new GlobalDef("ratio", F64, BitConverter.DoubleToUInt64Bits(2.5)), new GlobalDef("pair", pair),
                new GlobalDef("small", I8, -3), new GlobalDef("big", U64), new GlobalDef("wide", I128),
            ],
        };
        var lines = Same("globals", module);
        string[] expected = ["42", "44", "-7", BitConverter.DoubleToInt64Bits(2.5).ToString(), BitConverter.DoubleToInt64Bits(-0.5).ToString(), "0", "-4", BitConverter.DoubleToInt64Bits(8.5).ToString(),
            "-3", "0", ulong.MaxValue.ToString(), "1", "1"];
        Check("initial values, then what was stored", lines.SequenceEqual(expected), string.Join(" ", lines));
    }

    // ── Exceptions ─────────────────────────────────────────────────

    /// <summary>
    /// Exceptions: thrown through a call and caught by type, passed on by a frame that owns a box (freed on the way),
    /// rethrown with resume, a handle as the payload, a clause of another type skipped; and thrown where the handlers are
    /// (a clause by type after one that does not match, a catch-all, a struct payload), and a resume caught in its own function.
    /// </summary>
    [Fact]
    public void Exceptions_are_thrown_caught_and_resumed()
    {
        var point = IrType.Struct(RuntimeFeaturePrograms.PointId);
        var fixture = RuntimeFeaturePrograms.ExceptionModule().Functions;
        int localThrow = fixture.Length, resumeHere = fixture.Length + 1;

        // fn local_throw(n: i32) -> i32: n < 0 throws 2.5 (caught as f64, after an i32 clause), 0 throws n (catch-all), else a Point (by type).
        var thrower = new FunctionBuilder("local_throw", I32);
        {
            int n = thrower.Argument(I32, "n");
            int c = thrower.Temp(Bool), e = thrower.Local(F64, "e"), pt = thrower.Local(point, "pt", mutable: true), caught = thrower.Local(point, "caught");
            int negative = thrower.NewBlock(), positive = thrower.NewBlock(), zero = thrower.NewBlock(), other = thrower.NewBlock();
            int onInt = thrower.NewBlock(), onFloat = thrower.NewBlock(), onAny = thrower.NewBlock(), onPoint = thrower.NewBlock();
            thrower.Assign(c, Rvalue.Binary(BinaryOp.Lt, Copy(n), Int(0))).If(Copy(c), negative, positive);
            thrower.At(negative).Throw(Float(2.5), new CatchClause(I32, onInt), new CatchClause(F64, onFloat));
            thrower.At(positive).Assign(c, Rvalue.Binary(BinaryOp.Eq, Copy(n), Int(0))).If(Copy(c), zero, other);
            thrower.At(zero).Throw(Copy(n), new CatchClause(null, onAny));
            thrower.At(other).Assign(new Place(pt).Field(0), Copy(n)).Assign(new Place(pt).Field(1), Int(1000)).Throw(Copy(pt), new CatchClause(F64, onFloat), new CatchClause(point, onPoint));
            thrower.At(onInt).Assign(Ret, Int(1)).Return();
            thrower.At(onFloat).Assign(e, Rvalue.Caught).Assign(Ret, Rvalue.Cast(Copy(e), I32)).Assign(Ret, Rvalue.Binary(BinaryOp.Add, Copy(Ret), Int(10))).Return();
            thrower.At(onAny).Assign(Ret, Int(99)).Return();
            thrower.At(onPoint).Assign(caught, Rvalue.Caught)
                .Assign(Ret, Rvalue.Binary(BinaryOp.Add, Copy(new Place(caught).Field(0)), Copy(new Place(caught).Field(1)))).Return();
        }
        // fn resume_here(n: i32) -> i32 { try { try { thrower(n) } catch (e: i32) { resume } } catch _ { 555 } }
        var resume = new FunctionBuilder("resume_here", I32);
        {
            int n = resume.Argument(I32, "n"), e = resume.Local(I32, "e");
            int ok = resume.NewBlock(), handler = resume.NewBlock(), outer = resume.NewBlock();
            resume.Call(RuntimeFeaturePrograms.ThrowerFn, [], [Copy(n)], Ret, ok, [new CatchClause(I32, handler)]);
            resume.At(ok).Return();
            resume.At(handler).Assign(e, Rvalue.Caught).Resume(new CatchClause(null, outer));
            resume.At(outer).Assign(Ret, Int(555)).Return();
        }
        var f = new FunctionBuilder("main", Unit);
        int r = f.Local(I32, "r", mutable: true);
        var calls = new (int Function, int? Argument)[]
        {
            (RuntimeFeaturePrograms.CallerFn, 5), (RuntimeFeaturePrograms.CallerFn, -5), (RuntimeFeaturePrograms.CatcherFn, 3), (RuntimeFeaturePrograms.CatcherFn, -3),
            (RuntimeFeaturePrograms.Caller2Fn, -7), (RuntimeFeaturePrograms.Caller2Fn, 4), (RuntimeFeaturePrograms.OwnerFn, 1), (RuntimeFeaturePrograms.OwnerFn, -1),
            (RuntimeFeaturePrograms.CatchGcFn, null), (RuntimeFeaturePrograms.CallerBoolFn, 3), (localThrow, -1), (localThrow, 0), (localThrow, 7), (resumeHere, -4), (resumeHere, 2),
        };
        foreach (var (function, argument) in calls)
        {
            Invoke(f, function, argument is { } value ? [Int(value)] : [], r);
            Show(f, Copy(r), I32);
        }
        f.Return();
        var lines = Same("exceptions", new IrModule(RuntimeFeaturePrograms.Structs, [.. fixture, thrower.Build(), resume.Build(), f.Build()]) { Name = "exceptions" });
        string[] expected = ["10", "5", "1", "-1", "93", "8", "2", "-1", "9", "6", "12", "99", "1007", "555", "4"];
        Check("each call gives its result", lines.SequenceEqual(expected), string.Join(" ", lines));
    }

    /// <summary>An exception nothing catches ends the program: exit code 1 and "unhandled exception", after what was printed.</summary>
    [Fact]
    public void An_unhandled_exception_ends_the_program()
    {
        var f = new FunctionBuilder("main", Unit);
        int r = f.Local(I32, "r");
        Show(f, Int(1, I64), I64);
        Invoke(f, RuntimeFeaturePrograms.CallerBoolFn, [Int(-3)], r); // only catches bool: the i32 passes through
        Show(f, Copy(r), I32);
        f.Return();
        var module = new IrModule(RuntimeFeaturePrograms.Structs, [.. RuntimeFeaturePrograms.ExceptionModule().Functions, f.Build()]) { Name = "unhandled" };
        string? vm = null;
        try { Vm(module); }
        catch (Larva.Runtime.Vm.UnhandledException e) { vm = e.Message; }
        Check("the VM reports the unhandled exception", vm is not null, "it ran");
        var (exit, output, errors) = WasmTests.Node(module);
        Check("exit code 1 and `larva: unhandled exception`", exit == 1 && errors.Contains("larva: unhandled exception"), $"exit {exit}: {errors}");
        Check("what came before was printed", WasmTests.Lines(output).SequenceEqual(["1"]), output);
    }

    // ── Ownership and the GC modes ─────────────────────────────────

    /// <summary>
    /// Arena mode: a region is entered and left around its allocations; an exception that leaves the function unwinds
    /// the regions it had open (to the depth it was entered at) on its way to the handler.
    /// </summary>
    [Fact]
    public void Arena_regions_are_left_and_unwound()
    {
        var fixture = RuntimeFeaturePrograms.ArenaExceptionModule();
        var f = new FunctionBuilder("main", Unit);
        int r = f.Local(I32, "r", mutable: true);
        Invoke(f, 1, [Int(4)], r);       // region_throw(4) = thrower(4) = 8
        Show(f, Copy(r), I32);
        Invoke(f, 2, [], r);             // region_catcher() = try { region_throw(-1) } catch _ { -1 }
        Show(f, Copy(r), I32);
        Invoke(f, 1, [Int(6)], r);
        Show(f, Copy(r), I32);
        f.Return();
        var lines = Same("regions", new IrModule(fixture.Structs, [.. fixture.Functions, f.Build()]) { Name = "regions" }, GcConfig.Arena);
        Check("8, -1 (caught, the region unwound), 12", lines.SequenceEqual(["8", "-1", "12"]), string.Join(" ", lines));
    }

    /// <summary>
    /// Reference counting: a copy of a handle is retained and what a place held is released when it is overwritten or
    /// its frame ends (fields of structs too), so finalizers run at once; a global is an owner; <c>==</c> and <c>!=</c>
    /// compare the handles and keep no reference.
    /// </summary>
    [Fact]
    public void Reference_counts_follow_copies_and_drops()
    {
        var lines = Same("reference counts", Counts(compare: false), GcConfig.RefCount);
        Check("the finalizers run as the counts reach zero", lines.SequenceEqual(["0", "0", "1", "6", "6", "1", "2", "7"]), string.Join(" ", lines));
    }

    /// <summary>The same program with <c>==</c> and <c>!=</c> on the handles first: they keep no reference, so the finalizers run at the same points.</summary>
    [Fact]
    public void Handle_comparisons_keep_no_reference()
    {
        var (exit, output, errors) = WasmTests.Node(Counts(compare: true), GcConfig.RefCount);
        Check("the module is valid and runs", exit == 0, errors);
        var lines = WasmTests.Lines(output);
        Check("== and != on handles, then the finalizers as the counts reach zero", lines.SequenceEqual(["1", "0", "0", "1", "0", "0", "1", "6", "6", "1", "2", "7"]), string.Join(" ", lines));
    }

    /// <summary>The VM is the reference: comparing handles must not keep them alive there either.</summary>
    [Fact]
    public void Handle_comparisons_keep_no_reference_in_the_vm()
    {
        var lines = WasmTests.Lines(Vm(Counts(compare: true), GcConfig.RefCount));
        Check("== and != on handles, then the finalizers as the counts reach zero", lines.SequenceEqual(["1", "0", "0", "1", "0", "0", "1", "6", "6", "1", "2", "7"]), string.Join(" ", lines));
    }

    private static IrModule Counts(bool compare)
    {
        var cell = IrType.Struct(0);
        var holder = IrType.Struct(1);
        var handle = IrType.Gc(cell);
        const int Fin = 0, Work = 1, Freed = 0, Held = 1;
        var fin = new FunctionBuilder("fin", Unit);
        {
            fin.Argument(handle, "dead");
            int t = fin.Temp(I32);
            fin.Assign(t, Rvalue.ReadGlobal(Freed)).Assign(t, Rvalue.Binary(BinaryOp.Add, Copy(t), Int(1))).StoreGlobal(Freed, Copy(t)).Return();
        }
        void Counted(FunctionBuilder f)
        {
            int t = f.Temp(I32);
            f.Assign(t, Rvalue.ReadGlobal(Freed));
            Show(f, Copy(t), I32);
        }
        var work = new FunctionBuilder("work", Unit);
        {
            int value = work.Local(cell, "value", mutable: true), finalizer = work.Local(new FunctionType([handle], Unit), "finalizer");
            int a = work.Local(handle, "a", mutable: true), b = work.Local(handle, "b", mutable: true), c = work.Local(handle, "c", mutable: true), d = work.Local(handle, "d", mutable: true);
            int h = work.Local(holder, "h", mutable: true), same = work.Local(Bool, "same", mutable: true);
            work.Assign(finalizer, Rvalue.FunctionRef(Fin))
                .Assign(new Place(value).Field(0), Int(5)).Assign(a, Rvalue.Gc(Copy(value), Copy(finalizer))).Assign(b, Copy(a))
                .Assign(new Place(value).Field(0), Int(6)).Assign(c, Rvalue.Gc(Copy(value), Copy(finalizer)));
            foreach (var (op, left, right) in compare ? new[] { (BinaryOp.Eq, a, b), (BinaryOp.Ne, a, b), (BinaryOp.Eq, a, c), (BinaryOp.Ne, a, c) } : [])
            {
                work.Assign(same, Rvalue.Binary(op, Copy(left), Copy(right)));
                Show(work, Copy(same), Bool);
            }
            Counted(work);                                                     // 0
            work.Assign(a, Copy(c));                                           // the first cell is still b's
            Counted(work);                                                     // 0
            work.Assign(b, Copy(c));                                           // nothing holds the first cell: its finalizer runs
            Counted(work);                                                     // 1
            work.Assign(new Place(h).Field(0), Copy(c)).Assign(new Place(h).Field(1), Int(3));
            Show(work, Copy(new Place(h).Field(0).Deref().Field(0)), I32);     // 6
            work.StoreGlobal(Held, Copy(c)).Assign(d, Rvalue.ReadGlobal(Held));
            Show(work, Copy(new Place(d).Deref().Field(0)), I32);              // 6
            work.Assign(new Place(value).Field(0), Int(7)).Assign(d, Rvalue.Gc(Copy(value), Copy(finalizer))).StoreGlobal(Held, Copy(d));
            Counted(work);                                                     // 1: the second cell is still a's, b's, c's and h's
            work.Return();
        }
        var f = new FunctionBuilder("main", Unit);
        int unit = f.Local(Unit, "unit"), last = f.Local(handle, "last");
        Invoke(f, Work, [], unit);
        Counted(f);                                                            // 2: work's frame released the second cell; the global holds the third
        f.Assign(last, Rvalue.ReadGlobal(Held));
        Show(f, Copy(new Place(last).Deref().Field(0)), I32);                  // 7
        f.Return();
        return new IrModule([new StructDef("Cell", I32) { Mutable = true }, new StructDef("Holder", handle, I32)], [fin.Build(), work.Build(), f.Build()])
        {
            Name = "counts",
            Globals = [new GlobalDef("freed", I32), new GlobalDef("held", handle)],
        };
    }

    /// <summary>
    /// Boxes are freed by their owner, guarded by drop flags (clear once the box is moved out): on reassignment, at
    /// StorageDead, at a Drop, at the return, in a struct's field, in an optional, and as an argument the callee owns.
    /// Raw allocations are freed by hand.
    /// </summary>
    [Fact]
    public void Boxes_are_owned_and_freed()
    {
        var point = IrType.Struct(0);
        var owner = IrType.Struct(1);
        const int Take = 0;
        var take = new FunctionBuilder("take", I32);
        {
            int given = take.Argument(IrType.Box(point), "b");
            take.Assign(Ret, Rvalue.Binary(BinaryOp.Add, Copy(new Place(given).Deref().Field(0)), Copy(new Place(given).Deref().Field(1)))).Return();
        }
        var f = new FunctionBuilder("main", Unit) { Unsafe = true };
        int p = f.Local(point, "p", mutable: true), b = f.Local(IrType.Box(point), "b", mutable: true), r = f.Local(I32, "r", mutable: true);
        int o = f.Local(owner, "o", mutable: true), scoped = f.Local(IrType.Box(I64), "scoped", mutable: true), dropped = f.Local(IrType.Box(I64), "dropped", mutable: true);
        var optional = new OptionalType(IrType.Box(I32));
        int inner = f.Local(IrType.Box(I32), "inner", mutable: true), maybe = f.Local(optional, "maybe", mutable: true), isNull = f.Local(Bool, "isNull", mutable: true);
        int raw = f.Local(IrType.PtrMut(I64), "raw");
        f.Assign(new Place(p).Field(0), Int(3)).Assign(new Place(p).Field(1), Int(4)).Assign(b, Rvalue.Box(Copy(p)));
        Show(f, Copy(new Place(b).Deref().Field(1)), I32);
        f.Assign(new Place(p).Field(0), Int(30)).Assign(b, Rvalue.Box(Copy(p)));              // the first box is freed
        Show(f, Copy(new Place(b).Deref().Field(0)), I32);
        Invoke(f, Take, [Move(b)], r);                                                          // take owns it now: b's flag is clear
        Show(f, Copy(r), I32);
        f.Assign(b, Rvalue.Box(Copy(p)));                                                       // initialized again
        Show(f, Copy(new Place(b).Deref().Field(0)), I32);
        f.Assign(new Place(o).Field(0), Int(1)).Assign(new Place(o).Field(1), Rvalue.Box(Int(9)));
        Show(f, Copy(new Place(o).Field(1).Deref()), I32);
        f.Assign(new Place(o).Field(1), Rvalue.Box(Int(10)));
        Show(f, Copy(new Place(o).Field(1).Deref()), I32);
        f.StorageLive(scoped).Assign(scoped, Rvalue.Box(Int(77, I64)));
        Show(f, Copy(new Place(scoped).Deref()), I64);
        f.StorageDead(scoped);
        f.Assign(dropped, Rvalue.Box(Int(88, I64)));
        Show(f, Copy(new Place(dropped).Deref()), I64);
        int afterDrop = f.NewBlock();
        f.Drop(dropped, afterDrop);
        f.At(afterDrop).Assign(inner, Rvalue.Box(Int(5))).Assign(maybe, Rvalue.Wrap(Move(inner))).Assign(isNull, Rvalue.IsNull(maybe));
        Show(f, Copy(isNull), Bool);
        f.Assign(raw, Rvalue.Alloc(Int(123, I64))).Assign(new Place(raw).Deref(), Rvalue.Binary(BinaryOp.Add, Copy(new Place(raw).Deref()), Int(1, I64)));
        Show(f, Copy(new Place(raw).Deref()), I64);
        f.Free(raw).Return();
        var module = new IrModule([new StructDef("Point", I32, I32), new StructDef("Owner", I32, IrType.Box(I32))], [take.Build(), f.Build()]) { Name = "boxes" };
        foreach (var gc in new[] { GcConfig.Manual, GcConfig.Default })
        {
            var lines = Same($"boxes ({gc.Mode})", module, gc);
            Check($"{gc.Mode}: 4 30 34 30 9 10 77 88 0 124", lines.SequenceEqual(["4", "30", "34", "30", "9", "10", "77", "88", "0", "124"]), string.Join(" ", lines));
        }
    }

    /// <summary>
    /// A moving collector: a reference into a collected object pins the object while the frame lives (one pin per site,
    /// given back on the next pass of a loop, at the return, and when an exception leaves the frame).
    /// </summary>
    [Fact]
    public void References_into_collected_objects_pin_them()
    {
        var point = IrType.Struct(RuntimeFeaturePrograms.PointId);
        var handle = IrType.Gc(point);
        const int Thrower = 0, Poke = 1, PokeThrow = 2, Guarded = 3;
        // fn poke(g: gc Point) -> i32 { for i in 0..3 { r = &mut g.y; *r += 50; gc.request() } q = &g.x; *q + g.y }
        var poke = new FunctionBuilder("poke", I32) { Unsafe = true };
        {
            int g = poke.Argument(handle, "g");
            int r = poke.Local(IrType.RefMut(I32), "r", mutable: true), q = poke.Local(IrType.Ref(I32), "q"), i = poke.Local(I32, "i", mutable: true), c = poke.Temp(Bool), unit = poke.Temp(Unit);
            int head = poke.NewBlock(), body = poke.NewBlock(), done = poke.NewBlock();
            poke.Assign(i, Int(0)).Goto(head);
            poke.At(head).Assign(c, Rvalue.Binary(BinaryOp.Lt, Copy(i), Int(3))).If(Copy(c), body, done);
            poke.At(body).Assign(r, Rvalue.RefMut(new Place(g).Deref().Field(1)))
                .Assign(new Place(r).Deref(), Rvalue.Binary(BinaryOp.Add, Copy(new Place(r).Deref()), Int(50)))
                .Assign(unit, new IntrinsicRvalue("gc.request", []))
                .Assign(i, Rvalue.Binary(BinaryOp.Add, Copy(i), Int(1))).Goto(head);
            poke.At(done).Assign(q, Rvalue.Ref(new Place(g).Deref().Field(0)))
                .Assign(Ret, Rvalue.Binary(BinaryOp.Add, Copy(new Place(q).Deref()), Copy(new Place(g).Deref().Field(1)))).Return();
        }
        // fn poke_throw(g: gc Point, n: i32) -> i32 { r = &g.x; t = thrower(n); *r + t }
        var pokeThrow = new FunctionBuilder("poke_throw", I32) { Unsafe = true };
        {
            int g = pokeThrow.Argument(handle, "g"), n = pokeThrow.Argument(I32, "n");
            int r = pokeThrow.Local(IrType.Ref(I32), "r"), t = pokeThrow.Local(I32, "t");
            pokeThrow.Assign(r, Rvalue.Ref(new Place(g).Deref().Field(0)));
            Invoke(pokeThrow, Thrower, [Copy(n)], t);
            pokeThrow.Assign(Ret, Rvalue.Binary(BinaryOp.Add, Copy(new Place(r).Deref()), Copy(t))).Return();
        }
        // fn guarded(g: gc Point, n: i32) -> i32 { try { poke_throw(g, n) } catch _ { -1 } }
        var guarded = new FunctionBuilder("guarded", I32);
        {
            int g = guarded.Argument(handle, "g"), n = guarded.Argument(I32, "n");
            int ok = guarded.NewBlock(), handler = guarded.NewBlock();
            guarded.Call(PokeThrow, [], [Copy(g), Copy(n)], Ret, ok, [new CatchClause(null, handler)]);
            guarded.At(ok).Return();
            guarded.At(handler).Assign(Ret, Int(-1)).Return();
        }
        var f = new FunctionBuilder("main", Unit);
        int p = f.Local(point, "p", mutable: true), h = f.Local(handle, "h"), result = f.Local(I32, "result", mutable: true);
        f.Assign(new Place(p).Field(0), Int(7)).Assign(new Place(p).Field(1), Int(1)).Assign(h, Rvalue.Gc(Copy(p)));
        Invoke(f, Poke, [Copy(h)], result);
        Show(f, Copy(result), I32);                                             // 7 + 151
        Invoke(f, Guarded, [Copy(h), Int(5)], result);
        Show(f, Copy(result), I32);                                             // 7 + 10
        Invoke(f, Guarded, [Copy(h), Int(-5)], result);
        Show(f, Copy(result), I32);                                             // -1
        Show(f, Copy(new Place(h).Deref().Field(1)), I32);                      // 151
        f.Return();
        var module = new IrModule(RuntimeFeaturePrograms.Structs, [RuntimeFeaturePrograms.Thrower(), poke.Build(), pokeThrow.Build(), guarded.Build(), f.Build()]) { Name = "pins" };
        var lines = Same("pins", module);
        Check("158 17 -1 151", lines.SequenceEqual(["158", "17", "-1", "151"]), string.Join(" ", lines));
    }

    // ── The rest ───────────────────────────────────────────────────

    /// <summary>SizeOf (the layout's size), a handle cast to a base class (the same handle), and a switch over its targets.</summary>
    [Fact]
    public void Sizes_handle_casts_and_switches()
    {
        var baseType = IrType.Struct(0);
        var derived = IrType.Struct(1);
        var f = new FunctionBuilder("main", Unit);
        int size = f.Local(I64, "size", mutable: true), d = f.Local(derived, "d", mutable: true), handle = f.Local(IrType.Gc(derived), "handle"), up = f.Local(IrType.Gc(baseType), "up");
        int which = f.Local(U8, "which", mutable: true);
        foreach (var type in new[] { I8, I32, F64, I128, derived, new FixedArrayType(I16, 5), IrType.Gc(derived) })
        {
            f.Assign(size, Rvalue.SizeOf(type));
            Show(f, Copy(size), I64);
        }
        f.Assign(new Place(d).Field(0), Int(11)).Assign(new Place(d).Field(1), Int(22, I64)).Assign(handle, Rvalue.Gc(Copy(d))).Assign(up, Rvalue.HandleCast(Copy(handle), IrType.Gc(baseType)));
        Show(f, Copy(new Place(up).Deref().Field(0)), I32);
        foreach (int value in new[] { 0, 1, 2, 3, 200 })
        {
            int zero = f.NewBlock(), one = f.NewBlock(), two = f.NewBlock(), other = f.NewBlock(), next = f.NewBlock();
            f.Assign(which, Int(value, U8)).Switch(Copy(which), [zero, one, two], other);
            foreach (var (block, shown) in new[] { (zero, 100), (one, 101), (two, 102), (other, -1) })
            {
                f.At(block);
                Show(f, Int(shown, I64), I64);
                f.Goto(next);
            }
            f.At(next);
        }
        f.Return();
        var module = new IrModule([new StructDef("Base", I32) { Mutable = true }, new StructDef("Derived", I32, I64) { Mutable = true, Base = new StructType(0) }], [f.Build()]) { Name = "rest" };
        var lines = Same("sizes", module);
        Check("sizes 1 4 8 16 16 10 8, the base's field, then the switch", lines.SequenceEqual(["1", "4", "8", "16", "16", "10", "8", "11", "100", "101", "102", "-1", "-1"]), string.Join(" ", lines));
    }

    /// <summary>An <c>unreachable</c> that is reached is a panic.</summary>
    [Fact]
    public void Unreachable_code_panics()
    {
        var f = new FunctionBuilder("main", Unit);
        int flag = f.Local(Bool, "flag", mutable: true);
        int bad = f.NewBlock(), good = f.NewBlock();
        Show(f, Int(2, I64), I64);
        f.Assign(flag, Bool(true)).If(Copy(flag), bad, good);
        f.At(bad).Unreachable();
        f.At(good).Return();
        Panics("unreachable", new IrModule([], [f.Build()]) { Name = "unreachable" }, "unreachable code", ["2"], vmMessage: "trap");
    }
}
