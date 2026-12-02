using Larva.IR;
using Larva.IR.Analysis;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// The borrow checker rule by rule: for each, the smallest function that breaks it (with the diagnostic it gets: kind,
/// place and message) and the smallest one that obeys it. Moves of parts of a value, loans a call may keep (judged by
/// the callee's signature) and the rules of objects and raw pointers.
/// </summary>
public sealed class BorrowRuleTests
{
    private static readonly IrType Unit = IrType.Unit, I32 = IrType.I32, I64 = IrType.I64, U8 = IrType.U8, U16 = IrType.U16;
    private const int PointId = 0, OwnerId = 1, PairId = 2, NestedId = 3, CellId = 4, HolderId = 5, WrapperId = 6, BytesId = 7, GenId = 8, FrozenId = 9;
    private static readonly IrType Point = IrType.Struct(PointId), Owner = IrType.Struct(OwnerId), Pair = IrType.Struct(PairId), Nested = IrType.Struct(NestedId);
    private static readonly IrType Cell = IrType.Struct(CellId), Holder = IrType.Struct(HolderId), Wrapper = IrType.Struct(WrapperId), Bytes = IrType.Struct(BytesId);
    private static readonly IrType Frozen = IrType.Struct(FrozenId);

    private static readonly StructDef[] Structs =
    [
        new("Point", I32, I32),                                   // plain data: copied
        new("Owner", I32, IrType.Box(I32)),                       // owns memory: moved
        new("Pair", Owner, Owner),
        new("Nested", Pair, I32),
        new("Cell", I32, I32) { Mutable = true },                 // a class: its fields change through any handle
        new("Holder", IrType.Ref(I32)),                           // can hold a reference
        new("Wrapper", Point, I32),
        new("Bytes", U8, U8),
        new("Gen", IrType.Param(0)) { Generics = [new GenericParam("T")] },
        new("Frozen", I32),                                       // an object nothing changes outside `unsafe`
    ];

    private static FunctionBuilder Fn(string name, IrType result) => new(name, result);

    /// <summary>The errors of the last function of a module (the others are what it calls), as (kind, where, message).</summary>
    private static (BorrowErrorKind Kind, string At, string Message)[] Errors(FunctionBuilder builder, params IrFunction[] callees)
    {
        var function = builder.Build();
        var module = new IrModule(Structs, [.. callees, function]) { Globals = [new GlobalDef("kept", IrType.Gc(Point))] };
        var typeErrors = TypeChecker.Check(module, GcConfig.Default);
        Assert.True(typeErrors.Count == 0, string.Join("\n", typeErrors));
        var errors = BorrowChecker.Check(function, module);
        Assert.All(errors, e => Assert.Equal((function.Name, Severity.Error, null), (e.Function, e.Severity, e.Source)));
        return [.. errors.Select(e => (e.Kind, e.At.ToString(), e.Message))];
    }

    private static void Accepted(FunctionBuilder builder, params IrFunction[] callees) => Assert.Empty(Errors(builder, callees));

    private static void Rejected(FunctionBuilder builder, BorrowErrorKind kind, string at, string message, params IrFunction[] callees) =>
        Assert.Equal([(kind, at, message)], Errors(builder, callees));

    /// <summary>A callee known by its signature only.</summary>
    private static IrFunction Signature(string name, IrType result, params IrType[] parameters)
    {
        var f = Fn(name, result);
        foreach (var parameter in parameters)
            f.Argument(parameter);
        f.Return();
        return f.Build();
    }

    // ── Moves ──────────────────────────────────────────────────────

    [Fact]
    public void A_value_that_owns_memory_cannot_be_moved_out_of_an_array_element()
    {
        // fn take(a: [Owner; 2], i: i64) -> Owner { move a[i] }
        var take = Fn("take", Owner);
        int a = take.Argument(new FixedArrayType(Owner, 2), "a"), i = take.Argument(I64, "i");
        take.Assign(FunctionBuilder.ReturnPlace, Move(new Place(a).Index(i))).Return();
        Rejected(take, BorrowErrorKind.MoveOutOfIndex, "bb0[0]", "cannot move out of index of `a`");

        // fn read(a: [Owner; 2], i: i64) -> i32 { copy a[i].0 }: a number in it is copied
        var read = Fn("read", I32);
        a = read.Argument(new FixedArrayType(Owner, 2), "a");
        i = read.Argument(I64, "i");
        read.Assign(FunctionBuilder.ReturnPlace, Copy(new Place(a).Index(i).Field(0))).Return();
        Accepted(read);
    }

