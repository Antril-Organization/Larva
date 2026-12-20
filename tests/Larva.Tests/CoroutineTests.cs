using Larva.IR;
using Larva.IR.Lowering;
using Larva.Runtime.Vm;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// Functions made resumable (<see cref="Coroutines"/>), on a module built in code: a coroutine that pauses at two awaits,
/// with everything a body may hold around them (an exception caught, a switch, an array indexed by a local, raw memory
/// freed, a value dropped), run to its end on the interpreter; and the coroutines the pass refuses.
/// </summary>
public sealed class CoroutineTests
{
    private static readonly IrType Unit = IrType.Unit, I32 = IrType.I32, I64 = IrType.I64;
    private const int TaskId = 0, FrameId = 1;
    private static readonly IrType Task = IrType.Struct(TaskId), Frame = IrType.Struct(FrameId), GcTask = IrType.Gc(Task), GcFrame = IrType.Gc(Frame);
    private static readonly StructDef[] Structs =
    [
        new("Task", IrType.Bool, I32) { Mutable = true },    // done, value
        new("Frame", I32, I32) { Mutable = true },           // pauses, result
    ];
    private const int SuspendFn = 0, WaitFn = 1, MakeFrameFn = 2, FailFn = 3, StepFn = 4;

    private static IrAttribute Coroutine(int frame, string suspend) =>
        new(Coroutines.CoroutineAttribute, [new TextArgument(frame.ToString(System.Globalization.CultureInfo.InvariantCulture)), new TextArgument(suspend)]);

    /// <summary>fn suspend(frame: gc Frame, task: gc Task) -> bool { if task.done { false } else { frame.pauses += 1; true } }</summary>
    private static IrFunction Suspend(string name = "suspend")
    {
        var f = new FunctionBuilder(name, IrType.Bool);
        int frame = f.Argument(GcFrame, "frame"), task = f.Argument(GcTask, "task");
        int done = f.Local(IrType.Bool, "done"), pauses = f.Local(I32, "pauses");
        int ready = f.NewBlock(), wait = f.NewBlock();
        f.Assign(done, Copy(new Place(task).Deref().Field(0))).If(Copy(done), ready, wait);
        f.At(wait).Assign(pauses, Rvalue.Binary(BinaryOp.Add, Copy(new Place(frame).Deref().Field(0)), Int(1)))
         .Assign(new Place(frame).Deref().Field(0), Copy(pauses)).Assign(FunctionBuilder.ReturnPlace, Bool(true)).Return();
        f.At(ready).Assign(FunctionBuilder.ReturnPlace, Bool(false)).Return();
        return f.Build();
    }

    /// <summary>#[Larva.Await] fn wait(task: gc Task) -> i32 { task.value }</summary>
    private static IrFunction Wait()
    {
        var f = new FunctionBuilder("wait", I32);
        int task = f.Argument(GcTask, "task");
        f.Assign(FunctionBuilder.ReturnPlace, Copy(new Place(task).Deref().Field(1))).Return();
        return f.Build() with { Attributes = [new IrAttribute(Coroutines.AwaitAttribute, [])] };
    }

    /// <summary>fn make_frame() -> Frame { Frame { 0, 0 } }: what makes a frame zeroes the fields the pass adds to it.</summary>
    private static IrFunction MakeFrame()
    {
        var f = new FunctionBuilder("make_frame", Frame);
        f.Assign(FunctionBuilder.ReturnPlace.Field(0), Int(0)).Assign(FunctionBuilder.ReturnPlace.Field(1), Int(0)).Return();
        return f.Build();
    }

    /// <summary>fn fail(n: i32) -> i32 { if n == 0 { 0 } else { throw n } }</summary>
    private static IrFunction Fail()
    {
        var f = new FunctionBuilder("fail", I32);
        int n = f.Argument(I32, "n"), zero = f.Local(IrType.Bool, "zero");
        int quiet = f.NewBlock(), raise = f.NewBlock();
        f.Assign(zero, Rvalue.Binary(BinaryOp.Eq, Copy(n), Int(0))).If(Copy(zero), quiet, raise);
        f.At(quiet).Assign(FunctionBuilder.ReturnPlace, Int(0)).Return();
        f.At(raise).Throw(Copy(n));
        return f.Build();
    }

