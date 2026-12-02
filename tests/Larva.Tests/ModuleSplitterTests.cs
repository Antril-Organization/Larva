using Larva.IR;
using Larva.IR.Linking;
using Larva.Runtime.Vm;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// Shaping a module for distribution: trimming it to what its roots reach (ids renumbered), and splitting it into one
/// module per owner that link back into the same program.
/// </summary>
public sealed class ModuleSplitterTests
{
    private static readonly IrType Unit = IrType.Unit, I32 = IrType.I32;

    // Structs, functions, globals and static data of Library(), by index.
    private const int PointId = 0, SpareId = 1, TagId = 2, ThingId = 3, LonelyId = 4;
    private const int MakeFn = 0, HelperFn = 1, MainFn = 2, IdFn = 3, UnusedOnceFn = 4, FarFn = 5, DeadFn = 6, AddFn = 7, ForeignAddFn = 8, OrphanFn = 9;
    private const int CountGlobal = 0, TotalGlobal = 1, FarGlobal = 2, HiddenGlobal = 3;

    /// <summary>
    /// A library of two owners, <c>geom</c> and <c>app</c>, with link-once items, imports, static data and
    /// implementations, some of them used by nothing:
    /// <code>
    /// geom: struct Point; fn make(x, y) -> Point { count = x; helper() … }; fn helper() -> i32 { far() }; global count
    /// app:  fn main() -> i32 { let t: Tag; make(1, 2); id::&lt;i32&gt;(…); total = static#1[…] }; global total; struct Lonely
    /// </code>
    /// </summary>
    private static IrModule Library()
    {
        IrType point = IrType.Struct(PointId), tag = IrType.Struct(TagId);

        var make = new FunctionBuilder("make", point) { Linkage = Linkage.Export };
        int x = make.Argument(I32, "x"), y = make.Argument(I32, "y");
        int h = make.Local(I32, "h");
        int next = make.NewBlock();
        make.StoreGlobal(CountGlobal, Copy(x)).Call(HelperFn, [], h, next);
        make.At(next).Assign(FunctionBuilder.ReturnPlace.Field(0), Copy(x)).Assign(FunctionBuilder.ReturnPlace.Field(1), Copy(y)).Return();

        var helper = new FunctionBuilder("helper", I32);
        int done = helper.NewBlock();
        helper.Call(FarFn, [], FunctionBuilder.ReturnPlace, done);
        helper.At(done).Return();

        var main = new FunctionBuilder("main", I32) { Linkage = Linkage.Export };
        int p = main.Local(point, "p");
        int t = main.Local(tag, "t");
        int n = main.Local(I32, "n", mutable: true);
        int text = main.Local(IrType.Ref(IrType.ArrayOf(IrType.U16)), "text");
        int b1 = main.NewBlock(), b2 = main.NewBlock();
        main.Call(MakeFn, [Int(1), Int(2)], p, b1);
        main.At(b1).Call(IdFn, [I32], [Copy(new Place(p).Field(0))], n, b2);
        main.At(b2).Assign(text, Rvalue.Static(1)).StoreGlobal(TotalGlobal, Copy(n)).Assign(FunctionBuilder.ReturnPlace, Rvalue.ReadGlobal(TotalGlobal)).Return();

        var id = GenericsPrograms.GenericBuilder("id", out var g, ("T", TypeConstraint.Any));
        id.Linkage = Linkage.LinkOnce;
        int value = id.Argument(g[0], "value");
        id.Assign(FunctionBuilder.ReturnPlace, Move(value)).Return();

        var unusedOnce = new FunctionBuilder("unused_once", Unit) { Linkage = Linkage.LinkOnce };
        unusedOnce.Local(IrType.Struct(SpareId), "s");
        unusedOnce.Return();

        var far = new FunctionBuilder("far", I32).ImportFrom("ext::far");
        var dead = new FunctionBuilder("dead", I32).ImportFrom("ext::dead");
        dead.Argument(IrType.Ref(IrType.Struct(ThingId)), "thing");

        // An implementation of the module's own (kept: generic code linked later may need it), and a foreign one.
        var add = new FunctionBuilder("add", I32);
        int a = add.Argument(I32, "a"), b = add.Argument(I32, "b");
        add.Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(a), Copy(b))).Return();
        var foreignAdd = new FunctionBuilder("foreign_add", IrType.I64).ImportFrom("ext::add");
        foreignAdd.Argument(IrType.I64, "a");
        foreignAdd.Argument(IrType.I64, "b");

        var orphan = new FunctionBuilder("orphan", I32);
        orphan.Assign(FunctionBuilder.ReturnPlace, Rvalue.ReadGlobal(HiddenGlobal)).Return();

        return new IrModule(
        [
            new StructDef("Point", I32, I32) { FieldNames = ["x", "y"] },
            new StructDef("Spare", I32) { Linkage = Linkage.LinkOnce },
            new StructDef("Tag", IrType.I64) { Linkage = Linkage.LinkOnce },
            new StructDef("Thing") { Linkage = Linkage.Import, Symbol = "ext::Thing" },
            new StructDef("Lonely", point),
        ],
        [make.Build(), helper.Build(), main.Build(), id.Build(), unusedOnce.Build(), far.Build(), dead.Build(), add.Build(), foreignAdd.Build(), orphan.Build()])
        {
            Name = "lib",
            Data = [new StaticData(IrType.U8, [1, 2, 3]), new StaticData(IrType.U16, [72, 105])],
            Globals =
            [
                new GlobalDef("count", I32, 5) { Linkage = Linkage.Export },
                new GlobalDef("total", I32),
                new GlobalDef("far_total", I32) { Linkage = Linkage.Import, Symbol = "ext::far_total" },
                new GlobalDef("hidden", I32, 9),
            ],
            Implementations = [new Implementation("add(i32, i32)", AddFn), new Implementation("add(i64, i64)", ForeignAddFn)],
        };
    }

    private static string[] Names(IrModule module) =>
    [
        "structs: " + string.Join(" ", module.Structs.Select(s => s.Name)),
        "functions: " + string.Join(" ", module.Functions.Select(f => f.Name)),
        "globals: " + string.Join(" ", module.Globals.Select(g => g.Name)),
        "data: " + string.Join(" ", module.Data.Select(d => d.Values.Length)),
        "implementations: " + string.Join(" ", module.Implementations.Select(i => $"{i.Name}={module.Functions[i.Function].Name}")),
    ];

    // ── Trim ───────────────────────────────────────────────────────

    [Fact]
    public void Trim_keeps_what_the_roots_reach_and_renumbers_it()
    {
        var module = Library();
        var trimmed = ModuleSplitter.Trim(module, _ => false, f => f == MainFn, _ => false);
        Assert.Equal(
        [
            "structs: Point Tag",
            "functions: make helper main id far add",
            "globals: count total",
            "data: 2",
            "implementations: add(i32, i32)=add",
        ], Names(trimmed));
        Assert.Equal("lib", trimmed.Name);

        // Every id follows its item: main's Tag local, its calls to make and id, its static data; helper's call to far.
        var main = trimmed.Functions[2];
        Assert.Equal(IrType.Struct(1), main.Locals[2].Type);
        Assert.Equal(0, ((CallTerminator)main.Blocks[0].Terminator).Function);
        Assert.Equal(3, ((CallTerminator)main.Blocks[1].Terminator).Function);
        Assert.Equal(["_4 = static#0;", "total = copy _3;", "_0 = total;"], main.Blocks[2].Statements.Select(s => Larva.IR.Text.IrPrinter.Format(s, trimmed)));
        Assert.Equal(4, ((CallTerminator)trimmed.Functions[1].Blocks[0].Terminator).Function);
        Assert.Equal(new StaticData(IrType.U16, [72, 105]).ToString(), trimmed.Data[0].ToString());
        // What stays is as it was.
        Assert.Equal(module.Functions[IdFn].ToString(), trimmed.Functions[3].ToString());
        Assert.Equal(module.Globals[CountGlobal], trimmed.Globals[0]);
        Larva.IR.Encoding.IrDecoder.Validate(trimmed);
    }

    [Fact]
    public void Trim_follows_structs_globals_and_roots_of_every_kind()
    {
        var module = Library();
        // A struct root brings the structs of its fields; a global root only itself.
        Assert.Equal(
        [
            "structs: Point Lonely",
            "functions: add",
            "globals: hidden",
            "data: ",
            "implementations: add(i32, i32)=add",
        ], Names(ModuleSplitter.Trim(module, s => s == LonelyId, _ => false, g => g == HiddenGlobal)));
        // A function root brings the globals it reads and the structs of its signature (an import's too).
        Assert.Equal(
        [
            "structs: Thing",
            "functions: dead add orphan",
            "globals: hidden",
            "data: ",
            "implementations: add(i32, i32)=add",
        ], Names(ModuleSplitter.Trim(module, _ => false, f => f is DeadFn or OrphanFn, _ => false)));
        // An imported function that meets a requirement stays only when something uses it.
        Assert.Equal(
        [
            "structs: ",
            "functions: add foreign_add",
            "globals: ",
            "data: ",
            "implementations: add(i32, i32)=add add(i64, i64)=foreign_add",
        ], Names(ModuleSplitter.Trim(module, _ => false, f => f == ForeignAddFn, _ => false)));
        // Everything a root: only the static data nothing reads goes.
        var all = ModuleSplitter.Trim(module, _ => true, _ => true, _ => true);
        Assert.Equal(Names(module with { Data = [module.Data[1]] }), Names(all));
        Assert.Equal((module with { Data = [] }).ToString().Replace("static#1", "static#0"), (all with { Data = [] }).ToString());
        // No roots, no implementations: nothing is left.
        var empty = ModuleSplitter.Trim(module with { Implementations = [] }, _ => false, _ => false, _ => false);
        Assert.Equal(["structs: ", "functions: ", "globals: ", "data: ", "implementations: "], Names(empty));
    }

    [Fact]
    public void A_trimmed_library_keeps_its_exports_and_own_structs()
    {
        var trimmed = ModuleSplitter.TrimLibrary(Library());
        // make and main are exported; Point and Lonely are the library's own; unused link-once copies and imports go.
        Assert.Equal(
        [
            "structs: Point Tag Lonely",
            "functions: make helper main id far add",
            "globals: count total",
            "data: 2",
            "implementations: add(i32, i32)=add",
        ], Names(trimmed));
    }

    // ── Partition ──────────────────────────────────────────────────

    private static ModuleOwners Owners() => new(
        ["geom", null, null, null, "app"],
        ["geom", "geom", "app", null, null, null, null, "geom", null, "app"],
        ["geom", "app", null, "app"]);

    [Fact]
    public void Partition_gives_each_owner_its_items_and_imports_the_others()
    {
        var parts = ModuleSplitter.Partition(Library(), Owners());
        Assert.Equal(["app", "geom"], parts.Select(p => p.Name));
        IrModule app = parts[0], geom = parts[1];

        Assert.Equal(
        [
            "structs: Point Tag Lonely",
            "functions: make main id orphan",
            "globals: total hidden",
            "data: 2",
            "implementations: ",
        ], Names(app));
        Assert.Equal(
        [
            "structs: Point",
            "functions: make helper far add",
            "globals: count",
            "data: ",
            "implementations: add(i32, i32)=add",
        ], Names(geom));

        // app: its own items are exported, geom's are imports by `geom::name`, link-once items travel as they are.
        Assert.Equal((Linkage.Import, "geom::Point"), (app.Structs[0].Linkage, app.Structs[0].Symbol));
        Assert.Equal((Linkage.LinkOnce, null), (app.Structs[1].Linkage, app.Structs[1].Symbol));
        Assert.Equal((Linkage.Export, null), (app.Structs[2].Linkage, app.Structs[2].Symbol));
        var make = app.Functions[0];
        Assert.Equal((Linkage.Import, "geom::make", true, 2, 3), (make.Linkage, make.Symbol, make.IsDeclaration, make.ArgumentCount, make.Locals.Length));
        Assert.Equal("import fn make(_1: i32, _2: i32) -> Point from geom::make;\n", Larva.IR.Text.IrPrinter.Print(make, app));
        Assert.Equal([Linkage.Export, Linkage.LinkOnce, Linkage.Export], app.Functions[1..].Select(f => f.Linkage));
        Assert.Equal([Linkage.Export, Linkage.Export], app.Globals.Select(g => g.Linkage));
        Assert.Equal((System.Numerics.BigInteger?)9, app.Globals[1].Initial);

        // geom: everything it defines is exported (helper and add were internal), its import of ext stays.
        Assert.Equal([Linkage.Export, Linkage.Export, Linkage.Import, Linkage.Export], geom.Functions.Select(f => f.Linkage));
        Assert.Equal("ext::far", geom.Functions[2].Symbol);
        Assert.Equal((Linkage.Export, (System.Numerics.BigInteger?)5), (geom.Globals[0].Linkage, geom.Globals[0].Initial));
        Assert.Equal(Linkage.Export, geom.Structs[0].Linkage);
        Assert.Equal(["ext"], ObjectFile.ImportedModules(geom));
        Assert.Equal(["geom"], ObjectFile.ImportedModules(app));

        foreach (var part in parts)
            Larva.IR.Encoding.IrDecoder.Validate(part);
    }

    [Fact]
    public void An_imported_global_of_another_part_has_no_initial_value()
    {
        // reader (app) reads geom's `count`: in app's part it is an import without the constant.
        var reader = new FunctionBuilder("reader", I32);
        reader.Assign(FunctionBuilder.ReturnPlace, Rvalue.ReadGlobal(0)).Return();
        var module = new IrModule([], [reader.Build()]) { Globals = [new GlobalDef("count", I32, 5)] };
        var parts = ModuleSplitter.Partition(module, new ModuleOwners([], ["app"], ["geom"]));
        Assert.Equal(["app", "geom"], parts.Select(p => p.Name));
        Assert.Equal(new GlobalDef("count", I32) { Linkage = Linkage.Import, Symbol = "geom::count" }, Assert.Single(parts[0].Globals));
        Assert.Equal(new GlobalDef("count", I32, 5) { Linkage = Linkage.Export }, Assert.Single(parts[1].Globals));
        Assert.Empty(parts[1].Functions);
    }

    [Fact]
    public void A_declaration_is_the_signature_alone()
    {
        var function = BasicProgram.Module().Functions[BasicProgram.SumFn];
        var declaration = ModuleSplitter.Declaration(function);
        Assert.True(declaration.IsDeclaration);
        Assert.Equal((Linkage.Import, "sum", 1), (declaration.Linkage, declaration.Name, declaration.ArgumentCount));
        Assert.Equal(function.Locals[..2], declaration.Locals);
        Assert.Null(declaration.Symbol);
        Assert.Equal("import fn sum(_1: i32) -> i32;\n", declaration.ToString());
    }

    [Fact]
    public void The_parts_of_a_program_link_back_into_it()
    {
        // geom: struct Point; global calls; fn make(x, y) -> Point { calls = calls + 1; … }; fn norm1(p: &Point) -> i32 { p.x + p.y }
        // app:  fn main() -> i32 { let p = make(3, 4); let q = make(1, 1); norm1(&p) * 10 + calls }      = 72
        IrType point = IrType.Struct(0);
        var make = new FunctionBuilder("make", point);
        int x = make.Argument(I32, "x"), y = make.Argument(I32, "y");
        int calls = make.Local(I32, "calls", mutable: true);
        make.Assign(calls, Rvalue.ReadGlobal(0))
            .Assign(calls, Rvalue.Binary(BinaryOp.Add, Copy(calls), Int(1)))
            .StoreGlobal(0, Copy(calls))
            .Assign(FunctionBuilder.ReturnPlace.Field(0), Copy(x)).Assign(FunctionBuilder.ReturnPlace.Field(1), Copy(y)).Return();

        var norm = new FunctionBuilder("norm1", I32);
        int p = norm.Argument(IrType.Ref(point), "p");
        norm.Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(new Place(p).Deref().Field(0)), Copy(new Place(p).Deref().Field(1)))).Return();

        var main = new FunctionBuilder("main", I32);
        int a = main.Local(point, "a"), b = main.Local(point, "b");
        int r = main.Local(IrType.Ref(point), "r");
        int n = main.Local(I32, "n", mutable: true), seen = main.Local(I32, "seen");
        int[] next = [main.NewBlock(), main.NewBlock(), main.NewBlock()];
        main.Call(0, [Int(3), Int(4)], a, next[0]);
        main.At(next[0]).Call(0, [Int(1), Int(1)], b, next[1]);
        main.At(next[1]).Assign(r, Rvalue.Ref(a)).Call(1, [Move(r)], n, next[2]);
        main.At(next[2]).Assign(seen, Rvalue.ReadGlobal(0))
            .Assign(n, Rvalue.Binary(BinaryOp.Mul, Copy(n), Int(10)))
            .Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(n), Copy(seen))).Return();

        var whole = new IrModule([new StructDef("Point", I32, I32)], [make.Build(), norm.Build(), main.Build()]) { Globals = [new GlobalDef("calls", I32, 0)] };
        Assert.Equal(72L, new Interpreter(Compiler.Compile(whole).Il!).Run("main"));

        var parts = ModuleSplitter.Partition(whole, new ModuleOwners(["geom"], ["geom", "geom", "app"], ["geom"]));
        Assert.Equal(["app", "geom"], parts.Select(part => part.Name));
        Assert.Equal(["make", "norm1", "main"], parts[0].Functions.Select(f => f.Name));
        Assert.Equal(["make", "norm1"], parts[1].Functions.Select(f => f.Name));

        // Each part is a valid object on its own (through a file too), and together they are the program.
        var objects = parts.Select(part => ObjectFile.Read(ObjectFile.Write(LinkerPrograms.Object(part)))).ToArray();
        var linked = Linker.Link(objects);
        Assert.True(linked.Success, string.Join(" | ", linked.Errors));
        Assert.Equal(72L, new Interpreter(linked.Il!).Run("app::main"));
        Assert.Equal(1, linked.Merged!.Functions.Count(f => f.Name == "geom::make"));
        // app alone does not link: its imports are geom's.
        var alone = Linker.Link([objects[0]]);
        Assert.False(alone.Success);
        Assert.NotEmpty(alone.Errors);
    }
}
