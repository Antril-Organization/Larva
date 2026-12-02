using System.Numerics;
using Larva.IR;
using Larva.Runtime.Vm;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// What an instantiation of a function with requirements becomes: a requirement met by a constant (<c>T.Zero</c>) or by a
/// conversion (<c>T.Wide(x)</c>) is the constant or the cast itself, operations on constants are worked out, a branch on a
/// known condition is the branch taken; and what keeps the code as it was written (a borrow, a trap that must stay, a
/// getter that is not a constant). Each instance is run, and the ones that fold are read.
/// </summary>
public sealed class MonomorphizerConstantTests
{
    private static readonly IrType Unit = IrType.Unit, I32 = IrType.I32, I64 = IrType.I64, F64 = IrType.F64, F128 = IrType.F128, U8 = IrType.U8, Bool = IrType.Bool;
    private static readonly IrType T = IrType.Param(0);
    private static readonly Requirement Zero = new("Zero", [], T), One = new("One", [], T), Wide = new("Wide", [T], I64);
    private static readonly Requirement Plus = new("op+", [T, T], T), Divide = new("op/", [T, T], T), Equal = new("op==", [T, T], Bool), Less = new("op<", [T, T], Bool);

    /// <summary>A module in the making: functions by name, and which of them meet a requirement.</summary>
    private sealed class Program
    {
        public readonly List<IrFunction> Functions = [];
        public readonly List<Implementation> Implementations = [];

        public int Add(IrFunction function, string? implements = null)
        {
            Functions.Add(function);
            if (implements is not null)
                Implementations.Add(new Implementation(implements, Functions.Count - 1));
            return Functions.Count - 1;
        }

        public int Index(string name) => Functions.FindIndex(f => f.Name == name);
    }

    /// <summary>A generic function being written: each requirement used ends a block, and the body goes on in the next.</summary>
    private sealed class Generic
    {
        public readonly FunctionBuilder F;
        private readonly Dictionary<Requirement, int> required = [];

        public Generic(string name, IrType result, TypeConstraint? constraint = null, bool isUnsafe = false)
        {
            F = new FunctionBuilder(name, result) { Unsafe = isUnsafe };
            F.Generic("T", constraint);
        }

        /// <summary><c>destination = require T.requirement(arguments)</c></summary>
        public Generic Require(Requirement requirement, Place destination, params Operand[] arguments)
        {
            if (!required.TryGetValue(requirement, out int index))
                required[requirement] = index = F.Require(0, requirement);
            int next = F.NewBlock();
            F.CallRequired(0, index, arguments, destination, next);
            F.At(next);
            return this;
        }
    }

    private static IrFunction Constant(string name, IrType type, Operand value)
    {
        var f = new FunctionBuilder(name, type);
        f.Assign(FunctionBuilder.ReturnPlace, value).Return();
        return f.Build();
    }