    /// <summary>
    /// <code>
    /// #[Larva.Coroutine(frame, suspend)]
    /// unsafe fn step(frame: gc Frame, first: gc Task, second: gc Task, n: i32) {
    ///     let arr = box [i32; 4]; let i = n as i64; arr[i] = n; let raw = alloc n;
    ///     let e = fail(n) catch e: i32 => { if e == 99 { resume }; e };
    ///     let a = wait(first);                                    // pause
    ///     let neg = switch a { 0 => 0, 1 => -a, _ => unreachable };
    ///     let b = wait(second);                                   // pause
    ///     let len = len(arr); let el = arr[i]; free(raw); drop(arr);
    ///     frame.result = ((e * 10 + el) * 10 + len) * 1000 + b + neg
    /// }
    /// </code>
    /// </summary>
    private static IrFunction Step(string name = "step", string suspend = "suspend")
    {
        var f = new FunctionBuilder(name, Unit) { Unsafe = true };
        int frame = f.Argument(GcFrame, "frame"), first = f.Argument(GcTask, "first"), second = f.Argument(GcTask, "second"), n = f.Argument(I32, "n");
        int arr = f.Local(IrType.Box(IrType.ArrayOf(I32)), "arr", mutable: true), i = f.Local(I64, "i"), raw = f.Local(IrType.PtrMut(I32), "raw");
        int ignored = f.Local(I32, "ignored"), e = f.Local(I32, "e", mutable: true), same = f.Local(IrType.Bool, "same");
        int a = f.Local(I32, "a"), neg = f.Local(I32, "neg", mutable: true), b = f.Local(I32, "b");
        int len = f.Local(IrType.U64, "len"), el = f.Local(I32, "el"), scratch = f.Local(I32, "scratch");
        int t = f.Local(I32, "t", mutable: true), len32 = f.Local(I32, "len32");
        int quiet = f.NewBlock(), handler = f.NewBlock(), again = f.NewBlock(), awaitFirst = f.NewBlock(), choose = f.NewBlock();
        int never = f.NewBlock(), zero = f.NewBlock(), negate = f.NewBlock(), awaitSecond = f.NewBlock(), finish = f.NewBlock(), store = f.NewBlock();

        f.StorageLive(scratch).Assign(scratch, Int(5))
         .Assign(arr, Rvalue.NewArray(AllocKind.Box, I32, Int(4, I64)))
         .Assign(i, Rvalue.Cast(Copy(n), I64))
         .Assign(new Place(arr).Deref().Index(i), Copy(n))
         .Assign(raw, Rvalue.Alloc(Copy(n)))
         .Call(FailFn, [], [Copy(n)], ignored, quiet, [new CatchClause(I32, handler)]);
        f.At(quiet).Assign(e, Int(0)).Goto(awaitFirst);
        f.At(handler).Assign(e, Rvalue.Caught).Assign(same, Rvalue.Binary(BinaryOp.Eq, Copy(e), Int(99))).If(Copy(same), again, awaitFirst);
        f.At(again).Resume();
        f.At(awaitFirst).Call(WaitFn, [Copy(first)], a, choose);
        f.At(choose).Switch(Copy(a), [zero, negate], never);
        f.At(never).Unreachable();
        f.At(zero).Assign(neg, Int(0)).Goto(awaitSecond);
        f.At(negate).Assign(neg, Rvalue.Unary(UnaryOp.Neg, Copy(a))).Goto(awaitSecond);
        f.At(awaitSecond).Call(WaitFn, [Move(second)], b, finish);
        f.At(finish).Assign(len, Rvalue.Len(new Place(arr).Deref())).Assign(el, Copy(new Place(arr).Deref().Index(i))).Free(raw).Drop(arr, store);
        f.At(store).StorageDead(scratch)
         .Assign(t, Rvalue.Binary(BinaryOp.Mul, Copy(e), Int(10))).Assign(t, Rvalue.Binary(BinaryOp.Add, Copy(t), Copy(el)))
         .Assign(t, Rvalue.Binary(BinaryOp.Mul, Copy(t), Int(10))).Assign(len32, Rvalue.Cast(Copy(len), I32)).Assign(t, Rvalue.Binary(BinaryOp.Add, Copy(t), Copy(len32)))
         .Assign(t, Rvalue.Binary(BinaryOp.Mul, Copy(t), Int(1000))).Assign(t, Rvalue.Binary(BinaryOp.Add, Copy(t), Copy(b)))
         .Assign(t, Rvalue.Binary(BinaryOp.Add, Copy(t), Copy(neg)))
         .Assign(new Place(frame).Deref().Field(1), Copy(t)).Return();
        return f.Build() with { Attributes = [Coroutine(frame, suspend)] };
    }

