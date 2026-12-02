using Larva.IR;
using Larva.Runtime.Vm;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// Values moved out field by field, on some paths only: what is left when the function returns is released exactly once
/// (unconditionally, behind a drop flag, or not at all), whichever path ran. Run on the interpreter, whose heap counts
/// every allocation and release and stops a program that frees twice.
/// </summary>
public sealed class DropFlagTests
{
    private static readonly IrType Unit = IrType.Unit, I32 = IrType.I32, Box = IrType.Box(IrType.I32), Boxes = IrType.Struct(0);
    private static readonly StructDef[] Structs = [new("Boxes", Box, Box, I32)];
    private const int Give = 0;

    /// <summary>fn give(b: box i32) {}: takes a box (and frees it).</summary>
    private static IrFunction Taker()
    {
        var give = new FunctionBuilder("give", Unit);
        give.Argument(Box, "b");
        give.Return();
        return give.Build();
    }

    private static Interpreter Vm(FunctionBuilder function)
    {
        var result = Compiler.Compile(new IrModule(Structs, [Taker(), function.Build()]), new CompilationOptions { Entry = "", Gc = GcConfig.Manual });
        Assert.True(result.Success, string.Join("\n", result.TypeErrors.Select(e => e.ToString()).Concat(result.Diagnostics.Select(d => d.ToString()))));
        return new Interpreter(result.Il!);
    }

    private static int Leaks(Interpreter vm) => vm.Heap.Live.Count(a => a.Kind == AllocationKind.Heap);

    /// <summary><c>p.0 = box 1; p.1 = box 2; p.2 = 7</c></summary>
    private static FunctionBuilder Fill(FunctionBuilder f, int p) =>
        f.Assign(new Place(p).Field(0), Rvalue.Box(Int(1))).Assign(new Place(p).Field(1), Rvalue.Box(Int(2))).Assign(new Place(p).Field(2), Int(7));