    private static Program Build()
    {
        var program = new Program();

        // ── What meets the requirements, type by type ──
        // i32: Zero after a jump; One through another getter.
        var zero = new FunctionBuilder("i32_zero", I32);
        int end = zero.NewBlock();
        zero.Assign(FunctionBuilder.ReturnPlace, Int(0)).Goto(end);
        zero.At(end).Return();
        program.Add(zero.Build(), "Zero");
        int unit = program.Add(Constant("i32_unit", I32, Int(1)));
        var one = new FunctionBuilder("i32_one", I32);
        end = one.NewBlock();
        one.Call(unit, [], FunctionBuilder.ReturnPlace, end);
        one.At(end).Return();
        program.Add(one.Build(), "One");
        program.Add(Constant("f64_zero", F64, Float(0.0)), "Zero");
        program.Add(Constant("f64_one", F64, Float(1.0)), "One");
        program.Add(Constant("f128_zero", F128, FloatBits(SoftFloat.FromInteger(0, FloatFormat.Quad), F128)), "Zero");
        program.Add(Constant("f128_one", F128, FloatBits(SoftFloat.FromInteger(1, FloatFormat.Quad), F128)), "One");
        // i64: getters that are code, not a constant: One through a local, Zero at the end of a long walk.
        var local = new FunctionBuilder("i64_one", I64);
        int held = local.Local(I64, "held");
        local.Assign(held, Int(1, I64)).Assign(FunctionBuilder.ReturnPlace, Copy(held)).Return();
        program.Add(local.Build(), "One");
        var walk = new FunctionBuilder("i64_zero", I64);
        for (int step = 0; step < 7; step++)
        {
            int next = walk.NewBlock();
            walk.Goto(next);
            walk.At(next);
        }
        walk.Assign(FunctionBuilder.ReturnPlace, Int(0, I64)).Return();
        program.Add(walk.Build(), "Zero");

        // Wide(x) -> i64: a cast after a jump (i32), the value itself (i64), another conversion called (f64), real code (u8).
        var fromI32 = new FunctionBuilder("i32_wide", I64);
        int x = fromI32.Argument(I32, "x"), copy = fromI32.Local(I32, "copy");
        end = fromI32.NewBlock();
        fromI32.Goto(end);
        fromI32.At(end).StorageLive(copy).Assign(copy, Copy(x)).Assign(FunctionBuilder.ReturnPlace, Rvalue.Cast(Copy(copy), I64)).Return();
        program.Add(fromI32.Build(), "Wide");
        var fromI64 = new FunctionBuilder("i64_wide", I64);
        x = fromI64.Argument(I64, "x");
        fromI64.Assign(FunctionBuilder.ReturnPlace, Copy(x)).Return();
        program.Add(fromI64.Build(), "Wide");
        var truncate = new FunctionBuilder("f64_trunc", I64);
        x = truncate.Argument(F64, "x");
        truncate.Assign(FunctionBuilder.ReturnPlace, Rvalue.Cast(Copy(x), I64)).Return();
        int truncateFn = program.Add(truncate.Build());
        var fromF64 = new FunctionBuilder("f64_wide", I64);
        x = fromF64.Argument(F64, "x");
        end = fromF64.NewBlock();
        fromF64.Call(truncateFn, [Copy(x)], FunctionBuilder.ReturnPlace, end);
        fromF64.At(end).Return();
        program.Add(fromF64.Build(), "Wide");
        var fromU8 = new FunctionBuilder("u8_wide", I64);
        x = fromU8.Argument(U8, "x");
        int wide = fromU8.Local(I64, "wide");
        fromU8.Assign(wide, Rvalue.Cast(Copy(x), I64)).Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(wide), Int(1, I64))).Return();
        program.Add(fromU8.Build(), "Wide");

        // ── Generic functions ──
        // fn half_is_zero<T>() -> bool { T.One / (T.One + T.One) == T.Zero }
        {
            var g = new Generic("half_is_zero", Bool, TypeConstraint.Copy);
            int z = g.F.Local(T, "z"), o = g.F.Local(T, "o"), two = g.F.Local(T, "two"), half = g.F.Local(T, "half");
            g.Require(Zero, z).Require(One, o).Require(Plus, two, Copy(o), Copy(o)).Require(Divide, half, Copy(o), Copy(two))
             .Require(Equal, FunctionBuilder.ReturnPlace, Copy(half), Copy(z)).F.Return();
            program.Add(g.F.Build());
        }
        // fn pick<T>() -> i32 { if T.One / (T.One + T.One) == T.Zero { 10 } else { 20 } }
        {
            var g = new Generic("pick", I32, TypeConstraint.Copy);
            int z = g.F.Local(T, "z"), o = g.F.Local(T, "o"), two = g.F.Local(T, "two"), half = g.F.Local(T, "half"), none = g.F.Local(Bool, "none");
            int whole = g.F.NewBlock(), fraction = g.F.NewBlock();
            g.Require(Zero, z).Require(One, o).Require(Plus, two, Copy(o), Copy(o)).Require(Divide, half, Copy(o), Copy(two)).Require(Equal, none, Copy(half), Copy(z))
             .F.If(Copy(none), whole, fraction);
            g.F.At(whole).Assign(FunctionBuilder.ReturnPlace, Int(10)).Return();
            g.F.At(fraction).Assign(FunctionBuilder.ReturnPlace, Int(20)).Return();
            program.Add(g.F.Build());
        }
        // fn sign<T>(x: T) -> i32 { if x < T.Zero { -1 } else { 1 } }
        {
            var g = new Generic("sign", I32, TypeConstraint.Copy);
            int value = g.F.Argument(T, "x"), z = g.F.Local(T, "z"), negative = g.F.Local(Bool, "negative");
            int below = g.F.NewBlock(), above = g.F.NewBlock();
            g.Require(Zero, z).Require(Less, negative, Copy(value), Copy(z)).F.If(Copy(negative), below, above);
            g.F.At(below).Assign(FunctionBuilder.ReturnPlace, Int(-1)).Return();
            g.F.At(above).Assign(FunctionBuilder.ReturnPlace, Int(1)).Return();
            program.Add(g.F.Build());
        }
        // fn ratio<T>() -> T { T.One / T.Zero }
        {
            var g = new Generic("ratio", T, TypeConstraint.Copy);
            int z = g.F.Local(T, "z"), o = g.F.Local(T, "o");
            g.Require(Zero, z).Require(One, o).Require(Divide, FunctionBuilder.ReturnPlace, Copy(o), Copy(z)).F.Return();
            program.Add(g.F.Build());
        }
        // fn mask<T: integer>() -> T { T.One & T.One }
        {
            var g = new Generic("mask", T, TypeConstraint.Integer);
            int o = g.F.Local(T, "o");
            g.Require(One, o).F.Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.And, Copy(o), Copy(o))).Return();
            program.Add(g.F.Build());
        }
        // fn kept<T: plain>() -> T { let o = T.One; let r = &o; *r }
        {
            var g = new Generic("kept", T, TypeConstraint.Plain);
            int o = g.F.Local(T, "o"), r = g.F.Local(IrType.Ref(T), "r");
            g.Require(One, o).F.Assign(r, Rvalue.Ref(o)).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(r).Deref())).Return();
            program.Add(g.F.Build());
        }
        // fn moved<T>() -> T { let o = T.One; move o }
        {
            var g = new Generic("moved", T);
            int o = g.F.Local(T, "o");
            g.Require(One, o).F.Assign(FunctionBuilder.ReturnPlace, Move(o)).Return();
            program.Add(g.F.Build());
        }
        // fn widen<T: copy>(x: T) -> i64 { let t = x; let w = T.Wide(t); w }
        {
            var g = new Generic("widen", I64, TypeConstraint.Copy);
            int value = g.F.Argument(T, "x"), t = g.F.Local(T, "t"), w = g.F.Local(I64, "w");
            g.F.Assign(t, Copy(value));
            g.Require(Wide, w, Copy(t)).F.Assign(FunctionBuilder.ReturnPlace, Copy(w)).Return();
            program.Add(g.F.Build());
        }
        int hundred = program.Add(Constant("hundred", I64, Int(100, I64)));
        // fn via<T: copy>(x: T) -> i64 { let r = hundred(); let y = r; y + T.Wide(x) }
        {
            var g = new Generic("via", I64, TypeConstraint.Copy);
            int value = g.F.Argument(T, "x"), r = g.F.Local(I64, "r"), y = g.F.Local(I64, "y"), w = g.F.Local(I64, "w");
            int after = g.F.NewBlock();
            g.F.Call(hundred, [], r, after);
            g.F.At(after).Assign(y, Copy(r));
            g.Require(Wide, w, Copy(value)).F.Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(y), Copy(w))).Return();
            program.Add(g.F.Build());
        }
        // unsafe fn freeing<T: copy>(p: *mut i32) -> T { let o = T.One; free(p); o }
        {
            var g = new Generic("freeing", T, TypeConstraint.Copy, isUnsafe: true);
            int p = g.F.Argument(IrType.PtrMut(I32), "p"), o = g.F.Local(T, "o");
            g.Require(One, o).F.Free(p).Assign(FunctionBuilder.ReturnPlace, Copy(o)).Return();
            program.Add(g.F.Build());
        }
        // fn thrower<T: copy>() -> T { throw T.One }
        int thrower;
        {
            var g = new Generic("thrower", T, TypeConstraint.Copy);
            int o = g.F.Local(T, "o");
            g.Require(One, o).F.Throw(Copy(o));
            thrower = program.Add(g.F.Build());
        }
        // fn dropper<T: copy>(b: box i32) -> T { let o = T.One; drop(b); o }
        {
            var g = new Generic("dropper", T, TypeConstraint.Copy);
            int b = g.F.Argument(IrType.Box(I32), "b"), o = g.F.Local(T, "o");
            int after = g.F.NewBlock();
            g.Require(One, o).F.Drop(b, after);
            g.F.At(after).Assign(FunctionBuilder.ReturnPlace, Copy(o)).Return();
            program.Add(g.F.Build());
        }
        // fn catcher<T: copy>() -> T { let o = T.One; thrower::<T>() catch e: T => { if e == o { e + o } else { resume } } }
        {
            var g = new Generic("catcher", T, TypeConstraint.Copy);
            int o = g.F.Local(T, "o"), e = g.F.Local(T, "e", mutable: true), same = g.F.Local(Bool, "same");
            int normal = g.F.NewBlock(), handler = g.F.NewBlock(), add = g.F.NewBlock(), again = g.F.NewBlock();
            g.Require(One, o).F.Call(thrower, [T], [], FunctionBuilder.ReturnPlace, normal, [new CatchClause(T, handler)]);
            g.F.At(normal).Return();
            g.F.At(handler).Assign(e, Rvalue.Caught);
            g.Require(Equal, same, Copy(e), Copy(o)).F.If(Copy(same), add, again);
            g.F.At(add);
            g.Require(Plus, FunctionBuilder.ReturnPlace, Copy(e), Copy(o)).F.Return();
            g.F.At(again).Resume();
            program.Add(g.F.Build());
        }
        // fn indirect<T: copy>(f: fn(T) -> T) -> T { f(T.One) }
        {
            var g = new Generic("indirect", T, TypeConstraint.Copy);
            int f = g.F.Argument(new FunctionType([T], T), "f"), o = g.F.Local(T, "o");
            int after = g.F.NewBlock();
            g.Require(One, o).F.CallIndirect(Copy(f), [Copy(o)], FunctionBuilder.ReturnPlace, after);
            g.F.At(after).Return();
            program.Add(g.F.Build());
        }
        var negate = new FunctionBuilder("negate", I32);
        x = negate.Argument(I32, "x");
        negate.Assign(FunctionBuilder.ReturnPlace, Rvalue.Unary(UnaryOp.Neg, Copy(x))).Return();
        program.Add(negate.Build());

        // ── What uses them: one call of each instance (their results are read from the host) ──
        var uses = new FunctionBuilder("uses", Unit);
        void Use(string name, IrType type, IrType result, params Operand[] arguments)
        {
            int into = uses.Local(result), next = uses.NewBlock();
            uses.Call(program.Index(name), [type], arguments, into, next);
            uses.At(next);
        }
        foreach (var type in new[] { I32, F64, F128, I64 })
            Use("half_is_zero", type, Bool);
        Use("pick", I32, I32);
        Use("pick", F64, I32);
        Use("sign", I32, I32, Int(-5));
        Use("sign", F64, I32, Float(-0.5));
        Use("ratio", I32, I32);
        Use("ratio", F64, F64);
        Use("mask", I32, I32);
        Use("kept", I32, I32);
        Use("moved", I32, I32);
        Use("widen", I32, I64, Int(7));
        Use("widen", I64, I64, Int(7, I64));
        Use("widen", F64, I64, Float(2.9));
        Use("widen", U8, I64, Int(7, U8));
        Use("via", I32, I64, Int(7));
        Use("catcher", I32, I32);
        uses.Return();
        program.Add(uses.Build());

        // unsafe fn run_freeing() -> i32 { freeing::<i32>(alloc 5) }      fn run_dropper() -> i32 { dropper::<i32>(box 5) }      fn run_indirect() -> i32 { indirect::<i32>(&negate) }
        var runFreeing = new FunctionBuilder("run_freeing", I32) { Unsafe = true };
        int raw = runFreeing.Local(IrType.PtrMut(I32), "p");
        end = runFreeing.NewBlock();
        runFreeing.Assign(raw, Rvalue.Alloc(Int(5))).Call(program.Index("freeing"), [I32], [Copy(raw)], FunctionBuilder.ReturnPlace, end);
        runFreeing.At(end).Return();
        program.Add(runFreeing.Build());
        var runDropper = new FunctionBuilder("run_dropper", I32);
        int box = runDropper.Local(IrType.Box(I32), "b");
        end = runDropper.NewBlock();
        runDropper.Assign(box, Rvalue.Box(Int(5))).Call(program.Index("dropper"), [I32], [Move(box)], FunctionBuilder.ReturnPlace, end);
        runDropper.At(end).Return();
        program.Add(runDropper.Build());
        var runIndirect = new FunctionBuilder("run_indirect", I32);
        int code = runIndirect.Local(new FunctionType([I32], I32), "code");
        end = runIndirect.NewBlock();
        runIndirect.Assign(code, Rvalue.FunctionRef(program.Index("negate"))).Call(program.Index("indirect"), [I32], [Copy(code)], FunctionBuilder.ReturnPlace, end);
        runIndirect.At(end).Return();
        program.Add(runIndirect.Build());
        return program;
    }

    private static readonly Lazy<CompilationResult> Compiled = new(() =>
    {
        var program = Build();
        var module = new IrModule([], [.. program.Functions]) { Implementations = [.. program.Implementations] };
        var result = Compiler.Compile(module, new CompilationOptions { Entry = "", Gc = GcConfig.Manual });
        if (!result.Success)
            throw new InvalidOperationException(string.Join("\n", result.TypeErrors.Select(e => e.ToString()).Concat(result.Diagnostics.Select(d => d.ToString()))));
        return result;
    });

    private static Interpreter Vm() => new(Compiled.Value.Il!);

    private static IrFunction Instance(string name) => Compiled.Value.Concrete!.Functions.Single(f => f.Name == name);

    /// <summary>An instance's code, a statement or terminator per item.</summary>
    private static string[] Code(string name) =>
        [.. Instance(name).Blocks.SelectMany(b => b.Statements.Select(s => s.ToString()).Append(b.Terminator.ToString()))];

    [Fact]
    public void Operations_on_constants_a_type_gives_are_worked_out_for_each_type()
    {
        var vm = Vm();
        // 1 / (1 + 1) == 0 in integers, not in floats.
        Assert.Equal(true, vm.Run("half_is_zero<i32>"));
        Assert.Equal(false, vm.Run("half_is_zero<f64>"));
        Assert.Equal(false, vm.Run("half_is_zero<f128>"));
        Assert.Equal(true, vm.Run("half_is_zero<i64>"));
        // Where the getters are constants, so is the function: one block, one assignment.
        Assert.Equal(["_0 = const true;", "return;"], Code("half_is_zero<i32>"));
        Assert.Equal(["_0 = const false;", "return;"], Code("half_is_zero<f64>"));
        // Wide floats are computed at run time: the constants are read into the operations, which stay.
        Assert.Equal(3, Instance("half_is_zero<f128>").Blocks.Sum(b => b.Statements.Count(s => s is AssignStatement { Value: BinaryRvalue })));
        Assert.DoesNotContain(Instance("half_is_zero<f128>").Blocks, b => b.Terminator is CallTerminator);
        // A getter that is code (a local on the way, a long walk) is called.
        var called = Instance("half_is_zero<i64>").Blocks.Select(b => b.Terminator).OfType<CallTerminator>().Select(c => Compiled.Value.Concrete!.Functions[c.Function].Name);
        Assert.Equal(["i64_zero", "i64_one"], called);
    }

    [Fact]
    public void A_branch_on_a_condition_known_for_the_type_is_the_branch_taken()
    {
        var vm = Vm();
        Assert.Equal(10L, vm.Run("pick<i32>"));
        Assert.Equal(20L, vm.Run("pick<f64>"));
        Assert.Equal(["_0 = const 10_i32;", "return;"], Code("pick<i32>"));
        Assert.Equal(["_0 = const 20_i32;", "return;"], Code("pick<f64>"));
    }

    [Fact]
    public void A_constant_is_read_where_an_operation_reads_the_local_it_was_given_to()
    {
        var vm = Vm();
        Assert.Equal(-1L, vm.Run("sign<i32>", -5));
        Assert.Equal(1L, vm.Run("sign<i32>", 0));
        Assert.Equal(-1L, vm.Run("sign<f64>", -0.5));
        Assert.Equal(1L, vm.Run("sign<f64>", 0.5));
        // `x < 0`, not `z = 0; x < z`: the local is gone.
        Assert.Equal("_3 = Lt(copy _1, const 0_i32);", Code("sign<i32>")[0]);
        Assert.DoesNotContain(Code("sign<i32>"), line => line.StartsWith("_2 = "));
        Assert.Equal(1L, vm.Run("mask<i32>"));
    }

    [Fact]
    public void A_division_by_a_constant_zero_is_left_to_fail_when_it_runs()
    {
        var vm = Vm();
        Assert.IsAssignableFrom<VmException>(Record.Exception(() => vm.Run("ratio<i32>")));
        Assert.Contains(Instance("ratio<i32>").Blocks, b => b.Statements.Any(s => s is AssignStatement { Value: BinaryRvalue { Op: BinaryOp.Div } }));
        // A float division by zero is a value: infinity.
        Assert.Equal(double.PositiveInfinity, vm.Run("ratio<f64>"));
    }

    [Fact]
    public void A_constant_whose_local_is_borrowed_or_moved_stays_in_its_local()
    {
        var vm = Vm();
        Assert.Equal(1L, vm.Run("kept<i32>"));
        Assert.Equal(1L, vm.Run("moved<i32>"));
        Assert.Contains("_1 = const 1_i32;", Code("kept<i32>"));
        Assert.Contains("_1 = const 1_i32;", Code("moved<i32>"));
    }

    [Fact]
    public void A_requirement_met_by_a_conversion_is_the_cast_itself()
    {
        var vm = Vm();
        Assert.Equal(7L, vm.Run("widen<i32>", 7));
        Assert.Equal(-7L, vm.Run("widen<i32>", -7));
        Assert.Equal(7L, vm.Run("widen<i64>", 7L));
        Assert.Equal(2L, vm.Run("widen<f64>", 2.9));
        Assert.Equal(8L, vm.Run("widen<u8>", 7));
        // No call, no copy of the argument on the way: the cast of the argument (or the argument, when nothing is converted).
        Assert.Equal(["_3 = copy _1 as i64;", "_0 = copy _3;", "return;"], Code("widen<i32>"));
        Assert.Equal(["_3 = copy _1;", "_0 = copy _3;", "return;"], Code("widen<i64>"));
        Assert.Equal(["_3 = copy _1 as i64;", "_0 = copy _3;", "return;"], Code("widen<f64>"));
        // What does more than convert is called.
        Assert.Contains(Instance("widen<u8>").Blocks, b => b.Terminator is CallTerminator);

        // A call's result copied on at once is written where it was going.
        Assert.Equal(107L, vm.Run("via<i32>", 7));
        var first = Assert.IsType<CallTerminator>(Instance("via<i32>").Blocks[0].Terminator);
        Assert.Equal(("hundred", new Place(3)), (Compiled.Value.Concrete!.Functions[first.Function].Name, first.Destination));
        Assert.DoesNotContain(Code("via<i32>"), line => line.StartsWith("_3 = copy _2"));
    }

    [Fact]
    public void Instances_that_free_drop_throw_catch_or_call_through_a_value_run_as_written()
    {
        var vm = Vm();
        Assert.Equal(1L, vm.Run("run_freeing"));
        Assert.Equal(1L, vm.Run("run_dropper"));
        Assert.Equal(0, vm.Heap.Live.Count(a => a.Kind == AllocationKind.Heap));
        Assert.Equal(-1L, vm.Run("run_indirect"));
        var thrown = Assert.Throws<UnhandledException>(() => vm.Run("thrower<i32>"));
        Assert.Equal(new BigInteger(1), thrown.Value.Int);
        // The handler, its test and the way out again are all still there in the instance.
        var catcher = Instance("catcher<i32>");
        Assert.Equal([new CatchClause(I32, 2)], Assert.IsType<CallTerminator>(catcher.Blocks[0].Terminator).Handlers);
        Assert.Contains(catcher.Blocks, b => b.Terminator is ResumeTerminator);
        Assert.Contains("_3 = Eq(copy _2, const 1_i32);", Code("catcher<i32>"));
    }

    [Fact]
    public void An_instance_catches_what_another_instance_throws()
    {
        // catcher::<i32>() calls thrower::<i32>(), which throws T.One (1); caught as an i32, it gives 1 + T.One.
        Assert.Equal(2L, Vm().Run("catcher<i32>"));
    }
}
