using Larva.IR;
using Larva.IR.Linking;
using Larva.IR.Lowering;
using Larva.IR.Text;
using Larva.Runtime.Vm;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// A linked program cut into native images, at the level of the IR: what a library's DLL exports, foreign code declared
/// and foreign globals behind accessors, the ids a library reads from slots and the program fills in, and the portable
/// type names its manifest lists them by.
/// </summary>
public sealed class NativeImagesTests
{
    private static readonly IrType Unit = IrType.Unit, I32 = IrType.I32;

    // ── The linked program: counter (a library) and app ────────────

    /// <summary>
    /// <code>
    /// counter: export global count = 5; global hidden; export fn bump(by: i32) -> i32 { count = count + by; count }
    ///          fn secret() -> i32; export fn twice&lt;T&gt;(x: T) -> T
    /// app:     global runs; fn main() -> i32 { runs = 1; bump(2); count = count + 10; twice(count) + runs }      = 35
    /// </code>
    /// </summary>
    private static LinkResult Linked(bool lower = false)
    {
        var (counter, app) = CounterProgram();
        var linked = Linker.Link([LinkerPrograms.Object(counter), LinkerPrograms.Object(app)], new LinkOptions { LowerToIl = lower });
        Assert.True(linked.Success, string.Join(" | ", linked.Errors));
        return linked;
    }