    [Fact]
    public void A_field_moved_out_leaves_the_other_fields_usable()
    {
        // fn split(p: Pair) -> i32 { let a = move p.0; let b = move p.1; a.0 + b.0 }
        var split = Fn("split", I32);
        int p = split.Argument(Pair, "p"), a = split.Local(Owner, "a"), b = split.Local(Owner, "b");
        split.Assign(a, Move(new Place(p).Field(0))).Assign(b, Move(new Place(p).Field(1)))
             .Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(new Place(a).Field(0)), Copy(new Place(b).Field(0)))).Return();
        Accepted(split);

        // ...but not the field itself, nor the whole value
        var again = Fn("again", I32);
        p = again.Argument(Pair, "p");
        a = again.Local(Owner, "a");
        b = again.Local(Owner, "b");
        again.Assign(a, Move(new Place(p).Field(0))).Assign(b, Move(new Place(p).Field(1)))
             .Assign(FunctionBuilder.ReturnPlace, Copy(new Place(p).Field(0).Field(0))).Return();
        Rejected(again, BorrowErrorKind.UseOfMoved, "bb0[2]", "use of moved value `p.0.0` (moved at bb0[0])");

        var whole = Fn("whole", Pair);
        p = whole.Argument(Pair, "p");
        a = whole.Local(Owner, "a");
        whole.Assign(a, Move(new Place(p).Field(1))).Assign(FunctionBuilder.ReturnPlace, Move(p)).Return();
        Rejected(whole, BorrowErrorKind.UseOfMoved, "bb0[1]", "use of moved value `p` (moved at bb0[0])");
    }

    [Fact]
    public void A_field_moved_on_one_path_only_is_moved_after_the_paths_join()
    {
        // fn either(c: bool, p: Pair) -> i32 { if c { a = move p.0 } else { a = move p.1 }; p.1.0 }
        FunctionBuilder Either(string name, int read)
        {
            var f = Fn(name, I32);
            int c = f.Argument(IrType.Bool, "c"), p = f.Argument(Pair, "p"), a = f.Local(Owner, "a");
            int first = f.NewBlock(), second = f.NewBlock(), join = f.NewBlock();
            f.If(Copy(c), first, second);
            f.At(first).Assign(a, Move(new Place(p).Field(0))).Goto(join);
            f.At(second).Assign(a, Move(new Place(p).Field(1))).Goto(join);
            f.At(join).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(p).Field(read).Field(0))).Return();
            return f;
        }
        Rejected(Either("either_first", 0), BorrowErrorKind.UseOfMoved, "bb3[0]", "use of moved value `p.0.0` (moved at bb1[0])");
        Rejected(Either("either_second", 1), BorrowErrorKind.UseOfMoved, "bb3[0]", "use of moved value `p.1.0` (moved at bb2[0])");

        // Moved on both paths or on none, what is read after is the other field: fine.
        var same = Fn("same", I32);
        int flag = same.Argument(IrType.Bool, "c"), pair = same.Argument(Pair, "p"), taken = same.Local(Owner, "a");
        int yes = same.NewBlock(), no = same.NewBlock(), after = same.NewBlock();
        same.If(Copy(flag), yes, no);
        same.At(yes).Assign(taken, Move(new Place(pair).Field(0))).Goto(after);
        same.At(no).Assign(taken, Move(new Place(pair).Field(0))).Goto(after);
        same.At(after).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(pair).Field(1).Field(0))).Return();
        Accepted(same);
    }

    [Fact]
    public void Assigning_a_moved_field_again_makes_it_usable_and_leaves_its_siblings_moved()
    {
        // fn refill(n: Nested, o: Owner) -> i32 { let q = move n.0; n.0.0 = move o; n.0.0.0 }
        FunctionBuilder Refill(string name, int read)
        {
            var f = Fn(name, I32);
            int n = f.Argument(Nested, "n"), o = f.Argument(Owner, "o"), q = f.Local(Pair, "q");
            f.Assign(q, Move(new Place(n).Field(0))).Assign(new Place(n).Field(0).Field(0), Move(o))
             .Assign(FunctionBuilder.ReturnPlace, Copy(new Place(n).Field(0).Field(read).Field(0))).Return();
            return f;
        }
        Accepted(Refill("refill", 0));
        Rejected(Refill("refill_sibling", 1), BorrowErrorKind.UseOfMoved, "bb0[2]", "use of moved value `n.0.1.0` (moved at bb0[0])");
    }

    [Fact]
    public void A_dropped_value_and_a_local_whose_storage_ended_cannot_be_read()
    {
        // fn dead() -> i32 { let x = 1; storage_dead(x); x }
        var dead = Fn("dead", I32);
        int x = dead.Local(I32, "x");
        dead.StorageLive(x).Assign(x, Int(1)).StorageDead(x).Assign(FunctionBuilder.ReturnPlace, Copy(x)).Return();
        Rejected(dead, BorrowErrorKind.UseAfterFree, "bb0[3]", "use of `x` after its storage ended at bb0[2]");

        // fn dropped(p: Owner) -> i32 { drop(p); p.0 }
        var dropped = Fn("dropped", I32);
        int p = dropped.Argument(Owner, "p");
        int next = dropped.NewBlock();
        dropped.Drop(p, next);
        dropped.At(next).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(p).Field(0))).Return();
        Rejected(dropped, BorrowErrorKind.UseAfterFree, "bb1[0]", "use of `p.0` after it was dropped at bb0[0]");

        // Dropping a part that had lost a field replaces what was known of it: the whole part is gone, dropped.
        var part = Fn("part", I32);
        int n = part.Argument(Nested, "n"), a = part.Local(Owner, "a");
        next = part.NewBlock();
        part.Assign(a, Move(new Place(n).Field(0).Field(0))).Drop(new Place(n).Field(0), next);
        part.At(next).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(n).Field(0).Field(1).Field(0))).Return();
        Rejected(part, BorrowErrorKind.UseAfterFree, "bb1[0]", "use of `n.0.1.0` after it was dropped at bb0[1]");

        // What was read before the drop, and the fields the drop did not reach, are fine.
        var before = Fn("before", I32);
        n = before.Argument(Nested, "n");
        next = before.NewBlock();
        before.Drop(new Place(n).Field(0), next);
        before.At(next).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(n).Field(1))).Return();
        Accepted(before);
    }

    // ── Borrows ────────────────────────────────────────────────────

    [Fact]
    public void A_mutably_borrowed_place_cannot_be_borrowed_moved_or_dropped_while_the_borrow_lives()
    {
        // fn shared() { let mut x = 1; let m = &mut x; let s = &x; *m = 2 }
        var shared = Fn("shared", Unit);
        int x = shared.Local(I32, "x", mutable: true), m = shared.Local(IrType.RefMut(I32), "m"), s = shared.Local(IrType.Ref(I32), "s");
        shared.Assign(x, Int(1)).Assign(m, Rvalue.RefMut(x)).Assign(s, Rvalue.Ref(x)).Assign(new Place(m).Deref(), Int(2)).Return();
        Rejected(shared, BorrowErrorKind.ConflictingBorrow, "bb0[2]", "cannot borrow `x` as shared while it is mutably borrowed (mutable borrow of `x` at bb0[1])");

        // ...once the mutable borrow is used for the last time, it can
        var after = Fn("after", I32);
        x = after.Local(I32, "x", mutable: true);
        m = after.Local(IrType.RefMut(I32), "m");
        s = after.Local(IrType.Ref(I32), "s");
        after.Assign(x, Int(1)).Assign(m, Rvalue.RefMut(x)).Assign(new Place(m).Deref(), Int(2)).Assign(s, Rvalue.Ref(x))
             .Assign(FunctionBuilder.ReturnPlace, Copy(new Place(s).Deref())).Return();
        Accepted(after);

        // fn moved(p: Owner) -> i32 { let r = &p; let q = move p; (*r).0 }
        var moved = Fn("moved", I32);
        int p = moved.Argument(Owner, "p"), r = moved.Local(IrType.Ref(Owner), "r"), q = moved.Local(Owner, "q");
        moved.Assign(r, Rvalue.Ref(p)).Assign(q, Move(p)).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(r).Deref().Field(0))).Return();
        Rejected(moved, BorrowErrorKind.ConflictingBorrow, "bb0[1]", "cannot move out of `p` while it is borrowed (shared borrow of `p` at bb0[0])");

        // fn dropped(p: Owner) -> i32 { let r = &p; drop(p); (*r).0 }
        var dropped = Fn("dropped", I32);
        p = dropped.Argument(Owner, "p");
        r = dropped.Local(IrType.Ref(Owner), "r");
        int next = dropped.NewBlock();
        dropped.Assign(r, Rvalue.Ref(p)).Drop(p, next);
        dropped.At(next).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(r).Deref().Field(0))).Return();
        Rejected(dropped, BorrowErrorKind.DroppedWhileBorrowed, "bb0[1]", "`p` dropped while still borrowed (shared borrow of `p` at bb0[0])");

        // fn last_use(p: Owner) -> i32 { let r = &p; let n = (*r).0; drop(p); n }
        var last = Fn("last_use", I32);
        p = last.Argument(Owner, "p");
        r = last.Local(IrType.Ref(Owner), "r");
        next = last.NewBlock();
        last.Assign(r, Rvalue.Ref(p)).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(r).Deref().Field(0))).Drop(p, next);
        last.At(next).Return();
        Accepted(last);
    }

    [Fact]
    public void Overwriting_a_reference_leaves_what_was_borrowed_through_it_borrowed_but_writing_through_it_does_not()
    {
        // fn swap(a: &mut Point, b: &mut Point) -> i32 { let mut r = a; let p = &(*r).0; r = b; *p }
        var swap = Fn("swap", I32);
        int a = swap.Argument(IrType.RefMut(Point), "a"), b = swap.Argument(IrType.RefMut(Point), "b");
        int r = swap.Local(IrType.RefMut(Point), "r", mutable: true), p = swap.Local(IrType.Ref(I32), "p");
        swap.Assign(r, Move(a)).Assign(p, Rvalue.Ref(new Place(r).Deref().Field(0))).Assign(r, Move(b))
            .Assign(FunctionBuilder.ReturnPlace, Copy(new Place(p).Deref())).Return();
        Accepted(swap);

        // fn write(a: &mut Point) -> i32 { let r = a; let p = &(*r).0; (*r).0 = 5; *p }
        var write = Fn("write", I32);
        a = write.Argument(IrType.RefMut(Point), "a");
        r = write.Local(IrType.RefMut(Point), "r");
        p = write.Local(IrType.Ref(I32), "p");
        write.Assign(r, Move(a)).Assign(p, Rvalue.Ref(new Place(r).Deref().Field(0))).Assign(new Place(r).Deref().Field(0), Int(5))
             .Assign(FunctionBuilder.ReturnPlace, Copy(new Place(p).Deref())).Return();
        Rejected(write, BorrowErrorKind.ConflictingBorrow, "bb0[2]", "cannot assign to `(*r).0` while it is borrowed (shared borrow of `(*r).0` at bb0[1])");

        // The other field is another place.
        var other = Fn("other", I32);
        a = other.Argument(IrType.RefMut(Point), "a");
        r = other.Local(IrType.RefMut(Point), "r");
        p = other.Local(IrType.Ref(I32), "p");
        other.Assign(r, Move(a)).Assign(p, Rvalue.Ref(new Place(r).Deref().Field(0))).Assign(new Place(r).Deref().Field(1), Int(5))
             .Assign(FunctionBuilder.ReturnPlace, Copy(new Place(p).Deref())).Return();
        Accepted(other);
    }

    // ── Pointers and objects ───────────────────────────────────────

    [Fact]
    public void Nothing_is_written_through_a_const_pointer()
    {
        // unsafe fn poke(p: *i32) { *p = 1 }
        FunctionBuilder Poke(string name, IrType pointer)
        {
            var f = new FunctionBuilder(name, Unit) { Unsafe = true };
            int p = f.Argument(pointer, "p");
            f.Assign(new Place(p).Deref(), Int(1)).Return();
            return f;
        }
        Rejected(Poke("poke", IrType.Ptr(I32)), BorrowErrorKind.MutationThroughSharedReference, "bb0[0]", "cannot assign to `(*p)`, which is behind a `*` (const) pointer");
        Accepted(Poke("poke_mut", IrType.PtrMut(I32)));

        // unsafe fn lend(p: *Point) { let r = &mut (*p).1 }
        var lend = new FunctionBuilder("lend", Unit) { Unsafe = true };
        int pointer = lend.Argument(IrType.Ptr(Point), "p"), r = lend.Local(IrType.RefMut(I32), "r");
        lend.Assign(r, Rvalue.RefMut(new Place(pointer).Deref().Field(1))).Return();
        Rejected(lend, BorrowErrorKind.MutationThroughSharedReference, "bb0[0]", "cannot borrow as mutable `(*p).1`, which is behind a `*` (const) pointer");
    }

    [Fact]
    public void Fields_of_objects_are_read_and_written_by_value_never_borrowed()
    {
        // fn set(c: gc Cell) -> i32 { (*c).0 = 1; (*c).0 }
        var set = Fn("set", I32);
        int c = set.Argument(IrType.Gc(Cell), "c");
        set.Assign(new Place(c).Deref().Field(0), Int(1)).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(c).Deref().Field(0))).Return();
        Accepted(set);

        // fn lend(c: gc Cell) -> i32 { let r = &(*c).0; *r }
        var lend = Fn("lend", I32);
        c = lend.Argument(IrType.Gc(Cell), "c");
        int r = lend.Local(IrType.Ref(I32), "r");
        lend.Assign(r, Rvalue.Ref(new Place(c).Deref().Field(0))).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(r).Deref())).Return();
        Rejected(lend, BorrowErrorKind.MutationThroughGc, "bb0[0]",
            "cannot borrow `(*c).0`: fields of objects can change through other handles, so they are read by value, never borrowed");

        // fn lend_mut(c: gc Cell) { let r = &mut (*c).0; *r = 2 }
        var lendMut = Fn("lend_mut", Unit);
        c = lendMut.Argument(IrType.Gc(Cell), "c");
        r = lendMut.Local(IrType.RefMut(I32), "r");
        lendMut.Assign(r, Rvalue.RefMut(new Place(c).Deref().Field(0))).Assign(new Place(r).Deref(), Int(2)).Return();
        Rejected(lendMut, BorrowErrorKind.MutationThroughGc, "bb0[0]",
            "cannot borrow `(*c).0` as mutable: fields of objects are read and written by value, never borrowed");

        // A borrow that lives only for the call it is handed to is how the field is read: fn show(c: gc Cell) -> i32 { peek(&(*c).0) }
        var peek = Signature("peek", I32, IrType.Ref(I32));
        var show = Fn("show", I32);
        c = show.Argument(IrType.Gc(Cell), "c");
        r = show.Temp(IrType.Ref(I32));
        int done = show.NewBlock();
        show.Assign(r, Rvalue.Ref(new Place(c).Deref().Field(0))).Call(0, [Move(r)], FunctionBuilder.ReturnPlace, done);
        show.At(done).Return();
        Accepted(show, peek);

        // ...in the block that ends with the call, into the very local passed
        var late = Fn("late", I32);
        c = late.Argument(IrType.Gc(Cell), "c");
        r = late.Temp(IrType.Ref(I32));
        int call = late.NewBlock();
        done = late.NewBlock();
        late.Assign(r, Rvalue.Ref(new Place(c).Deref().Field(0))).Goto(call);
        late.At(call).Call(0, [Move(r)], FunctionBuilder.ReturnPlace, done);
        late.At(done).Return();
        Rejected(late, BorrowErrorKind.MutationThroughGc, "bb0[0]",
            "cannot borrow `(*c).0`: fields of objects can change through other handles, so they are read by value, never borrowed", peek);

        // In `unsafe` code the programmer answers for it.
        var trusted = new FunctionBuilder("trusted", I32) { Unsafe = true };
        c = trusted.Argument(IrType.Gc(Cell), "c");
        r = trusted.Local(IrType.Ref(I32), "r");
        trusted.Assign(r, Rvalue.Ref(new Place(c).Deref().Field(0))).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(r).Deref())).Return();
        Accepted(trusted);
    }

    [Fact]
    public void An_object_that_is_not_of_a_class_is_immutable_outside_unsafe_code_and_may_be_borrowed()
    {
        // fn set(f: gc Frozen) { (*f).0 = 1 }
        FunctionBuilder Set(string name, bool isUnsafe)
        {
            var f = new FunctionBuilder(name, Unit) { Unsafe = isUnsafe };
            int o = f.Argument(IrType.Gc(Frozen), "f");
            f.Assign(new Place(o).Deref().Field(0), Int(1)).Return();
            return f;
        }
        Rejected(Set("set", false), BorrowErrorKind.MutationThroughGc, "bb0[0]", "cannot assign to `(*f).0`: `gc` objects are immutable outside an `unsafe fn`");
        Accepted(Set("set_unsafe", true));

        // fn read(f: gc Frozen) -> i32 { let r = &(*f).0; *r }: nothing can change it meanwhile
        var read = Fn("read", I32);
        int frozen = read.Argument(IrType.Gc(Frozen), "f"), r = read.Local(IrType.Ref(I32), "r");
        read.Assign(r, Rvalue.Ref(new Place(frozen).Deref().Field(0))).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(r).Deref())).Return();
        Accepted(read);
    }

    // ── What a call may keep ───────────────────────────────────────

    /// <summary>
    /// <c>fn caller() { let v: T; let r = &amp;v; let out = callee(r); storage_dead(v); use(out) }</c> with
    /// <c>fn callee(&amp;T) -> R</c>: whether <c>out</c> may point into <c>v</c> is judged by the two types alone.
    /// </summary>
    private static (BorrowErrorKind Kind, string At, string Message)[] Through(IrType lent, IrType result, GenericParam? generic = null)
    {
        var callee = Fn("callee", result);
        if (generic is not null)
            callee.Generic(generic.Name, generic.Constraint);
        callee.Argument(IrType.Ref(lent));
        callee.Return();

        var caller = Fn("caller", Unit);
        if (generic is not null)
            caller.Generic(generic.Name, generic.Constraint);
        int v = caller.Local(lent, "v"), r = caller.Temp(IrType.Ref(lent)), output = caller.Local(result, "out"), kept = caller.Local(result, "kept");
        int after = caller.NewBlock();
        caller.StorageLive(v).Assign(v, Rvalue.ZeroFiller(lent)).Assign(r, Rvalue.Ref(v));
        if (generic is null)
            caller.Call(0, [Move(r)], output, after);
        else
            caller.Call(0, [IrType.Param(0)], [Move(r)], output, after);
        caller.At(after).StorageDead(v).Assign(kept, Move(output)).Return();
        return Errors(caller, callee.Build());
    }

    private static readonly (BorrowErrorKind, string, string)[] StillBorrowed =
        [(BorrowErrorKind.DroppedWhileBorrowed, "bb1[0]", "`v` does not live long enough: still borrowed (borrow at bb0[2])")];

    [Fact]
    public void A_reference_a_call_returns_may_point_into_what_its_arguments_borrow_when_the_types_allow_it()
    {
        var number = IrType.Ref(I32);
        // The very type, a field, a field of a field, an element: `&i32` may point there.
        Assert.Equal(StillBorrowed, Through(I32, number));
        Assert.Equal(StillBorrowed, Through(Point, number));
        Assert.Equal(StillBorrowed, Through(Wrapper, number));
        Assert.Equal(StillBorrowed, Through(new FixedArrayType(Point, 2), number));
        Assert.Equal(StillBorrowed, Through(IrType.Box(Point), number));
        Assert.Equal(StillBorrowed, Through(IrType.Box(IrType.ArrayOf(Point)), number));
        Assert.Equal(StillBorrowed, Through(new OptionalType(IrType.Gc(Point)), number));
        // An array reference may point at an array of the same elements, inline or not.
        Assert.Equal(StillBorrowed, Through(new FixedArrayType(U16, 4), IrType.Ref(IrType.ArrayOf(U16))));
        Assert.Equal(StillBorrowed, Through(IrType.Box(IrType.ArrayOf(U16)), IrType.Ref(IrType.ArrayOf(U16))));

        // Nowhere in bytes for an `&i32`, nor in numbers for an array.
        Assert.Empty(Through(Bytes, number));
        Assert.Empty(Through(U8, number));
        Assert.Empty(Through(new FixedArrayType(U8, 4), number));
        Assert.Empty(Through(new FixedArrayType(U16, 4), IrType.Ref(IrType.ArrayOf(U8))));
        Assert.Empty(Through(Point, IrType.Ref(IrType.ArrayOf(I32))));
        // A result that holds no reference borrows nothing.
        Assert.Empty(Through(I32, I32));
        Assert.Empty(Through(Point, IrType.Box(Point)));
    }

    [Fact]
    public void A_result_that_holds_references_inside_is_judged_by_what_each_may_point_to()
    {
        // In a struct, a box, an inline array, an optional, an array.
        Assert.Equal(StillBorrowed, Through(Point, Holder));
        Assert.Equal(StillBorrowed, Through(Point, IrType.Box(IrType.Ref(I32))));
        Assert.Equal(StillBorrowed, Through(Point, new FixedArrayType(IrType.Ref(I32), 2)));
        Assert.Equal(StillBorrowed, Through(Point, new OptionalType(IrType.Ref(I32))));
        Assert.Equal(StillBorrowed, Through(Point, IrType.Box(IrType.ArrayOf(IrType.Ref(I32)))));
        Assert.Empty(Through(Bytes, Holder));
        Assert.Empty(Through(Bytes, new FixedArrayType(IrType.Ref(I32), 2)));
        Assert.Empty(Through(Bytes, IrType.Box(IrType.ArrayOf(IrType.Ref(I32)))));

        // A type parameter may be a reference to anything: every loan is kept, unless its constraint rules references out.
        Assert.Equal(StillBorrowed, Through(Bytes, IrType.Struct(GenId, IrType.Param(0)), new GenericParam("T")));
        Assert.Equal(StillBorrowed, Through(Bytes, IrType.Param(0), new GenericParam("T")));
        Assert.Empty(Through(Bytes, IrType.Struct(GenId, IrType.Param(0)), new GenericParam("T", TypeConstraint.Plain)));
    }

    [Fact]
    public void A_reference_to_a_reference_handed_to_a_call_keeps_what_the_inner_one_borrows()
    {
        // fn pick(rr: &&i32) -> &i32;   fn f() -> i32 { let x = 1; let r = &x; let rr = &r; let out = pick(rr); storage_dead(x); *out }
        var pick = Signature("pick", IrType.Ref(I32), IrType.Ref(IrType.Ref(I32)));
        FunctionBuilder Caller(string name, bool dies)
        {
            var f = Fn(name, I32);
            int x = f.Local(I32, "x"), r = f.Local(IrType.Ref(I32), "r"), rr = f.Temp(IrType.Ref(IrType.Ref(I32))), output = f.Local(IrType.Ref(I32), "out");
            int after = f.NewBlock();
            f.StorageLive(x).Assign(x, Int(1)).Assign(r, Rvalue.Ref(x)).Assign(rr, Rvalue.Ref(r)).Call(0, [Move(rr)], output, after);
            f.At(after);
            if (dies)
                f.StorageDead(x);
            f.Assign(FunctionBuilder.ReturnPlace, Copy(new Place(output).Deref())).Return();
            return f;
        }
        Rejected(Caller("dies", true), BorrowErrorKind.DroppedWhileBorrowed, "bb1[0]", "`x` does not live long enough: still borrowed (borrow at bb0[2])", pick);
        Accepted(Caller("lives", false), pick);
    }
}
