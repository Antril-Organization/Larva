using Larva.IR;
using Larva.IR.Analysis;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// The arena region rules one by one: for each, the smallest function that breaks it (with the error it gets: kind, place
/// and message) and the smallest one that obeys it. How regions nest, and where a value of a region may not go: memory
/// that outlives it, a global, an exception.
/// </summary>
public sealed class RegionRuleTests
{
    private static readonly IrType Unit = IrType.Unit, I32 = IrType.I32;
    private static readonly IrType Point = IrType.Struct(0), Holder = IrType.Struct(1), GcPoint = IrType.Gc(Point);
    private static readonly StructDef[] Structs = [new("Point", I32, I32), new("Holder", IrType.Gc(IrType.Struct(0)), I32)];

    private static (TypeErrorKind Kind, string At, string Message)[] Errors(FunctionBuilder builder, GcConfig? gc = null)
    {
        var function = builder.Build();
        var module = new IrModule(Structs, [function]) { Globals = [new GlobalDef("kept", new OptionalType(GcPoint))] };
        var result = Compiler.Compile(module, new CompilationOptions { Gc = gc ?? GcConfig.Arena, Entry = "" });
        Assert.True(result.Diagnostics.Count == 0, string.Join("\n", result.Diagnostics));
        Assert.Equal(result.TypeErrors.Count == 0, result.Success);
        Assert.All(result.TypeErrors, e => Assert.Equal(function.Name, e.Item));
        return [.. result.TypeErrors.Select(e => (e.Kind, e.At?.ToString() ?? "", e.Message))];
    }

    private static void Accepted(FunctionBuilder builder) => Assert.Empty(Errors(builder));

    private static void Rejected(FunctionBuilder builder, TypeErrorKind kind, string at, string message) => Assert.Equal([(kind, at, message)], Errors(builder));

    /// <summary><c>p = Point { 1, 2 }; g = gc p</c> where the builder is.</summary>
    private static FunctionBuilder Make(FunctionBuilder f, int p, int g) =>
        f.Assign(new Place(p).Field(0), Int(1)).Assign(new Place(p).Field(1), Int(2)).Assign(g, Rvalue.Gc(Move(p)));

    // ── Nesting ────────────────────────────────────────────────────

    [Fact]
    public void A_region_is_not_entered_again_while_it_is_open()
    {
        // fn twice() { region_enter(r0); region_enter(r0); region_exit(r0) }
        var twice = new FunctionBuilder("twice", Unit);
        twice.RegionEnter(0).RegionEnter(0).RegionExit(0).Return();
        Rejected(twice, TypeErrorKind.RegionNesting, "bb0[1]", "region r0 is already open");

        // Closed, it is entered again; and another one opens inside it.
        var again = new FunctionBuilder("again", Unit);
        again.RegionEnter(0).RegionExit(0).RegionEnter(0).RegionEnter(1).RegionExit(1).RegionExit(0).Return();
        Accepted(again);
    }

    [Fact]
    public void Regions_close_innermost_first_and_before_the_function_returns()
    {
        var crossed = new FunctionBuilder("crossed", Unit);
        crossed.RegionEnter(0).RegionEnter(1).RegionExit(0).RegionExit(1).Return();
        Rejected(crossed, TypeErrorKind.RegionNesting, "bb0[2]", "region_exit(r0) while r1 is the innermost open region");

        var unopened = new FunctionBuilder("unopened", Unit);
        unopened.RegionExit(0).Return();
        Rejected(unopened, TypeErrorKind.RegionNesting, "bb0[0]", "region_exit(r0) with no open region");

        var open = new FunctionBuilder("open", Unit);
        open.RegionEnter(0).RegionEnter(1).Return();
        Rejected(open, TypeErrorKind.RegionNesting, "bb0[2]", "returns with open region(s) [r0, r1]");

        // fn branch(c: bool) { if c { region_enter(r0) }; region_exit(r0) }: the paths into the join disagree
        var branch = new FunctionBuilder("branch", Unit);
        int c = branch.Argument(IrType.Bool, "c");
        int enter = branch.NewBlock(), join = branch.NewBlock();
        branch.If(Copy(c), enter, join);
        branch.At(enter).RegionEnter(0).Goto(join);
        branch.At(join).Return();
        Rejected(branch, TypeErrorKind.RegionNesting, "bb2[0]", "paths into bb2 disagree on open regions: [] vs [r0]");
    }

    // ── Where a region's values may not go ─────────────────────────