    /// <summary>The two modules of <see cref="Linked"/>.</summary>
    internal static (IrModule Counter, IrModule App) CounterProgram()
    {
        var bump = new FunctionBuilder("bump", I32) { Linkage = Linkage.Export };
        int by = bump.Argument(I32, "by");
        int now = bump.Local(I32, "now", mutable: true);
        bump.Assign(now, Rvalue.ReadGlobal(0))
            .Assign(now, Rvalue.Binary(BinaryOp.Add, Copy(now), Copy(by)))
            .StoreGlobal(0, Copy(now))
            .Assign(FunctionBuilder.ReturnPlace, Copy(now)).Return();
        var secret = new FunctionBuilder("secret", I32);
        secret.Assign(FunctionBuilder.ReturnPlace, Rvalue.ReadGlobal(1)).Return();
        var twice = GenericsPrograms.GenericBuilder("twice", out var t, ("T", TypeConstraint.Numeric));
        twice.Linkage = Linkage.Export;
        int x = twice.Argument(t[0], "x");
        twice.Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(x), Copy(x))).Return();
        var counter = new IrModule([], [bump.Build(), secret.Build(), twice.Build()])
        {
            Name = "counter",
            Globals = [new GlobalDef("count", I32, 5) { Linkage = Linkage.Export }, new GlobalDef("hidden", I32, 1)],
        };

        var bumpImport = new FunctionBuilder("bump", I32).ImportFrom("counter::bump");
        bumpImport.Argument(I32, "by");
        var twiceImport = GenericsPrograms.GenericBuilder("twice", out var u, ("T", TypeConstraint.Numeric)).ImportFrom("counter::twice");
        twiceImport.Argument(u[0], "x");
        var main = new FunctionBuilder("main", I32) { Linkage = Linkage.Export };
        int n = main.Local(I32, "n", mutable: true), runs = main.Local(I32, "runs");
        int b1 = main.NewBlock(), b2 = main.NewBlock();
        main.StoreGlobal(1, Int(1)).Call(0, [Int(2)], n, b1);
        main.At(b1).Assign(n, Rvalue.ReadGlobal(0))
            .Assign(n, Rvalue.Binary(BinaryOp.Add, Copy(n), Int(10)))
            .StoreGlobal(0, Copy(n))
            .Assign(n, Rvalue.ReadGlobal(0))
            .Call(1, [I32], [Copy(n)], n, b2);
        main.At(b2).Assign(runs, Rvalue.ReadGlobal(1))
            .Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(n), Copy(runs))).Return();
        var app = new IrModule([], [bumpImport.Build(), twiceImport.Build(), main.Build()])
        {
            Name = "app",
            Globals = [new GlobalDef("count", I32) { Linkage = Linkage.Import, Symbol = "counter::count" }, new GlobalDef("runs", I32)],
        };
        return (counter, app);
    }

    private static IrFunction Function(IrModule module, string name) => module.Functions.Single(f => f.Name == name);

    [Fact]
    public void The_program_runs_as_one_image()
    {
        var linked = Linked(lower: true);
        Assert.Equal(35L, new Interpreter(linked.Il!).Run("app::main")); // count = 5 + 2 + 10 = 17, twice(17) = 34, + runs = 35
    }

    [Fact]
    public void A_linked_name_belongs_to_the_module_before_its_separator()
    {
        Assert.Equal("counter", NativeImages.ModuleOf("counter::bump"));
        Assert.Equal("System.IO", NativeImages.ModuleOf("System.IO::File::Read"));
        Assert.Equal("", NativeImages.ModuleOf("larva_print_i64"));
        Assert.Equal("", NativeImages.ModuleOf(""));
        Assert.Equal("", NativeImages.ModuleOf("::x"));
    }

    [Fact]
    public void A_library_exports_its_functions_its_global_accessors_and_its_id_setter()
    {
        var plain = new FunctionBuilder("plain", Unit) { Linkage = Linkage.Export };
        plain.Return();
        var overload = new FunctionBuilder("area(i32, i32)", Unit) { Linkage = Linkage.Export };
        overload.Return();
        var named = new FunctionBuilder("named", Unit) { Linkage = Linkage.Export };
        named.Return();
        var mangled = new FunctionBuilder("mangled", Unit) { Linkage = Linkage.Export };
        mangled.Return();
        var generic = GenericsPrograms.GenericBuilder("generic", out _, ("T", TypeConstraint.Any));
        generic.Linkage = Linkage.Export;
        generic.Assign(FunctionBuilder.ReturnPlace, Rvalue.Zero(IrType.Param(0))).Return();
        var inner = new FunctionBuilder("inner", Unit);
        inner.Return();
        var module = new IrModule([],
        [
            plain.Build(), overload.Build(),
            named.Build() with { Attributes = [new IrAttribute("Larva.Export", [new TextArgument("lib_named")])] },
            mangled.Build() with { Mangled = true },
            generic.Build(), inner.Build(),
        ])
        {
            Name = "lib",
            Globals =
            [
                new GlobalDef("count", I32) { Linkage = Linkage.Export },
                new GlobalDef("hidden", I32),
                new GlobalDef("slot", IrType.Param(0)) { Linkage = Linkage.Export, GenericCount = 1 },
            ],
        };
        Assert.Equal(
        [
            "lib::plain", "lib::area(i32, i32)", "lib::named", "lib::mangled", "lib::count.$get", "lib::count.$set", "lib::$ids.set",
        ], NativeImages.Exports(module));
        // As symbols: prefixed, hashed when the name is mangled or cannot be written in an export list, or the C name asked for.
        Assert.Equal(
        [
            "L_lib::plain",
            $"L_${NativeSymbols.Hash("lib::area(i32, i32)"):x16}",
            "lib_named",
            $"L_${NativeSymbols.Hash("lib::mangled"):x16}",
            "L_lib::count.$get", "L_lib::count.$set", "L_lib::$ids.set",
        ], NativeImages.ExportSymbols(module, "L_"));
        Assert.Equal(["empty::$ids.set"], NativeImages.Exports(new IrModule([], []) { Name = "empty" }));

        Assert.Equal("lib::plain", NativeSymbols.Of("lib::plain", mangled: true, prefix: null));
        Assert.Equal("larva_print_i64", NativeSymbols.Of("larva_print_i64", mangled: true, prefix: "L_"));
        Assert.Equal("L_$af63dc4c8601ec8c", NativeSymbols.Of("a", mangled: true, prefix: "L_")); // FNV-1a 64 of "a"
        Assert.Equal($"L_${NativeSymbols.Hash("op==(A, B)"):x16}", NativeSymbols.Of("op==(A, B)", mangled: false, prefix: "L_"));
        Assert.Equal("lib_named", NativeSymbols.Of(module.Functions[2], "L_"));
        Assert.Equal("named", NativeSymbols.Of(module.Functions[2], null));
        Assert.Null(NativeSymbols.ExportName(module.Functions[0]));
    }

    // ── Prepare ────────────────────────────────────────────────────

    [Fact]
    public void The_program_image_declares_the_library_code_and_reaches_its_globals_through_accessors()
    {
        var linked = Linked();
        var merged = linked.Merged!;
        var prepared = NativeImages.Prepare(linked, new HashSet<string> { "counter" }, own: null);
        var image = prepared.Merged!;

        // The library's functions are declarations of their linked names; generic ones are instantiated here, so they stay.
        var bump = Function(image, "counter::bump");
        Assert.Equal((true, Linkage.Import, "counter::bump", 1), (bump.IsDeclaration, bump.Linkage, bump.Symbol, bump.ArgumentCount));
        Assert.True(Function(image, "counter::secret").IsDeclaration);
        Assert.False(Function(image, "counter::twice").IsDeclaration);
        Assert.False(Function(image, "app::main").IsDeclaration);

        // Accessors of the library's globals (hidden too: the image cannot tell), declared after the program's functions.
        Assert.Equal(merged.Functions.Length + 4, image.Functions.Length);
        Assert.Equal(["counter::count.$get", "counter::count.$set", "counter::hidden.$get", "counter::hidden.$set"], image.Functions[merged.Functions.Length..].Select(f => f.Name));
        var get = Function(image, "counter::count.$get");
        var set = Function(image, "counter::count.$set");
        Assert.Equal("import fn counter::count.$get() -> i32 from counter::count.$get;\n", get.ToString());
        Assert.Equal("import fn counter::count.$set(_1: i32) -> () from counter::count.$set;\n", set.ToString());
        Assert.Equal(merged.Globals, image.Globals);

        // main: every read and write of `count` is a call, the block split after it; its own `runs` is left alone.
        int getIndex = Array.IndexOf(image.Functions, get), setIndex = Array.IndexOf(image.Functions, set);
        var main = Function(image, "app::main");
        var before = Function(merged, "app::main");
        Assert.Equal(before.Blocks.Length + 3, main.Blocks.Length);
        Assert.Equal(new LocalDecl(Unit, "$unit", Mutable: true), main.Locals[^1]);
        Assert.Equal(before.Locals.Length + 1, main.Locals.Length);
        int runs = Array.FindIndex(image.Globals, g => g.Name == "app::runs");
        var calls = main.Blocks.Select(b => b.Terminator).OfType<CallTerminator>().Where(c => c.Function == getIndex || c.Function == setIndex).ToArray();
        Assert.Equal([getIndex, setIndex, getIndex], calls.Select(c => c.Function));
        Assert.Equal([new Place(1), new Place(main.Locals.Length - 1), new Place(1)], calls.Select(c => c.Destination));
        Assert.Equal([Copy(1)], calls[1].Arguments);
        Assert.DoesNotContain(main.Blocks.SelectMany(b => b.Statements), s => s is AssignStatement { Value: GlobalRvalue read } && read.Global != runs || s is StoreGlobalStatement store && store.Global != runs);
        Assert.Equal(2, main.Blocks.SelectMany(b => b.Statements).Count(s => s is AssignStatement { Value: GlobalRvalue } or StoreGlobalStatement));
        // Followed from the entry, the statements and calls are in their old order.
        Assert.Equal(
            "app::runs = const 1_i32; | call counter::bump | call counter::count.$get | _1 = Add(copy _1, const 10_i32); | call counter::count.$set | call counter::count.$get | call counter::twice | "
            + "_2 = app::runs; | _0 = Add(copy _1, copy _2); | return", Trace(main, image));
        Assert.Equal(linked.Roots, prepared.Roots);
        Larva.IR.Encoding.IrDecoder.Validate(image);

        // Nothing foreign: the program is left as it is.
        var whole = NativeImages.Prepare(linked, new HashSet<string>(), own: null);
        Assert.Equal(merged.ToString(), whole.Merged!.ToString());
    }

    /// <summary>The statements and calls of a function without branches, in the order they run.</summary>
    private static string Trace(IrFunction function, IrModule module)
    {
        var steps = new List<string>();
        for (int block = 0; ;)
        {
            steps.AddRange(function.Blocks[block].Statements.Select(s => IrPrinter.Format(s, module)));
            if (function.Blocks[block].Terminator is not CallTerminator call)
            {
                steps.Add(IrPrinter.Format(function.Blocks[block].Terminator, module).TrimEnd(';'));
                return string.Join(" | ", steps);
            }
            steps.Add($"call {module.Functions[call.Function].Name}");
            block = call.Target;
        }
    }

    [Fact]
    public void A_library_image_defines_the_accessors_of_its_globals_and_roots_its_exports()
    {
        var linked = Linked();
        var merged = linked.Merged!;
        var prepared = NativeImages.Prepare(linked, new HashSet<string> { "app" }, own: "counter");
        var image = prepared.Merged!;

        // The program's code is foreign here; the library's own globals get exported accessors, defined.
        Assert.True(Function(image, "app::main").IsDeclaration);
        Assert.False(Function(image, "counter::bump").IsDeclaration);
        var names = image.Functions[merged.Functions.Length..].Select(f => f.Name).ToArray();
        Assert.Equal(["counter::count.$get", "counter::count.$set", "counter::hidden.$get", "counter::hidden.$set", "app::runs.$get", "app::runs.$set"], names);
        foreach (string accessor in names[..4])
            Assert.Equal((false, Linkage.Export), (Function(image, accessor).IsDeclaration, Function(image, accessor).Linkage));
        foreach (string accessor in names[4..])
            Assert.Equal((true, Linkage.Import, accessor), (Function(image, accessor).IsDeclaration, Function(image, accessor).Linkage, Function(image, accessor).Symbol));

        // Roots: the library's exported, non-generic functions and its accessors (not secret, not the generic twice).
        var roots = prepared.Roots.Select(r => image.Functions[r].Name).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["counter::bump", "counter::count.$get", "counter::count.$set", "counter::hidden.$get", "counter::hidden.$set"], roots);

        // The library alone (nothing foreign) is a program the VM runs: its accessors read and write the global.
        var alone = NativeImages.Prepare(linked with { Merged = merged with { Functions = [.. merged.Functions.Where(f => f.Name.StartsWith("counter::"))], Globals = [.. merged.Globals.Where(g => g.Name.StartsWith("counter::"))] } },
            new HashSet<string>(), own: "counter");
        var compiled = Compiler.Compile(alone.Merged!, new CompilationOptions { Entry = "" });
        Assert.True(compiled.Success, string.Join("\n", compiled.TypeErrors.Select(e => e.ToString()).Concat(compiled.Diagnostics.Select(d => d.ToString()))));
        var vm = new Interpreter(compiled.Il!);
        Assert.Equal(5L, vm.Run("counter::count.$get"));
        vm.Run("counter::count.$set", 40);
        Assert.Equal(40L, vm.Run("counter::count.$get"));
        Assert.Equal(42L, vm.Run("counter::bump", 2));
        Assert.Equal(1L, vm.Run("counter::hidden.$get"));
    }

    // ── Ids ────────────────────────────────────────────────────────

    /// <summary>
    /// <code>
    /// class Shape; class Circle : Shape; class Other
    /// fn kind() -> i32 { typeid gc Circle }  fn first() -> i32 { classid Shape }  fn last() -> i32 { classid.end Shape }
    /// fn again() -> i32 { typeid gc Circle + typeid i64 }
    /// </code>
    /// </summary>
    private static IrModule Shapes()
    {
        static IrFunction Id(string name, params Rvalue[] values)
        {
            var f = new FunctionBuilder(name, IrType.I32) { Linkage = Linkage.Export };
            int part = f.Local(IrType.I32, "part", mutable: true);
            f.Assign(FunctionBuilder.ReturnPlace, Int(0));
            foreach (var value in values)
                f.Assign(part, value).Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(FunctionBuilder.ReturnPlace), Copy(part)));
            f.Return();
            return f.Build();
        }
        IrType circle = IrType.Gc(IrType.Struct(1));
        return new IrModule(
        [
            new StructDef("shapes::Shape", I32) { Mutable = true, Linkage = Linkage.Export },
            new StructDef("shapes::Circle", I32, I32) { Mutable = true, Base = new StructType(0), Linkage = Linkage.Export },
            new StructDef("shapes::Other", I32) { Mutable = true, Linkage = Linkage.Export },
        ],
        [
            Id("shapes::kind", Rvalue.TypeId(circle)),
            Id("shapes::first", Rvalue.ClassId(IrType.Struct(0))),
            Id("shapes::last", Rvalue.ClassId(IrType.Struct(0), end: true)),
            Id("shapes::again", Rvalue.TypeId(circle), Rvalue.TypeId(IrType.I64)),
        ])
        { Name = "shapes" };
    }

    [Fact]
    public void A_program_numbers_its_types_and_classes_itself()
    {
        var compiled = Compiler.Compile(Shapes(), new CompilationOptions { Entry = "" });
        var vm = new Interpreter(compiled.Il!);
        // Type ids from the types' names, below what plugins' own types get (2^24); class ids a preorder (Shape 1, Circle 2, Other 3), a class's range ending after its last subclass.
        long circle = (long)vm.Run("shapes::kind")!, number = (long)vm.Run("shapes::again")! - circle; // the second adds that of i64 to it
        Assert.InRange(circle, 1, (1 << 24) - 1);
        Assert.InRange(number, 1, (1 << 24) - 1);
        Assert.NotEqual(circle, number);
        Assert.Equal(1L, vm.Run("shapes::first"));
        Assert.Equal(3L, vm.Run("shapes::last"));

        // Published for its plugins.
        var slots = new IdSlots { Publish = true };
        Monomorphizer.Run(Shapes(), GenericsMode.Specialize, null, slots);
        Assert.Empty(slots.Entries);
        Assert.Equal(
        [
            $"Type gc shapes::Circle = {circle}", $"Type i64 = {number}",
            "Class shapes::Circle = 2", "ClassEnd shapes::Circle = 3",
            "Class shapes::Shape = 1", "ClassEnd shapes::Shape = 3",
            "Class shapes::Other = 3", "ClassEnd shapes::Other = 4",
        ], slots.Published.Select(p => $"{p.Kind} {IrPrinter.FormatType(p.Type, Shapes())} = {p.Value}"));

        // The same whatever else the program asks for, and in whatever order: the code that names them does not change.
        var early = new FunctionBuilder("shapes::early", IrType.I32) { Linkage = Linkage.Export };
        early.Assign(FunctionBuilder.ReturnPlace, Rvalue.TypeId(IrType.F64)).Assign(FunctionBuilder.ReturnPlace, Rvalue.TypeId(IrType.I64)).Return();
        var more = Shapes();
        more = new IrModule([.. more.Structs], [early.Build(), .. more.Functions]) { Name = "shapes" };
        slots = new IdSlots { Publish = true };
        Monomorphizer.Run(more, GenericsMode.Specialize, null, slots);
        Assert.Equal([$"gc shapes::Circle = {circle}", $"i64 = {number}"],
            slots.Published.Where(p => p.Kind == IdKind.Type && p.Type != IrType.F64).Select(p => $"{IrPrinter.FormatType(p.Type, more)} = {p.Value}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_library_reads_its_ids_from_slots_that_its_setter_fills()
    {
        var module = Shapes();
        var slots = new IdSlots();
        var concrete = Monomorphizer.Run(module, GenericsMode.Specialize, null, slots);
        // One slot per id asked, in order; asked again, the same slot.
        Assert.Equal(["Type gc shapes::Circle", "Class shapes::Shape", "ClassEnd shapes::Shape", "Type i64"], slots.Entries.Select(e => $"{e.Kind} {IrPrinter.FormatType(e.Type, module)}"));
        Assert.Equal(["$id.0", "$id.1", "$id.2", "$id.3"], slots.Entries.Select(e => concrete.Globals[e.Global].Name));
        Assert.All(slots.Entries, e => Assert.Equal(I32, concrete.Globals[e.Global].Type));
        Assert.Empty(slots.Published);
        Assert.Equal(["_1 = $id.0;", "_1 = $id.3;"], Function(concrete, "shapes::again").Blocks[0].Statements.OfType<AssignStatement>().Where(a => a.Value is GlobalRvalue).Select(a => IrPrinter.Format(a, concrete)));

        var (withSetter, manifest) = NativeImages.AddIdSetter(concrete, slots, module, "shapes");
        Assert.Equal(["0 gc shapes::Circle", "1 shapes::Shape", "2 shapes::Shape", "0 i64"], manifest);
        var setter = withSetter.Functions[^1];
        Assert.Equal(("shapes::$ids.set", Linkage.Export, 1), (setter.Name, setter.Linkage, setter.ArgumentCount));
        Assert.Equal(IrType.Ref(IrType.ArrayOf(I32)), setter.Locals[1].Type);
        Assert.Equal(concrete.Functions.Length + 1, withSetter.Functions.Length);

        // A program gives the ids (here 11, 22, 33, 44): the library's code then reads them.
        var driver = new FunctionBuilder("driver", Unit);
        int ids = driver.Local(IrType.Box(IrType.ArrayOf(I32)), "ids", mutable: true);
        int view = driver.Local(IrType.Ref(IrType.ArrayOf(I32)), "view");
        int at = driver.Local(IrType.U64, "at", mutable: true);
        int unit = driver.Local(Unit, "unit");
        int done = driver.NewBlock();
        driver.Assign(ids, Rvalue.NewArray(AllocKind.Box, I32, Int(4, IrType.U64)));
        for (int i = 0; i < 4; i++)
            driver.Assign(at, Int(i, IrType.U64)).Assign(new Place(ids).Deref().Index(at), Int(11 * (i + 1)));
        driver.Assign(view, Rvalue.Ref(new Place(ids).Deref())).Call(withSetter.Functions.Length - 1, [Move(view)], unit, done);
        driver.At(done).Return();
        var compiled = Compiler.Compile(withSetter with { Functions = [.. withSetter.Functions, driver.Build()] }, new CompilationOptions { Entry = "" });
        Assert.True(compiled.Success, string.Join("\n", compiled.TypeErrors.Select(e => e.ToString()).Concat(compiled.Diagnostics.Select(d => d.ToString()))));
        var vm = new Interpreter(compiled.Il!);
        Assert.Equal(0L, vm.Run("shapes::kind")); // before the program has set them
        vm.Run("driver");
        Assert.Equal(11L, vm.Run("shapes::kind"));
        Assert.Equal(22L, vm.Run("shapes::first"));
        Assert.Equal(33L, vm.Run("shapes::last"));
        Assert.Equal(55L, vm.Run("shapes::again"));
    }

    [Fact]
    public void The_program_gives_each_library_the_ids_its_manifest_lists()
    {
        var program = new LinkResult(null, []) { Merged = Shapes(), Roots = new HashSet<int> { 0 } };
        var manifests = new Dictionary<string, IReadOnlyList<string>>
        {
            ["zeta"] = ["1 shapes::Other"],
            ["none"] = [],
            ["alpha"] = ["0 gc shapes::Circle", "1 shapes::Shape", "2 shapes::Shape", "0 &mut ?gc shapes::Other"],
        };
        var (prepared, init) = NativeImages.AddIdInit(program, manifests);
        var module = prepared.Merged!;
        // The setters of the libraries with ids (in name order), declared, then $native.init, a root.
        Assert.Equal(["alpha::$ids.set", "zeta::$ids.set", "$native.init"], module.Functions[4..].Select(f => f.Name));
        Assert.Equal(6, init);
        Assert.Equal([0, 6], prepared.Roots.Order());
        Assert.Equal("import fn alpha::$ids.set(_1: &[i32]) -> () from alpha::$ids.set;\n", module.Functions[4].ToString());

        var body = module.Functions[init];
        var statements = body.Blocks[0].Statements.Select(s => IrPrinter.Format(s, module)).ToArray();
        Assert.Equal(
        [
            "_4 = box [i32; const 4_u64];",
            "_3 = typeid gc shapes::Circle;", "_2 = const 0_u64;", "(*_4)[_2] = copy _3;",
            "_3 = classid shapes::Shape;", "_2 = const 1_u64;", "(*_4)[_2] = copy _3;",
            "_3 = classid.end shapes::Shape;", "_2 = const 2_u64;", "(*_4)[_2] = copy _3;",
            "_3 = typeid &mut ?gc shapes::Other;", "_2 = const 3_u64;", "(*_4)[_2] = copy _3;",
            "_5 = &(*_4);",
        ], statements);
        Assert.Equal("_1 = alpha::$ids.set(move _5) -> bb1;", IrPrinter.Format(body.Blocks[0].Terminator, module));
        Assert.Equal("_1 = zeta::$ids.set(move _7) -> bb2;", IrPrinter.Format(body.Blocks[1].Terminator, module));
        Assert.IsType<ReturnTerminator>(body.Blocks[2].Terminator);
        Assert.Empty(Larva.IR.Analysis.TypeChecker.Check(module, GcConfig.Default));

        // A library built with a type the program does not have.
        var stale = new Dictionary<string, IReadOnlyList<string>> { ["alpha"] = ["0 gc shapes::Square"] };
        var error = Assert.Throws<InvalidOperationException>(() => NativeImages.AddIdInit(program, stale));
        Assert.Equal("alpha: the program has no type `gc shapes::Square` the library was built with: rebuild it", error.Message);

        // No library has ids: $native.init does nothing.
        var (empty, emptyInit) = NativeImages.AddIdInit(program, new Dictionary<string, IReadOnlyList<string>> { ["none"] = [] });
        var nothing = empty.Merged!.Functions[emptyInit];
        Assert.Equal(("$native.init", 4, 0), (nothing.Name, nothing.Locals.Length, nothing.ArgumentCount));
        Assert.Empty(Assert.Single(nothing.Blocks).Statements);
        Assert.IsType<ReturnTerminator>(nothing.Blocks[0].Terminator);
        Assert.Equal(Shapes().Functions.Length + 1, empty.Merged.Functions.Length);
    }

    [Fact]
    public void Exception_type_ids_are_a_hash_of_the_type_name_the_same_in_every_image()
    {
        static int Fnv(string text)
        {
            uint hash = 2166136261;
            foreach (char c in text)
                hash = (hash ^ c) * 16777619;
            return (int)(hash & 0x7FFFFFFF);
        }
        var shapes = Shapes();
        Assert.Equal(Fnv("i32"), NativeImages.ExceptionTypeId(I32, shapes));
        Assert.Equal(Fnv("gc shapes::Circle"), NativeImages.ExceptionTypeId(IrType.Gc(IrType.Struct(1)), shapes));
        // Another image numbers the struct differently: the id is the same.
        var reordered = shapes with { Structs = [shapes.Structs[2], shapes.Structs[1], shapes.Structs[0]] };
        Assert.Equal(NativeImages.ExceptionTypeId(IrType.Gc(IrType.Struct(1)), shapes), NativeImages.ExceptionTypeId(IrType.Gc(IrType.Struct(1)), reordered));
        Assert.Equal(NativeImages.ExceptionTypeId(IrType.Struct(0), shapes), NativeImages.ExceptionTypeId(IrType.Struct(2), reordered));
        Assert.NotEqual(NativeImages.ExceptionTypeId(I32, shapes), NativeImages.ExceptionTypeId(IrType.I64, shapes));
        Assert.All(new[] { I32, IrType.Bool, IrType.Struct(0), IrType.Ref(I32), IrType.Box(IrType.Struct(2)) }, t => Assert.True(NativeImages.ExceptionTypeId(t, shapes) > 0));
    }

    // ── Type names ─────────────────────────────────────────────────

    [Fact]
    public void Type_names_read_back_in_a_module_that_numbers_its_structs_differently()
    {
        var module = new IrModule(
        [
            new StructDef("geom::Point", I32, I32),
            new StructDef("*::Pair", IrType.Param(0), IrType.Param(1)) { Generics = [new GenericParam("A"), new GenericParam("B")], Linkage = Linkage.LinkOnce },
            new StructDef("*@2::Node", I32) { Linkage = Linkage.LinkOnce },
        ], []);
        var other = module with { Structs = [module.Structs[2], module.Structs[0], module.Structs[1]] };
        IrType color = new PrimitiveType(Primitive.U8) { Enum = "Game.Color" };
        IrType point = IrType.Struct(0), pair = IrType.Struct(1, I32, IrType.Struct(1, point, IrType.Gc(point))), node = IrType.Struct(2);
        var cases = new (IrType Type, string Name)[]
        {
            (I32, "i32"), (Unit, "()"), (IrType.F128, "f128"), (IrType.U256, "u256"), (IrType.Bool, "bool"),
            (point, "geom::Point"),
            (IrType.Ref(point), "&geom::Point"), (IrType.RefMut(point), "&mut geom::Point"),
            (IrType.Ptr(I32), "*i32"), (IrType.PtrMut(point), "*mut geom::Point"),
            (IrType.Gc(point), "gc geom::Point"), (IrType.Box(IrType.U8), "box u8"),
            (new OptionalType(IrType.Gc(node)), "?gc *@2::Node"),
            (pair, "*::Pair<i32, *::Pair<geom::Point, gc geom::Point>>"),
            (IrType.Ptr(IrType.Struct(1, I32, I32)), "**::Pair<i32, i32>"),
            (IrType.PtrMut(node), "*mut *@2::Node"),
            (node, "*@2::Node"),
            (color, "u8@Game.Color"), (IrType.ArrayOf(color), "[u8@Game.Color]"), (IrType.Struct(1, color, I32), "*::Pair<u8@Game.Color, i32>"),
        };
        var renumber = new IdMap(s => (s + 1) % 3, f => f, g => g, d => d);
        foreach (var (type, name) in cases)
        {
            Assert.Equal(name, TypeNames.Format(type, module));
            Assert.Equal(type, TypeNames.Parse(name, module));
            Assert.Equal(renumber.Type(type), TypeNames.Parse(name, other));
        }
    }

    [Fact]
    public void Array_type_names_read_back()
    {
        var module = new IrModule([new StructDef("geom::Point", I32, I32)], []);
        IrType point = IrType.Struct(0);
        foreach (var type in new[] { IrType.ArrayOf(I32), IrType.Box(IrType.ArrayOf(IrType.U8)), IrType.Gc(IrType.ArrayOf(point)), IrType.ArrayOf(IrType.ArrayOf(point)), IrType.Ref(IrType.ArrayOf(new OptionalType(IrType.Gc(point)))) })
            Assert.Equal(type, TypeNames.Parse(TypeNames.Format(type, module), module));
        Assert.Equal("[[geom::Point]]", TypeNames.Format(IrType.ArrayOf(IrType.ArrayOf(point)), module));

        // The same through a manifest: a library that asked for `typeid gc [u8]` gets it from the program.
        var program = new LinkResult(null, []) { Merged = Shapes() };
        var (prepared, init) = NativeImages.AddIdInit(program, new Dictionary<string, IReadOnlyList<string>> { ["alpha"] = ["0 gc [u8]"] });
        Assert.Contains("_3 = typeid gc [u8];", prepared.Merged!.Functions[init].Blocks[0].Statements.Select(s => IrPrinter.Format(s, prepared.Merged)));
    }

    [Fact]
    public void Types_without_a_portable_name_and_names_of_no_type_are_refused()
    {
        var module = new IrModule([new StructDef("geom::Point", I32, I32), new StructDef("Box", IrType.Param(0)) { Generics = [new GenericParam("T")] }], []);
        Assert.Equal("`fn(i32) -> ()` has no portable name", Assert.Throws<NotSupportedException>(() => TypeNames.Format(new FunctionType([I32], Unit), module)).Message);
        Assert.Equal("`[u8; 16]` has no portable name", Assert.Throws<NotSupportedException>(() => TypeNames.Format(new FixedArrayType(IrType.U8, 16), module)).Message);
        Assert.Equal("`T0` has no portable name", Assert.Throws<NotSupportedException>(() => TypeNames.Format(IrType.Param(0), module)).Message);

        foreach (string text in new[]
        {
            "", "geom::Missing", "gc geom::Missing", "&mut", "[i32", "[geom::Missing]", "i32 ", "i32>", "Box<i32", "Box<geom::Missing>", "Box<i32,>", "Box<i32, >",
            "?", "box ", "*mut ", "*", "&", "i32, i32", "I32", "gc  geom::Point", "[[i32]",
        })
            Assert.Null(TypeNames.Parse(text, module));
        // Arguments with or without the space after the comma; a struct named twice is the first.
        Assert.Equal(IrType.Struct(1, I32), TypeNames.Parse("Box<i32>", module));
        Assert.Equal(IrType.Struct(1, IrType.Struct(1, I32)), TypeNames.Parse("Box<Box<i32>>", module));
        var twice = module with { Structs = [.. module.Structs, new StructDef("geom::Point")] };
        Assert.Equal(IrType.Struct(0), TypeNames.Parse("geom::Point", twice));
    }
}
