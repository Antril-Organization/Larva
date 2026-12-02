using Larva.IR;
using Larva.IR.Analysis;
using Larva.IR.Lowering;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// What the back ends ask about a function's loops (which blocks start one, which of them poll the collector) and about
/// the memory of a type (its size, where its fields and its handles are), and the types that have no layout at all.
/// </summary>
public sealed class SafepointsAndLayoutsTests
{
    private static readonly IrType Unit = IrType.Unit, I32 = IrType.I32, I64 = IrType.I64, U8 = IrType.U8;

    // ── Loops ──────────────────────────────────────────────────────

    /// <summary>
    /// <c>loop { while c { box 1 } }</c> (bb1 outside, bb2 inside, allocating in bb3), then a loop that allocates nothing
    /// (bb5), then a call whose handler is its own block (bb6): an exception edge, not a loop.
    /// </summary>
    private static IrFunction Loops()
    {
        var f = new FunctionBuilder("loops", Unit);
        int c = f.Argument(IrType.Bool, "c");
        int b = f.Local(IrType.Box(I32), "b", mutable: true), unit = f.Temp(Unit), e = f.Local(I32, "e", mutable: true);
        int outer = f.NewBlock(), inner = f.NewBlock(), body = f.NewBlock(), back = f.NewBlock(), quiet = f.NewBlock(), call = f.NewBlock(), done = f.NewBlock();
        f.Goto(outer);
        f.At(outer).If(Copy(c), inner, quiet);
        f.At(inner).If(Copy(c), body, back);
        f.At(body).Assign(b, Rvalue.Box(Int(1))).Goto(inner);
        f.At(back).Goto(outer);
        f.At(quiet).If(Copy(c), quiet, call);
        f.At(call).Call(0, [], [Copy(c)], unit, done, [new CatchClause(null, call)]);
        f.At(done).Return();
        return f.Build();
    }

    [Fact]
    public void Loop_headers_are_the_targets_of_back_edges_and_exception_edges_make_no_loop()
    {
        Assert.Equal([1, 2, 5], Safepoints.LoopHeaders(Loops()).Order());
        // A straight line has none; nor does a declaration, which has no blocks.
        var straight = new FunctionBuilder("straight", Unit);
        int next = straight.NewBlock();
        straight.Goto(next);
        straight.At(next).Return();
        Assert.Empty(Safepoints.LoopHeaders(straight.Build()));
        var declaration = new IrFunction("declared", 0, [new LocalDecl(Unit)], []);
        Assert.Empty(Safepoints.LoopHeaders(declaration));
        Assert.Empty(Safepoints.PollingLoopHeaders(declaration));
        Assert.Empty(Safepoints.PollingLoopHeaders(declaration, everyLoop: true));
    }

    [Fact]
    public void Only_the_loops_that_allocate_poll_unless_the_program_starts_threads()
    {
        var loops = Loops();
        // The inner loop allocates, and so the outer one whose body it is in; the third does not.
        Assert.Equal([1, 2], Safepoints.PollingLoopHeaders(loops).Order());
        Assert.Equal([1, 2, 5], Safepoints.PollingLoopHeaders(loops, everyLoop: true).Order());

        var single = new IrModule([], [loops]);
        Assert.False(Safepoints.Threaded(single));
        Assert.Equal([1, 2], Safepoints.PollingLoopHeaders(loops, single).Order());

        // Another thread may be collecting: every loop must reach a safepoint.
        var starter = new FunctionBuilder("starter", Unit);
        int id = starter.Local(I64, "id");
        starter.Assign(id, new IntrinsicRvalue(Intrinsics.ThreadStart, [])).Return();
        var threaded = new IrModule([], [loops, starter.Build()]);
        Assert.True(Safepoints.Threaded(threaded));
        Assert.Equal([1, 2, 5], Safepoints.PollingLoopHeaders(loops, threaded).Order());
    }