    [Fact]
    public void A_value_of_a_region_is_not_stored_in_a_global()
    {
        // fn keep() { region { let g = gc Point { 1, 2 }; kept = g } }
        FunctionBuilder Keep(string name, bool inRegion)
        {
            var f = new FunctionBuilder(name, Unit);
            int p = f.Local(Point, "p", mutable: true), g = f.Local(GcPoint, "g"), wrapped = f.Local(new OptionalType(GcPoint), "wrapped");
            if (inRegion)
                f.RegionEnter(0);
            Make(f, p, g).Assign(wrapped, Rvalue.Wrap(Copy(g))).StoreGlobal(0, Copy(wrapped));
            if (inRegion)
                f.RegionExit(0);
            f.Return();
            return f;
        }
        Rejected(Keep("keep", true), TypeErrorKind.RegionEscape, "bb0[5]", "stores a value from region r0 into a global, which outlives every region");
        // Made outside every region of the function, it lives as long as the caller's region.
        Accepted(Keep("keep_outside", false));
    }

    [Fact]
    public void An_exception_carries_nothing_of_the_regions_or_the_arguments_of_the_function()
    {
        // fn pass(h: gc Point) { throw h }
        var pass = new FunctionBuilder("pass", Unit);
        int h = pass.Argument(GcPoint, "h");
        pass.Throw(Move(h));
        Rejected(pass, TypeErrorKind.RegionEscape, "bb0[0]",
            "throws a value from argument `h` (private to the call); exceptions may leave the function, so they must not point into its regions or arguments");

        // fn inside() { region { throw gc Point { 1, 2 } } }
        var inside = new FunctionBuilder("inside", Unit);
        int p = inside.Local(Point, "p", mutable: true), g = inside.Local(GcPoint, "g");
        Make(inside.RegionEnter(0), p, g).Throw(Move(g));
        Rejected(inside, TypeErrorKind.RegionEscape, "bb0[4]",
            "throws a value from region r0; exceptions may leave the function, so they must not point into its regions or arguments");

        // An object made in the caller's region outlives the call: fn fresh() { throw gc Point { 1, 2 } }
        var fresh = new FunctionBuilder("fresh", Unit);
        p = fresh.Local(Point, "p", mutable: true);
        g = fresh.Local(GcPoint, "g");
        Make(fresh, p, g).Throw(Move(g));
        Accepted(fresh);

        // ...and so does an argument of the region the caller allocates in: fn known<'a>(h: gc Point in 'a) { throw h }
        var known = new FunctionBuilder("known", Unit);
        int a = known.RegionParam("a");
        known.CallerRegion = a;
        h = known.Argument(GcPoint, "h", region: a);
        known.Throw(Move(h));
        Accepted(known);

        // In another region of the signature it does not: fn other<'a, 'b>(h: gc Point in 'b) { throw h }
        var other = new FunctionBuilder("other", Unit);
        a = other.RegionParam("a");
        int b = other.RegionParam("b");
        other.CallerRegion = a;
        h = other.Argument(GcPoint, "h", region: b);
        other.Throw(Move(h));
        Rejected(other, TypeErrorKind.RegionEscape, "bb0[0]",
            "throws a value from region 'b; exceptions may leave the function, so they must not point into its regions or arguments");
    }

    /// <summary>
    /// <c>unsafe fn f(holder: &amp;mut Holder [in 'a]) { let target = …; region r0 { let g = gc Point { 1, 2 }; (*target).0 = g } }</c>
    /// with the memory written made in different places.
    /// </summary>
    private enum Memory { OuterRegion, CallerRegion, PrivateArgument, RegionArgument, Box, SameRegion }

    private static FunctionBuilder StoreInto(Memory memory)
    {
        var f = new FunctionBuilder($"into_{memory}", Unit) { Unsafe = true };
        int a = f.RegionParam("a");
        int holder = f.Argument(IrType.RefMut(Holder), "holder", region: memory == Memory.RegionArgument ? a : null);
        int p = f.Local(Point, "p", mutable: true), first = f.Local(GcPoint, "first"), value = f.Local(Holder, "value", mutable: true);
        int g = f.Local(GcPoint, "g");
        Place target;
        // The memory written: an object of an outer region or of the caller's, the argument's, a box of the function.
        int inner = memory == Memory.OuterRegion ? 1 : 0;
        if (memory is Memory.OuterRegion)
            f.RegionEnter(0);
        if (memory is Memory.OuterRegion or Memory.CallerRegion or Memory.SameRegion)
        {
            int made = f.Local(IrType.Gc(Holder), "made");
            if (memory == Memory.SameRegion)
                f.RegionEnter(inner);
            Make(f, p, first).Assign(new Place(value).Field(0), Move(first)).Assign(new Place(value).Field(1), Int(3)).Assign(made, Rvalue.Gc(Move(value)));
            target = new Place(made).Deref().Field(0);
        }
        else if (memory == Memory.Box)
        {
            int box = f.Local(IrType.Box(Holder), "owned", mutable: true);
            f.Assign(value, Rvalue.ZeroFiller(Holder)).Assign(box, Rvalue.Box(Move(value)));
            target = new Place(box).Deref().Field(0);
        }
        else
        {
            int r = f.Local(IrType.RefMut(Holder), "r");
            f.Assign(r, Move(holder));
            target = new Place(r).Deref().Field(0);
        }
        if (memory != Memory.SameRegion)
            f.RegionEnter(inner);
        Make(f, p, g).Assign(target, Move(g)).RegionExit(inner);
        if (memory is Memory.OuterRegion)
            f.RegionExit(0);
        f.Return();
        return f;
    }