    [Fact]
    public void Fields_given_away_on_some_paths_are_freed_once_whichever_path_runs()
    {
        // fn either(c: bool, d: bool) -> i32 { let p = Boxes { box 1, box 2, 7 }; if c { give(p.0); give(p.1) } else if d { give(p.0) }; p.2 }
        var f = new FunctionBuilder("either", I32);
        int c = f.Argument(IrType.Bool, "c"), d = f.Argument(IrType.Bool, "d");
        int p = f.Local(Boxes, "p", mutable: true), unit = f.Local(Unit, "unit", mutable: true);
        int both = f.NewBlock(), second = f.NewBlock(), maybe = f.NewBlock(), first = f.NewBlock(), join = f.NewBlock();
        Fill(f, p).If(Copy(c), both, maybe);
        f.At(both).Call(Give, [Move(new Place(p).Field(0))], unit, second);
        f.At(second).Call(Give, [Move(new Place(p).Field(1))], unit, join);
        f.At(maybe).If(Copy(d), first, join);
        f.At(first).Call(Give, [Move(new Place(p).Field(0))], unit, join);
        f.At(join).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(p).Field(2))).Return();

        var vm = Vm(f);
        long frees = 0;
        foreach (var (givesBoth, givesFirst) in new[] { (true, false), (false, true), (false, false), (true, true) })
        {
            Assert.Equal(7L, vm.Run("either", givesBoth, givesFirst));
            // Two boxes made, two freed (by the callee or by their owner), none twice (the heap would stop the program).
            Assert.Equal(0, Leaks(vm));
            Assert.Equal(frees += 2, vm.Heap.TotalFrees);
        }
    }

    [Fact]
    public void A_field_given_away_on_every_path_needs_no_flag_and_the_other_one_does()
    {
        // fn common(c: bool) -> i32 { let p = …; if c { give(p.0); give(p.1) } else { give(p.0) }; p.2 }
        var f = new FunctionBuilder("common", I32);
        int c = f.Argument(IrType.Bool, "c");
        int p = f.Local(Boxes, "p", mutable: true), unit = f.Local(Unit, "unit", mutable: true);
        int both = f.NewBlock(), second = f.NewBlock(), first = f.NewBlock(), join = f.NewBlock();
        Fill(f, p).If(Copy(c), both, first);
        f.At(both).Call(Give, [Move(new Place(p).Field(0))], unit, second);
        f.At(second).Call(Give, [Move(new Place(p).Field(1))], unit, join);
        f.At(first).Call(Give, [Move(new Place(p).Field(0))], unit, join);
        f.At(join).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(p).Field(2))).Return();

        var vm = Vm(f);
        Assert.Equal(7L, vm.Run("common", true));
        Assert.Equal((0, 2L), (Leaks(vm), vm.Heap.TotalFrees));
        Assert.Equal(7L, vm.Run("common", false));
        Assert.Equal((0, 4L), (Leaks(vm), vm.Heap.TotalFrees));
    }

    [Fact]
    public void A_field_moved_out_and_assigned_again_is_freed_with_its_new_value()
    {
        // fn refill(c: bool) -> i32 { let p = …; give(p.0); if c { p.0 = box 3 }; p.2 }
        var f = new FunctionBuilder("refill", I32);
        int c = f.Argument(IrType.Bool, "c");
        int p = f.Local(Boxes, "p", mutable: true), unit = f.Local(Unit, "unit", mutable: true);
        int given = f.NewBlock(), again = f.NewBlock(), join = f.NewBlock();
        Fill(f, p).Call(Give, [Move(new Place(p).Field(0))], unit, given);
        f.At(given).If(Copy(c), again, join);
        f.At(again).Assign(new Place(p).Field(0), Rvalue.Box(Int(3))).Goto(join);
        f.At(join).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(p).Field(2))).Return();

        var vm = Vm(f);
        Assert.Equal(7L, vm.Run("refill", true));
        Assert.Equal((0, 3L), (Leaks(vm), vm.Heap.TotalFrees));
        Assert.Equal(7L, vm.Run("refill", false));
        Assert.Equal((0, 5L), (Leaks(vm), vm.Heap.TotalFrees));
    }

    [Fact]
    public void Dropping_a_value_frees_what_it_still_owns_and_nothing_after()
    {
        // fn dropped(c: bool) -> i32 { let p = …; if c { give(p.1) }; drop(p); 7 }
        var f = new FunctionBuilder("dropped", I32);
        int c = f.Argument(IrType.Bool, "c");
        int p = f.Local(Boxes, "p", mutable: true), unit = f.Local(Unit, "unit", mutable: true);
        int given = f.NewBlock(), drop = f.NewBlock(), done = f.NewBlock();
        Fill(f, p).If(Copy(c), given, drop);
        f.At(given).Call(Give, [Move(new Place(p).Field(1))], unit, drop);
        f.At(drop).Drop(p, done);
        f.At(done).Assign(FunctionBuilder.ReturnPlace, Int(7)).Return();

        var vm = Vm(f);
        Assert.Equal(7L, vm.Run("dropped", true));
        Assert.Equal((0, 2L), (Leaks(vm), vm.Heap.TotalFrees));
        Assert.Equal(7L, vm.Run("dropped", false));
        Assert.Equal((0, 4L), (Leaks(vm), vm.Heap.TotalFrees));
    }

    [Fact]
    public void Dropping_part_of_a_value_that_was_never_made_frees_nothing()
    {
        // fn never(c: bool) -> i32 { let p: Boxes; let x: box i32; if c { drop(p.0) } else { x = box 5; drop(p.0) }; 1 }
        var f = new FunctionBuilder("never", I32);
        int c = f.Argument(IrType.Bool, "c");
        int p = f.Local(Boxes, "p", mutable: true), x = f.Local(Box, "x");
        int plain = f.NewBlock(), boxed = f.NewBlock(), join = f.NewBlock();
        f.If(Copy(c), plain, boxed);
        f.At(plain).Drop(new Place(p).Field(0), join);
        f.At(boxed).Assign(x, Rvalue.Box(Int(5))).Drop(new Place(p).Field(0), join);
        f.At(join).Assign(FunctionBuilder.ReturnPlace, Int(1)).Return();

        var vm = Vm(f);
        Assert.Equal(1L, vm.Run("never", true));
        Assert.Equal((0, 0L), (Leaks(vm), vm.Heap.TotalFrees));
        Assert.Equal(1L, vm.Run("never", false));
        Assert.Equal((0, 1L), (Leaks(vm), vm.Heap.TotalFrees)); // x, behind its flag
    }
}
