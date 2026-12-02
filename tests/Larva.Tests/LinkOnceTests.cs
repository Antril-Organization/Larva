using Larva.IR;
using Larva.IR.Linking;
using Larva.Runtime.Vm;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// Link-once functions and structs (what every module that needs them carries its own copy of): the linker keeps one,
/// checks the copies agree, and gives a module of another kind of memory its own; and an entry two modules define.
/// </summary>
public sealed class LinkOnceTests
{
    private static readonly IrType I32 = IrType.I32, I64 = IrType.I64;

    private static LarvaObject Object(IrModule module, GcConfig? gc = null)
    {
        var compiled = Compiler.CompileObject(module, new CompilationOptions { Gc = gc ?? GcConfig.Default });
        Assert.True(compiled.Success, string.Join("\n", compiled.TypeErrors.Select(e => e.ToString()).Concat(compiled.Diagnostics.Select(d => d.ToString()))));
        return compiled.Object!;
    }

    /// <summary>link-once fn twice(x: T) -> T { x + x }</summary>
    private static IrFunction Twice(IrType type)
    {
        var f = new FunctionBuilder("twice", type) { Linkage = Linkage.LinkOnce };
        int x = f.Argument(type, "x");
        f.Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(x), Copy(x))).Return();
        return f.Build();
    }

    /// <summary>link-once fn boxed(x: i32) -> i32 { *(box x) }: it allocates, so its code depends on how memory is managed.</summary>
    private static IrFunction Boxed()
    {
        var f = new FunctionBuilder("boxed", I32) { Linkage = Linkage.LinkOnce };
        int x = f.Argument(I32, "x"), b = f.Local(IrType.Box(I32), "b");
        f.Assign(b, Rvalue.Box(Copy(x))).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(b).Deref())).Return();
        return f.Build();
    }

    /// <summary>Module <c>lib</c>: its copy of the link-once functions, and <c>export fn eight() -> i32 { twice(4) }</c> (boxed(8) with <paramref name="boxes"/>).</summary>
    private static IrModule Lib(IrFunction twice, bool boxes = false, StructDef[]? structs = null)
    {
        var eight = new FunctionBuilder("eight", I32) { Linkage = Linkage.Export };
        int done = eight.NewBlock();
        if (boxes)
            eight.Call(1, [Int(8)], FunctionBuilder.ReturnPlace, done);
        else if (twice.ReturnType == I32)
            eight.Call(0, [Int(4)], FunctionBuilder.ReturnPlace, done);
        else
            eight.Assign(FunctionBuilder.ReturnPlace, Int(8)).Goto(done);
        eight.At(done).Return();
        return new IrModule(structs ?? [], [twice, Boxed(), eight.Build()]) { Name = "lib" };
    }

    /// <summary>Module <c>app</c>: its own copies, and <c>export fn main() -> i32 { twice(5) + boxed(1) + lib::eight() }</c>.</summary>
    private static IrModule App(StructDef[]? structs = null)
    {
        var main = new FunctionBuilder("main", I32) { Linkage = Linkage.Export };
        int a = main.Local(I32, "a"), b = main.Local(I32, "b"), c = main.Local(I32, "c"), sum = main.Local(I32, "sum");
        int first = main.NewBlock(), second = main.NewBlock(), third = main.NewBlock();
        main.Call(0, [Int(5)], a, first);
        main.At(first).Call(1, [Int(1)], b, second);
        main.At(second).Call(3, [], c, third);
        main.At(third).Assign(sum, Rvalue.Binary(BinaryOp.Add, Copy(a), Copy(b))).Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(sum), Copy(c))).Return();
        var eight = new FunctionBuilder("eight", I32).ImportFrom("lib::eight");
        return new IrModule(structs ?? [], [Twice(I32), Boxed(), main.Build(), eight.Build()]) { Name = "app" };
    }

    [Fact]
    public void One_copy_of_a_link_once_function_is_kept_for_every_module_that_carries_it()
    {
        var linked = Linker.Link([Object(App()), Object(Lib(Twice(I32)))]);
        Assert.True(linked.Success, string.Join("\n", linked.Errors));
        // Kept under a name no module owns; both modules' calls go to it.
        var names = linked.Merged!.Functions.Select(f => f.Name).ToArray();
        Assert.Equal(["*::twice", "*::boxed", "app::main", "lib::eight"], names);
        int twice = Array.IndexOf(names, "*::twice");
        Assert.Equal(twice, Assert.IsType<CallTerminator>(linked.Merged.Functions[2].Blocks[0].Terminator).Function);
        Assert.Equal(twice, Assert.IsType<CallTerminator>(linked.Merged.Functions[3].Blocks[0].Terminator).Function);
        Assert.Equal("app::main", linked.Entry);
        Assert.Equal(10 + 1 + 8L, new Interpreter(linked.Il!).Run("app::main"));

        // Whichever module comes first gives the copy that is kept.
        var reversed = Linker.Link([Object(Lib(Twice(I32))), Object(App())]);
        Assert.True(reversed.Success, string.Join("\n", reversed.Errors));
        Assert.Equal(["*::twice", "*::boxed", "lib::eight", "app::main"], reversed.Merged!.Functions.Select(f => f.Name));
        Assert.Equal(19L, new Interpreter(reversed.Il!).Run("app::main"));
    }

    [Fact]
    public void Copies_of_a_link_once_function_must_have_the_same_signature()
    {
        var linked = Linker.Link([Object(App()), Object(Lib(Twice(I64)))]);
        Assert.False(linked.Success);
        var error = Assert.Single(linked.Errors);
        Assert.Equal(("lib: fn twice", "link-once `twice` differs between modules: `fn<; regions 0>(i64) -> i64` and `fn<; regions 0>(i32) -> i32`"), (error.Symbol, error.Message));
        Assert.Equal("link error: link-once `twice` differs between modules: `fn<; regions 0>(i64) -> i64` and `fn<; regions 0>(i32) -> i32`\n   --> lib: fn twice", error.ToString());
    }

    [Fact]
    public void Copies_of_a_link_once_struct_must_have_the_same_fields()
    {
        StructDef Tag(IrType field) => new("Tag", field) { Linkage = Linkage.LinkOnce };
        var same = Linker.Link([Object(App([Tag(I32)])), Object(Lib(Twice(I32), structs: [Tag(I32)]))], new LinkOptions { LowerToIl = false });
        Assert.True(same.Success, string.Join("\n", same.Errors));
        Assert.Equal(["*::Tag"], same.Merged!.Structs.Select(s => s.Name));

        var different = Linker.Link([Object(App([Tag(I32)])), Object(Lib(Twice(I32), structs: [Tag(I64)]))], new LinkOptions { LowerToIl = false });
        Assert.False(different.Success);
        var error = Assert.Single(different.Errors);
        Assert.Equal(("lib: struct Tag", "link-once struct `Tag` differs between modules"), (error.Symbol, error.Message));
    }

    [Fact]
    public void A_module_of_another_kind_of_memory_keeps_its_own_copy_of_what_allocates()
    {
        // lib is checked for manual memory, the program for a collector: `twice` holds no handle and allocates nothing
        // (one copy for both); `boxed` allocates, and manual code is not the collector's code.
        var options = new LinkOptions { MixedDomains = true, LowerToIl = false };
        var mixed = Linker.Link([Object(App()), Object(Lib(Twice(I32), boxes: true), GcConfig.Manual)], options);
        Assert.True(mixed.Success, string.Join("\n", mixed.Errors));
        var merged = mixed.Merged!;
        Assert.Equal([GcMode.Default, GcMode.Manual], merged.Domains.Select(d => d.Mode));
        Assert.Equal(["*::twice", "*::boxed", "app::main", "*@1::boxed", "lib::eight"], merged.Functions.Select(f => f.Name));
        Assert.Equal([0, 0, 0, 1, 1], merged.Functions.Select(f => f.Domain));
        // lib's `eight` calls its own domain's `boxed`; the program's `main` the program's.
        Assert.Equal(3, Assert.IsType<CallTerminator>(merged.Functions[4].Blocks[0].Terminator).Function);
        Assert.Equal(1, Assert.IsType<CallTerminator>(merged.Functions[2].Blocks[1].Terminator).Function);

        // Two collected modes share every copy: their objects have the same shape.
        var collected = Linker.Link([Object(App()), Object(Lib(Twice(I32), boxes: true), GcConfig.RefCount)], options);
        Assert.True(collected.Success, string.Join("\n", collected.Errors));
        Assert.Equal(["*::twice", "*::boxed", "app::main", "lib::eight"], collected.Merged!.Functions.Select(f => f.Name));
    }

    [Fact]
    public void An_entry_named_without_its_module_must_be_in_one_module_only()
    {
        // Both modules export a `start`.
        IrModule Module(string name)
        {
            var start = new FunctionBuilder("start", I32) { Linkage = Linkage.Export };
            start.Assign(FunctionBuilder.ReturnPlace, Int(name.Length)).Return();
            return new IrModule([], [start.Build()]) { Name = name };
        }
        var ambiguous = Linker.Link([Object(Module("one")), Object(Module("three"))], new LinkOptions { Entry = "start" });
        Assert.False(ambiguous.Success);
        var error = Assert.Single(ambiguous.Errors);
        Assert.Equal(("start", "entry `start` is ambiguous: one::start, three::start"), (error.Symbol, error.Message));

        // Named with its module, it is that one.
        var named = Linker.Link([Object(Module("one")), Object(Module("three"))], new LinkOptions { Entry = "three::start" });
        Assert.True(named.Success, string.Join("\n", named.Errors));
        Assert.Equal("three::start", named.Entry);
        Assert.Equal(5L, new Interpreter(named.Il!).Run("three::start"));
        var missing = Linker.Link([Object(Module("one"))], new LinkOptions { Entry = "nowhere" });
        Assert.Equal(("nowhere", "no entry function `nowhere` (build a library to link without one)"), (Assert.Single(missing.Errors).Symbol, missing.Errors[0].Message));
    }
}