    [Fact]
    public void A_value_of_a_region_is_not_stored_in_memory_that_outlives_the_region()
    {
        Rejected(StoreInto(Memory.OuterRegion), TypeErrorKind.RegionEscape, "bb0[11]", "stores a value from region r1 into `(*made).0`, whose memory is in r0");
        Rejected(StoreInto(Memory.CallerRegion), TypeErrorKind.RegionEscape, "bb0[10]", "stores a value from region r0 into `(*made).0`, whose memory is in the caller's region");
        Rejected(StoreInto(Memory.PrivateArgument), TypeErrorKind.RegionEscape, "bb0[5]", "stores a value from region r0 into `(*r).0`, whose memory is in argument `holder`");
        Rejected(StoreInto(Memory.RegionArgument), TypeErrorKind.RegionEscape, "bb0[5]", "stores a value from region r0 into `(*r).0`, whose memory is in 'a");
        Rejected(StoreInto(Memory.Box), TypeErrorKind.RegionEscape, "bb0[6]", "stores a value from region r0 into `(*owned).0`, whose memory is outside every region");
        // Into an object of the same region: they die together.
        Accepted(StoreInto(Memory.SameRegion));
    }

    [Fact]
    public void An_object_of_the_caller_region_goes_into_an_argument_only_when_the_signature_says_they_share_it()
    {
        // fn fill(holder: &mut Holder) { (*holder).0 = gc Point { 1, 2 } }
        FunctionBuilder Fill(string name, bool shared)
        {
            var f = new FunctionBuilder(name, Unit);
            int a = f.RegionParam("a");
            if (shared)
                f.CallerRegion = a;
            int holder = f.Argument(IrType.RefMut(Holder), "holder", region: shared ? a : null);
            int p = f.Local(Point, "p", mutable: true), g = f.Local(GcPoint, "g");
            Make(f, p, g).Assign(new Place(holder).Deref().Field(0), Move(g)).Return();
            return f;
        }
        Rejected(Fill("fill", false), TypeErrorKind.RegionEscape, "bb0[3]",
            "stores a value from the caller's region into `(*holder).0`, whose memory belongs to the caller");
        Accepted(Fill("fill_shared", true));
    }

    [Fact]
    public void A_local_that_held_a_value_of_a_region_is_free_of_it_once_its_storage_ends()
    {
        // fn reuse() -> i32 { let h: Holder; region { h.0 = gc Point { 1, 2 }; h.1 = 1; [storage_dead(h);] } h.1 = 2; h.1 }
        FunctionBuilder Reuse(string name, bool dies)
        {
            var f = new FunctionBuilder(name, I32);
            int p = f.Local(Point, "p", mutable: true), g = f.Local(GcPoint, "g"), h = f.Local(Holder, "h", mutable: true);
            Make(f.RegionEnter(0), p, g).Assign(new Place(h).Field(0), Move(g)).Assign(new Place(h).Field(1), Int(1));
            if (dies)
                f.StorageDead(h);
            f.RegionExit(0).Assign(new Place(h).Field(1), Int(2)).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(h).Field(1))).Return();
            return f;
        }
        Rejected(Reuse("reuse", false), TypeErrorKind.RegionEscape, "bb0[6]", "`h` holds a value from region r0 and is still used after region_exit(r0)");
        Accepted(Reuse("reuse_dead", true));
    }

    [Fact]
    public void A_gc_mode_without_regions_refuses_them()
    {
        var once = new FunctionBuilder("once", Unit);
        once.RegionEnter(0).RegionExit(0).Return();
        Assert.Equal(
            [(TypeErrorKind.RegionsNotAvailable, "bb0[0]", "arena regions are not available in GC mode Default"), (TypeErrorKind.RegionsNotAvailable, "bb0[1]", "arena regions are not available in GC mode Default")],
            Errors(once, GcConfig.Default));
    }
}