    [Fact]
    public void An_exception_leaves_through_no_normal_successor()
    {
        Assert.Equal([3], Safepoints.NormalSuccessors(new CallTerminator(0, [], new Place(0), 3) { Handlers = [new CatchClause(null, 4)] }));
        Assert.Empty(Safepoints.NormalSuccessors(new ThrowTerminator(Int(1)) { Handlers = [new CatchClause(null, 4)] }));
        Assert.Empty(Safepoints.NormalSuccessors(new ResumeTerminator { Handlers = [new CatchClause(null, 4)] }));
        Assert.Equal([1, 2], Safepoints.NormalSuccessors(new IfTerminator(Bool(true), 1, 2)));
    }

    // ── Layouts ────────────────────────────────────────────────────

    private const int PointId = 0, MixedId = 1, OwnsId = 2, RecursiveId = 3, MiddleId = 4, TextId = 5, GenId = 6, RefsId = 7;
    private static readonly IrModule Module = new(
    [
        new StructDef("Point", I32, I32),
        new StructDef("Mixed", U8, I64, IrType.Gc(IrType.Struct(PointId)), U8),
        new StructDef("Owns", IrType.Gc(IrType.Struct(PointId)), IrType.Box(I32), IrType.Ref(I32), new OptionalType(IrType.Gc(IrType.Struct(PointId)))),
        new StructDef("Recursive", I32, IrType.Struct(RecursiveId)),
        new StructDef("Middle", IrType.ArrayOf(I32), I32),              // an array in place, but not last
        new StructDef("Text", I32, IrType.ArrayOf(IrType.U16)),         // an array in place: the elements follow the struct
        new StructDef("Gen", IrType.Param(0), I32) { Generics = [new GenericParam("T")] },
        new StructDef("Refs", I32, IrType.ArrayOf(IrType.Ref(I32))),    // elements that hold references are never in place
    ], []);

    private static (int Size, int Align, int[] Gc)? Shape(IrType type) => Layouts.Of(type, Module) is { } layout ? (layout.Size, layout.Align, layout.GcOffsets) : null;

    [Fact]
    public void Fields_are_laid_out_in_order_aligned_with_the_handles_where_the_collector_finds_them()
    {
        var mixed = Layouts.Of(IrType.Struct(MixedId), Module)!;
        Assert.Equal((32, 8), (mixed.Size, mixed.Align));
        Assert.Equal([16], mixed.GcOffsets);
        Assert.Equal([0, 8, 16, 24], Layouts.FieldOffsets(new StructType(MixedId, []), Module));

        // An inline array is its element, as many times; counted in units of another type's size when it says so.
        var array = Layouts.Of(new FixedArrayType(IrType.Struct(MixedId), 3), Module)!;
        Assert.Equal((96, 8), (array.Size, array.Align));
        Assert.Equal([16, 48, 80], array.GcOffsets);
        Assert.Equal(24, Layouts.Of(new FixedArrayType(U8, 3, IrType.Struct(PointId)), Module)!.Size);
        Assert.Equal(8, Layouts.Of(new FixedArrayType(U8, 1, IrType.Struct(PointId)), Module)!.Size);
        Assert.Equal(0, Layouts.Of(new FixedArrayType(IrType.Struct(MixedId), 0), Module)!.Size);

        // The collector's map: handles, owned cells, and whether the value holds borrows (scanned word by word).
        var owns = Layouts.PointerMap(IrType.Struct(OwnsId), Module)!.Value;
        Assert.Equal([0, 24], owns.Handles);
        Assert.Equal([8], owns.Cells);
        Assert.True(owns.Ambiguous);
        var twice = Layouts.PointerMap(new FixedArrayType(IrType.Struct(OwnsId), 2), Module)!.Value;
        Assert.Equal([0, 24, 32, 56], twice.Handles);
        Assert.Equal([8, 40], twice.Cells);
        Assert.True(twice.Ambiguous);
        var plain = Layouts.PointerMap(new FixedArrayType(IrType.Struct(PointId), 4), Module)!.Value;
        Assert.Equal((0, 0, false), (plain.Handles.Length, plain.Cells.Length, plain.Ambiguous));
        var borrows = Layouts.PointerMap(new FixedArrayType(IrType.Ref(I32), 2), Module)!.Value;
        Assert.Equal((0, 0, true), (borrows.Handles.Length, borrows.Cells.Length, borrows.Ambiguous));
        Assert.False(Layouts.PointerMap(new FixedArrayType(IrType.Ref(I32), 0), Module)!.Value.Ambiguous); // no element, no borrow
    }