    /// <summary>
    /// <code>
    /// unsafe fn run(n: i32) -> i32 {
    ///     let frame = gc make_frame(); let first = gc Task { false, 1 }; let second = gc Task { false, 100 };
    ///     step(frame, first, second, n);    // runs to the first await: `first` is not done
    ///     let early = frame.result;
    ///     first.done = true; step(frame, first, second, 0);     // goes on to the second await
    ///     second.done = true; step(frame, first, second, 0);    // goes on to the end
    ///     (frame.result + early) * 10 + frame.pauses
    /// }
    /// </code>
    /// </summary>
    private static IrFunction Run()
    {
        var f = new FunctionBuilder("run", I32) { Unsafe = true };
        int n = f.Argument(I32, "n");
        int made = f.Local(Frame, "made"), frame = f.Local(GcFrame, "frame"), value = f.Local(Task, "value", mutable: true);
        int first = f.Local(GcTask, "first"), second = f.Local(GcTask, "second"), unit = f.Local(Unit, "unit", mutable: true), early = f.Local(I32, "early");
        int t = f.Local(I32, "t", mutable: true);
        int start = f.NewBlock(), paused = f.NewBlock(), pausedAgain = f.NewBlock(), done = f.NewBlock();
        f.Call(MakeFrameFn, [], made, start);
        f.At(start).Assign(frame, Rvalue.Gc(Move(made)))
         .Assign(new Place(value).Field(0), Bool(false)).Assign(new Place(value).Field(1), Int(1)).Assign(first, Rvalue.Gc(Copy(value)))
         .Assign(new Place(value).Field(1), Int(100)).Assign(second, Rvalue.Gc(Copy(value)))
         .Call(StepFn, [Copy(frame), Copy(first), Copy(second), Copy(n)], unit, paused);
        f.At(paused).Assign(early, Copy(new Place(frame).Deref().Field(1))).Assign(new Place(first).Deref().Field(0), Bool(true))
         .Call(StepFn, [Copy(frame), Copy(first), Copy(second), Int(0)], unit, pausedAgain);
        f.At(pausedAgain).Assign(new Place(second).Deref().Field(0), Bool(true))
         .Call(StepFn, [Copy(frame), Copy(first), Copy(second), Int(0)], unit, done);
        f.At(done).Assign(t, Rvalue.Binary(BinaryOp.Add, Copy(new Place(frame).Deref().Field(1)), Copy(early)))
         .Assign(t, Rvalue.Binary(BinaryOp.Mul, Copy(t), Int(10)))
         .Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(t), Copy(new Place(frame).Deref().Field(0)))).Return();
        return f.Build();
    }

    private static IrModule Program() => new(Structs, [Suspend(), Wait(), MakeFrame(), Fail(), Step(), Run()]);

    [Fact]
    public void A_coroutine_pauses_at_each_await_and_goes_on_with_what_it_had_when_resumed()
    {
        var result = Compiler.Compile(Program(), new CompilationOptions { Entry = "" });
        Assert.True(result.Success, string.Join("\n", result.TypeErrors.Select(e => e.ToString()).Concat(result.Diagnostics.Select(d => d.ToString()))));
        var vm = new Interpreter(result.Il!);
        // n = 3: fail throws 3 (e), arr[3] = 3 (el), 4 elements, the second task gives 100, the first 1 (negated).
        // Paused twice; nothing was stored in the frame's result before the end; the later calls' `n` (0) is not the frame's.
        Assert.Equal((((3 * 10 + 3) * 10 + 4) * 1000 + 100 - 1) * 10 + 2L, vm.Run("run", 3));
        // n = 0: nothing thrown.
        Assert.Equal((((0 * 10 + 0) * 10 + 4) * 1000 + 100 - 1) * 10 + 2L, vm.Run("run", 0));
        // The array was dropped and the raw memory freed, each once, in the last run of the coroutine.
        Assert.Equal(0, vm.Heap.Live.Count(a => a.Kind == AllocationKind.Heap));
    }

    [Fact]
    public void The_locals_that_live_across_a_pause_and_the_arguments_move_into_the_frame()
    {
        var lowered = Coroutines.Lower(Program());
        var frame = lowered.Structs[FrameId];
        // The state, the arguments, then the locals an await has between a write and a read or writes itself (the others stay locals).
        Assert.Equal(["$0", "$1", "$state", "$first.2", "$second.3", "$n.4", "$arr.5", "$i.6", "$raw.7", "$e.9", "$a.11", "$neg.12", "$b.13"], frame.FieldNames);
        Assert.Equal([I32, I32, I32, GcTask, GcTask, I32, IrType.Box(IrType.ArrayOf(I32)), I64, IrType.PtrMut(I32), I32, I32, I32, I32], frame.Fields);
        Assert.Equal(Structs[TaskId], lowered.Structs[TaskId]);

        // It starts by looking at the state: 0 runs from the start (storing the arguments), 1 and 2 resume after an await.
        var step = lowered.Functions[StepFn];
        var dispatch = Assert.IsType<SwitchTerminator>(step.Blocks[0].Terminator);
        Assert.Equal(3, dispatch.Targets.Length);
        Assert.Equal(1, dispatch.Targets[0]);
        Assert.IsType<UnreachableTerminator>(step.Blocks[dispatch.Otherwise].Terminator);
        Assert.Equal("(*_1).3 = move _2; (*_1).4 = move _3; (*_1).5 = move _4;", string.Join(" ", step.Blocks[1].Statements.Select(s => s.ToString())));
        // Each resume point calls the await again, with the task as the frame holds it, into the frame.
        foreach (int resume in dispatch.Targets[1..])
            Assert.Equal(WaitFn, Assert.IsType<CallTerminator>(step.Blocks[resume].Terminator).Function);
        Assert.Equal("(*_1).10 = fn#1(copy (*_1).3) -> bb7;", step.Blocks[dispatch.Targets[1]].Terminator.ToString());
        Assert.Equal(2, step.Blocks.Count(b => b.Terminator is CallTerminator { Function: SuspendFn }));
        // The exception is taken into a local first, then moved to the frame; an index kept in the frame is loaded to index with.
        Assert.Equal("_20 = caught; (*_1).9 = move _20;", string.Join(" ", step.Blocks[4].Statements.Take(2).Select(s => s.ToString())));
        Assert.Contains(step.Blocks[2].Statements, s => s.ToString() == "(*(*_1).6)[_19] = copy (*_1).5;");

        // What makes a frame zeroes its new fields before it returns; the other functions are untouched.
        var make = lowered.Functions[MakeFrameFn];
        Assert.Equal(2 + 11, make.Blocks[0].Statements.Length);
        Assert.Equal("_0.2 = filler i32;", make.Blocks[0].Statements[2].ToString());
        Assert.Equal("_0.12 = filler i32;", make.Blocks[0].Statements[^1].ToString());
        var source = Program();
        foreach (int same in new[] { SuspendFn, WaitFn, FailFn })
            Assert.Equal(source.Functions[same].ToString(), lowered.Functions[same].ToString());
    }

    [Fact]
    public void A_module_without_coroutines_is_left_as_it_is()
    {
        var module = new IrModule(Structs, [Suspend(), Wait(), MakeFrame(), Fail()]);
        Assert.Same(module, Coroutines.Lower(module));
    }

    [Fact]
    public void The_suspend_method_is_found_by_its_name_in_whatever_module_it_was_linked_from()
    {
        // Linked, names are qualified: the frame's `suspend` is `tasks::suspend`.
        var module = new IrModule(Structs, [Suspend("tasks::suspend"), Wait(), MakeFrame(), Fail(), Step("step")]);
        var step = Coroutines.Lower(module).Functions[StepFn];
        Assert.Equal(2, step.Blocks.Count(b => b.Terminator is CallTerminator { Function: SuspendFn }));
        // In the coroutine's own module first.
        var both = new IrModule(Structs, [Suspend("other::suspend"), Wait(), MakeFrame(), Fail(), Step("app::step"), Suspend("app::suspend")]);
        step = Coroutines.Lower(both).Functions[StepFn];
        Assert.Equal(2, step.Blocks.Count(b => b.Terminator is CallTerminator { Function: 5 }));
    }

    [Fact]
    public void A_coroutine_without_a_frame_or_a_suspend_method_or_sharing_its_frame_is_refused()
    {
        var missing = new IrModule(Structs, [Suspend(), Wait(), MakeFrame(), Fail(), Step(suspend: "nope")]);
        Assert.Equal("coroutine step: no frame or no `nope`", Assert.Throws<InvalidOperationException>(() => Coroutines.Lower(missing)).Message);

        // Its frame argument must be a handle to a struct: `n` (argument 4) is a number.
        var step = Step();
        var number = new IrModule(Structs, [Suspend(), Wait(), MakeFrame(), Fail(), step with { Attributes = [Coroutine(4, "suspend")] }]);
        Assert.Equal("coroutine step: no frame or no `suspend`", Assert.Throws<InvalidOperationException>(() => Coroutines.Lower(number)).Message);

        // Two coroutines cannot keep their locals in the same struct.
        var shared = new IrModule(Structs, [Suspend(), Wait(), MakeFrame(), Fail(), Step(), Step("other")]);
        Assert.Equal("coroutine other: its frame belongs to another coroutine", Assert.Throws<InvalidOperationException>(() => Coroutines.Lower(shared)).Message);
    }
}
