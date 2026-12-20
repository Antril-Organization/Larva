using System.Diagnostics;
using Larva.Driver;
using Larva.IR;
using Larva.IR.Linking;
using Larva.Native;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// Library modules built as DLLs and a program that loads them instead of containing their code (when MSVC is
/// installed): calls across images, a library's globals through its accessors, and the ids the program gives it.
/// </summary>
public sealed class NativeLibraryTests
{
    private static readonly IrType I32 = IrType.I32;

    private static (int Exit, string Output, string Errors) Execute(string exe)
    {
        var start = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(60_000))
        {
            process.Kill(entireProcessTree: true);
            return (-1, "", "timed out");
        }
        return (process.ExitCode, output.Result, errors.Result);
    }

    private static void RequireToolchain()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "builds DLLs and an executable with MSVC");
        Assert.SkipWhen(Toolchain.Find() is null, Toolchain.Missing);
    }

    [Theory]
    [InlineData(Backend.X64)]
    [InlineData(Backend.Llvm)]
    public void A_program_calls_a_library_dll_and_reaches_its_globals(Backend backend)
    {
        RequireToolchain();
        string folder = TestEnvironment.TempFolder("dll");
        var (counter, app) = NativeImagesTests.CounterProgram();
        var options = new ExecutableOptions { Backend = backend };

        var (objects, message) = NativeLibraryBuilder.BuildLibraries([LinkerPrograms.Object(counter)], [], folder, options);
        Assert.True(objects is not null, message);
        string dll = Path.Combine(folder, "counter.dll");
        Assert.True(File.Exists(dll));
        Assert.True(File.Exists(Path.Combine(folder, Toolchain.RuntimeDll)));
        Assert.Equal($"counter.dll {new FileInfo(dll).Length} bytes", message);
        var library = Assert.Single(objects);
        Assert.Equal("counter", library.Module.Name);
        Assert.Empty(library.NativeIds!); // built natively, and its code asks for no ids

        // The object that goes with the DLL keeps what the program needs to load it.
        string lvo = Path.Combine(folder, "counter.lvo");
        ObjectFile.Save(library, lvo);
        library = ObjectFile.Load(lvo);
        Assert.NotNull(library.NativeIds);

        var linked = Linker.Link([library, LinkerPrograms.Object(app)]);
        Assert.True(linked.Success, string.Join(" | ", linked.Errors));
        string programs = Path.Combine(folder, "bin");
        Directory.CreateDirectory(programs);
        string exe = Path.Combine(programs, "app.exe");
        var (ok, text) = NativeLibraryBuilder.BuildProgram(linked, [new NativeLibrary(library, dll)], exe, options);
        Assert.True(ok, text);
        Assert.StartsWith($"{exe} ({(backend == Backend.X64 ? "x64 back end" : "llvm back end, O2")}, entry ", text);
        Assert.EndsWith($"loads {Toolchain.RuntimeDll}, counter.dll)", text);
        // What it loads was copied next to it.
        Assert.True(File.Exists(Path.Combine(programs, "counter.dll")));
        Assert.True(File.Exists(Path.Combine(programs, Toolchain.RuntimeDll)));

        // main: runs = 1; bump(2); count = count + 10; twice(count) + runs, with count starting at 5 in the DLL.
        var (exit, output, errors) = Execute(exe);
        Assert.True(exit == 0 && output.Trim() == "35", $"exit {exit}: {output.Trim()} {errors.Trim()}");

        // The library's code is not in the program: without the DLL it does not start.
        File.Delete(Path.Combine(programs, "counter.dll"));
        Assert.NotEqual(0, Execute(exe).Exit);
        Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public void A_program_needs_the_dll_of_every_library_it_loads()
    {
        RequireToolchain();
        string folder = TestEnvironment.TempFolder("dll");
        var (counter, app) = NativeImagesTests.CounterProgram();
        var library = LinkerPrograms.Object(counter);
        var linked = Linker.Link([library, LinkerPrograms.Object(app)]);
        string dll = Path.Combine(folder, "counter.dll"), exe = Path.Combine(folder, "app.exe");
        // An object that was not built natively (no id manifest), then one whose DLL is not there.
        var (ok, message) = NativeLibraryBuilder.BuildProgram(linked, [new NativeLibrary(library, dll)], exe);
        Assert.Equal((false, "counter: no DLL built from this .lvo (build the library for a native back end)"), (ok, message));
        (ok, message) = NativeLibraryBuilder.BuildProgram(linked, [new NativeLibrary(library with { NativeIds = [] }, dll)], exe);
        Assert.Equal((false, "counter: no DLL built from this .lvo (build the library for a native back end)"), (ok, message));

        // A library built with a type the program does not have.
        File.WriteAllBytes(dll, []);
        (ok, message) = NativeLibraryBuilder.BuildProgram(linked, [new NativeLibrary(library with { NativeIds = ["0 gc counter::Gone"] }, dll)], exe);
        Assert.Equal((false, "counter: the program has no type `gc counter::Gone` the library was built with: rebuild it"), (ok, message));
        Assert.False(File.Exists(exe));

        // Libraries that do not link are not built.
        var (objects, error) = NativeLibraryBuilder.BuildLibraries([LinkerPrograms.Object(app)], [], folder);
        Assert.Null(objects);
        Assert.Contains("link error", error);
        Assert.False(File.Exists(Path.Combine(folder, "app.dll")));
        Directory.Delete(folder, recursive: true);

        Assert.Equal("larva_print_i64", NativeLibraryBuilder.Symbol("larva_print_i64"));
        Assert.Equal(ExecutableBuilder.SymbolPrefix + "counter::bump", NativeLibraryBuilder.Symbol("counter::bump"));
    }

    /// <summary>
    /// <code>
    /// shapes: class Shape; class Circle : Shape
    ///         export fn kind() -> i32 { typeid gc Circle }  export fn first() -> i32 { classid Shape }  export fn last() -> i32 { classid.end Shape }
    /// app:    fn main() -> i32 { first() * 100 + last() * 10 + kind()
    ///                            + 1000 * ((first() - classid Shape) + (last() - classid.end Shape) + (kind() - typeid gc Circle)) }
    /// </code>
    /// The library cannot number types and classes (only the program sees them all): it reads the ids the program gives it.
    /// </summary>
    [Theory]
    [InlineData(Backend.X64)]
    [InlineData(Backend.Llvm)]
    public void A_library_dll_uses_the_type_and_class_ids_of_the_program_that_loads_it(Backend backend)
    {
        RequireToolchain();
        static IrFunction Id(string name, Rvalue value)
        {
            var f = new FunctionBuilder(name, IrType.I32) { Linkage = Linkage.Export };
            f.Assign(FunctionBuilder.ReturnPlace, value).Return();
            return f.Build();
        }
        static StructDef[] Classes(Linkage linkage) =>
        [
            new StructDef("Shape", IrType.I32) { Mutable = true, Linkage = linkage, Symbol = linkage == Linkage.Import ? "shapes::Shape" : null },
            new StructDef("Circle", IrType.I32, IrType.I32) { Mutable = true, Base = new StructType(0), Linkage = linkage, Symbol = linkage == Linkage.Import ? "shapes::Circle" : null },
        ];
        IrType circle = IrType.Gc(IrType.Struct(1));
        var shapes = new IrModule(Classes(Linkage.Export),
        [
            Id("kind", Rvalue.TypeId(circle)), Id("first", Rvalue.ClassId(IrType.Struct(0))), Id("last", Rvalue.ClassId(IrType.Struct(0), end: true)),
        ])
        { Name = "shapes" };

        var main = new FunctionBuilder("main", I32) { Linkage = Linkage.Export };
        int kind = main.Local(I32, "kind"), first = main.Local(I32, "first"), last = main.Local(I32, "last");
        int own = main.Local(I32, "own", mutable: true), difference = main.Local(I32, "difference", mutable: true), total = main.Local(I32, "total", mutable: true);
        int b1 = main.NewBlock(), b2 = main.NewBlock(), b3 = main.NewBlock();
        main.Call(0, [], kind, b1);
        main.At(b1).Call(1, [], first, b2);
        main.At(b2).Call(2, [], last, b3);
        main.At(b3)
            .Assign(total, Rvalue.Binary(BinaryOp.Mul, Copy(first), Int(100)))
            .Assign(own, Rvalue.Binary(BinaryOp.Mul, Copy(last), Int(10)))
            .Assign(total, Rvalue.Binary(BinaryOp.Add, Copy(total), Copy(own)))
            .Assign(total, Rvalue.Binary(BinaryOp.Add, Copy(total), Copy(kind)));
        foreach (var (theirs, mine) in new[] { (first, Rvalue.ClassId(IrType.Struct(0))), (last, Rvalue.ClassId(IrType.Struct(0), end: true)), (kind, Rvalue.TypeId(circle)) })
        {
            main.Assign(own, mine)
                .Assign(difference, Rvalue.Binary(BinaryOp.Sub, Copy(theirs), Copy(own)))
                .Assign(difference, Rvalue.Binary(BinaryOp.Mul, Copy(difference), Int(1000)))
                .Assign(total, Rvalue.Binary(BinaryOp.Add, Copy(total), Copy(difference)));
        }
        main.Assign(FunctionBuilder.ReturnPlace, Copy(total)).Return();
        var app = new IrModule(Classes(Linkage.Import),
        [
            new FunctionBuilder("kind", I32).ImportFrom("shapes::kind").Build(), new FunctionBuilder("first", I32).ImportFrom("shapes::first").Build(),
            new FunctionBuilder("last", I32).ImportFrom("shapes::last").Build(), main.Build(),
        ])
        { Name = "app" };

        // As one image (the interpreter): Shape is class 1 with the range [1, 3), gc Circle the id its name gives.
        var whole = Linker.Link([LinkerPrograms.Object(shapes), LinkerPrograms.Object(app)]);
        Assert.True(whole.Success, string.Join(" | ", whole.Errors));
        long expected = 130 + (long)new Larva.Runtime.Vm.Interpreter(whole.Il!).Run("shapes::kind")!;
        Assert.Equal(expected, new Larva.Runtime.Vm.Interpreter(whole.Il!).Run("app::main"));

        string folder = TestEnvironment.TempFolder("dll");
        var options = new ExecutableOptions { Backend = backend };
        var (objects, message) = NativeLibraryBuilder.BuildLibraries([LinkerPrograms.Object(shapes)], [], folder, options);
        Assert.True(objects is not null, message);
        var library = Assert.Single(objects);
        Assert.Equal(["0 gc shapes::Circle", "1 shapes::Shape", "2 shapes::Shape"], library.NativeIds);

        var linked = Linker.Link([library, LinkerPrograms.Object(app)]);
        Assert.True(linked.Success, string.Join(" | ", linked.Errors));
        string exe = Path.Combine(folder, "app.exe");
        var (ok, text) = NativeLibraryBuilder.BuildProgram(linked, [new NativeLibrary(library, Path.Combine(folder, "shapes.dll"))], exe, options);
        Assert.True(ok, text);
        var (exit, output, errors) = Execute(exe);
        Assert.True(exit == 0 && output.Trim() == $"{expected}", $"exit {exit}: {output.Trim()} {errors.Trim()}");
        Directory.Delete(folder, recursive: true);
    }
}