    [Fact]
    public void A_struct_may_end_with_an_array_kept_in_place()
    {
        // Only the array's length is in the struct; the elements follow it.
        Assert.Equal((16, 8, Array.Empty<int>()), Shape(IrType.Struct(TextId)));
        Assert.Equal([0, 8], Layouts.FieldOffsets(new StructType(TextId, []), Module));
        Assert.Equal((8, 16, 2, IrType.U16), Layouts.Trailing(new StructType(TextId, []), Module));
        Assert.Equal((0, 0, false), Layouts.PointerMap(IrType.Struct(TextId), Module) is { } map ? (map.Handles.Length, map.Cells.Length, map.Ambiguous) : default);
        Assert.Null(Layouts.Trailing(new StructType(PointId, []), Module));

        // Anywhere else, or with elements that hold references, the struct has no layout.
        Assert.Null(Shape(IrType.Struct(MiddleId)));
        Assert.Null(Layouts.PointerMap(IrType.Struct(MiddleId), Module));
        Assert.Null(Layouts.FieldOffsets(new StructType(MiddleId, []), Module));
        Assert.Null(Layouts.Trailing(new StructType(MiddleId, []), Module));
        Assert.Null(Shape(IrType.Struct(RefsId)));
        Assert.Null(Layouts.PointerMap(IrType.Struct(RefsId), Module));
        Assert.Null(Layouts.Trailing(new StructType(RefsId, []), Module));
    }

    [Fact]
    public void Unsized_generic_and_self_containing_types_have_no_layout()
    {
        // `[T]` alone, and what holds one by value.
        Assert.Null(Shape(IrType.ArrayOf(I32)));
        Assert.Null(Layouts.PointerMap(IrType.ArrayOf(I32), Module));
        Assert.Null(Shape(new FixedArrayType(IrType.ArrayOf(I32), 2)));
        Assert.Null(Layouts.PointerMap(new FixedArrayType(IrType.ArrayOf(I32), 2), Module));
        Assert.Null(Shape(new FixedArrayType(U8, 2, IrType.ArrayOf(I32))));   // as many bytes as an unsized type
        Assert.Null(Layouts.PointerMap(new FixedArrayType(U8, 2, IrType.ArrayOf(I32)), Module));

        // A type parameter, until it is known.
        Assert.Null(Shape(IrType.Param(0)));
        Assert.Null(Layouts.PointerMap(IrType.Param(0), Module));
        Assert.Null(Shape(IrType.Struct(GenId, IrType.Param(0))));
        Assert.Null(Layouts.PointerMap(IrType.Struct(GenId, IrType.Param(0)), Module));
        Assert.Null(Layouts.FieldOffsets(new StructType(GenId, [IrType.Param(0)]), Module));
        Assert.Equal((16, 8, Array.Empty<int>()), Shape(IrType.Struct(GenId, I64)));
        Assert.Equal([0, 8], Layouts.FieldOffsets(new StructType(GenId, [I64]), Module));
        Assert.Equal((16, 8, new[] { 0 }), Shape(IrType.Struct(GenId, IrType.Gc(IrType.Struct(PointId)))));

        // A struct that holds itself by value would be infinite; behind a pointer it is not.
        Assert.Null(Shape(IrType.Struct(RecursiveId)));
        Assert.Null(Layouts.PointerMap(IrType.Struct(RecursiveId), Module));
        Assert.Null(Layouts.FieldOffsets(new StructType(RecursiveId, []), Module));
        Assert.Null(Shape(new FixedArrayType(IrType.Struct(RecursiveId), 2)));
        Assert.Equal((8, 8, Array.Empty<int>()), Shape(IrType.Box(IrType.Struct(RecursiveId))));
    }
}
