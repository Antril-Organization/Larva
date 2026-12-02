using System.Diagnostics;
using Larva.IR;
using Larva.IR.Linking;
using Larva.Wasm;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// The WebAssembly back end at its edges: the module writer on its own (types, imports, globals, data, LEB128), what
/// <see cref="WasmBackend"/> answers for programs it cannot compile, the files a program is written as, the runtime's
/// intrinsics as the imports declare them, and whole programs (generics, the command line, an entry's result).
/// </summary>
public sealed class WasmFormatTests : WasmVmTest
{
    private static readonly IrType Unit = IrType.Unit, Bool = IrType.Bool, I32 = IrType.I32, I64 = IrType.I64, U8 = IrType.U8, U16 = IrType.U16, U64 = IrType.U64, F64 = IrType.F64;

    // ── The writer ─────────────────────────────────────────────────

    /// <summary>LEB128: unsigned in 7-bit groups, signed until the rest is the sign's extension; names are length-prefixed UTF-8.</summary>
    [Fact]
    public void Bytes_encode_leb128_and_names()
    {
        static byte[] U(uint value) { var b = new Bytes(); b.U32(value); return b.ToArray(); }
        static byte[] S(long value) { var b = new Bytes(); b.S64(value); return b.ToArray(); }
        Assert.Equal([0x00], U(0));
        Assert.Equal([0x7F], U(127));
        Assert.Equal([0x80, 0x01], U(128));
        Assert.Equal([0xE5, 0x8E, 0x26], U(624485));
        Assert.Equal([0xFF, 0xFF, 0xFF, 0xFF, 0x0F], U(uint.MaxValue));
        Assert.Equal([0x00], S(0));
        Assert.Equal([0x3F], S(63));
        Assert.Equal([0xC0, 0x00], S(64));
        Assert.Equal([0x7F], S(-1));
        Assert.Equal([0x40], S(-64));
        Assert.Equal([0xBF, 0x7F], S(-65));
        Assert.Equal([0xC0, 0xBB, 0x78], S(-123456));
        Assert.Equal(10, S(long.MinValue).Length);
        Assert.Equal(10, S(long.MaxValue).Length);

        var bytes = new Bytes();
        bytes.Name("añ€");
        bytes.Byte(0xAA);
        bytes.Raw([1, 2, 3]);
        var other = new Bytes();
        other.Raw(bytes);
        other.Raw(bytes, 7, 3);
        Assert.Equal(11, bytes.Length);
        Assert.Equal([6, (byte)'a', 0xC3, 0xB1, 0xE2, 0x82, 0xAC, 0xAA, 1, 2, 3], bytes.ToArray());
        Assert.Equal([6, (byte)'a', 0xC3, 0xB1, 0xE2, 0x82, 0xAC, 0xAA, 1, 2, 3, 0xAA, 1, 2], other.ToArray());
        other.Clear();
        Assert.Equal(0, other.Length);
    }

    /// <summary>
    /// A module built by hand: equal function types share an index, imports come first in the function index space
    /// (whenever they are added), globals of both integer types, exports, the table and data segments; Node validates it.
    /// </summary>
    [Fact]
    public void A_module_written_by_hand_is_valid()
    {
        var module = new WasmModule { MemoryPages = 3 };
        var unary = new FuncType([ValType.I32], [ValType.I64]);
        Assert.Equal(new FuncType([ValType.I32], [ValType.I64]), unary);
        Assert.Equal(new FuncType([ValType.I32], [ValType.I64]).GetHashCode(), unary.GetHashCode());
        Assert.NotEqual(new FuncType([ValType.I32], [ValType.F64]), unary);
        Assert.False(unary.Equals(null));
        int type = module.Type(unary);
        Assert.Equal(type, module.Type(new FuncType([ValType.I32], [ValType.I64])));
        Assert.NotEqual(type, module.Type(new FuncType([ValType.F32, ValType.F64], [])));
        int first = module.Import("env", "first", unary);
        int second = module.Import("env", "second", new FuncType([], []));
        Assert.Equal(2, module.ImportCount);
        Assert.Equal((0, 1), (module.Resolve(first), module.Resolve(second)));
        Assert.Equal(2, module.Resolve(0)); // the first defined function comes after the imports
        int small = module.Global(ValType.I32, true, -5);
        int large = module.Global(ValType.I64, false, long.MinValue);
        module.ExportGlobal("small", small);
        module.ExportGlobal("large", large);
        module.ExportFunction("first", first);
        module.Table.Add(second);
        module.Data(16, [1, 2, 3, 4]);
        module.Data(70000, [9]);
        var bytes = module.ToArray();
        Assert.Equal([0x00, 0x61, 0x73, 0x6D, 0x01, 0x00, 0x00, 0x00], bytes[..8]);
        string text = System.Text.Encoding.Latin1.GetString(bytes);
        Assert.Contains("env", text);
        Assert.Contains("second", text);
        Assert.Contains("memory", text);
        Assert.Contains("large", text);

        // What Node makes of it: the exports and their values.
        string folder = TestEnvironment.TempFolder("wasm");
        string path = Path.Combine(folder, "hand.wasm");
        File.WriteAllBytes(path, bytes);
        var (exit, output, errors) = RunNode("""
            const m = new WebAssembly.Module(require('fs').readFileSync(process.argv[1]));
            const i = new WebAssembly.Instance(m, { env: { first: x => 0n, second: () => {} } });
            const e = i.exports;
            console.log([e.small.value, e.large.value, e.memory.buffer.byteLength / 65536, e.table.length, typeof e.first, new Uint8Array(e.memory.buffer)[18], new Uint8Array(e.memory.buffer)[70000],
                e.table.get(1) !== null, WebAssembly.Module.imports(m).map(x => x.name).join('+')].join(' '));
            """, path);
        Assert.True(exit == 0, errors);
        Assert.Equal("-5 -9223372036854775808 3 2 function 3 9 true first+second", output.Trim());

        // Without imports, data or table entries the sections are left out, and the module is still valid.
        var empty = new WasmModule();
        File.WriteAllBytes(path, empty.ToArray());
        (exit, output, errors) = RunNode("const m = new WebAssembly.Module(require('fs').readFileSync(process.argv[1])); console.log(WebAssembly.Module.exports(m).map(x => x.name).join('+'));", path);
        Assert.True(exit == 0, errors);
        Assert.Equal("memory+table", output.Trim());
    }

    // ── What the back end answers ──────────────────────────────────

    /// <summary>A module compiled on its own (no link): valid for Node, with its bounds checks counted.</summary>
    [Fact]
    public void A_module_compiles_without_linking()
    {
        Assert.Same(WasmOptions.Default, WasmOptions.Default);
        Assert.True(WasmOptions.Default.BoundsCheckElimination);
        var result = WasmBackend.Compile(BasicProgram.Module());
        Assert.True(result.Success, result.ToString());
        Assert.Equal("ok", result.ToString());
        Assert.Equal("uniform", result.Program!.Abi);
        Assert.Equal(GcConfig.Default, result.Program.Gc);
        Assert.True(Valid(result.Program.Module));

        // The generic program: every generic function is specialized, the generic originals are left out.
        var generic = WasmBackend.Compile(GenericsPrograms.ProgramModule(), new WasmOptions { BoundsCheckElimination = false });
        Assert.True(generic.Success, generic.ToString());
        Assert.True(Valid(generic.Program!.Module));

        // The array programs: checks counted, and some proved unnecessary unless elimination is off.
        var arrays = WasmBackend.Compile(RuntimeFeaturePrograms.ArrayModule());
        var kept = WasmBackend.Compile(RuntimeFeaturePrograms.ArrayModule(), new WasmOptions { BoundsCheckElimination = false });
        Assert.True(arrays.Success && kept.Success, arrays + " " + kept);
        Assert.Equal(0, kept.Program!.BoundsChecksEliminated);
        Assert.True(arrays.Program!.BoundsChecksEliminated > 0, "squares' loops are in bounds");
        Assert.Equal(kept.Program.BoundsChecks, arrays.Program.BoundsChecks + arrays.Program.BoundsChecksEliminated);
        Assert.True(Valid(arrays.Program.Module) && Valid(kept.Program.Module));
    }

    /// <summary>What cannot be compiled is answered with an error, never an exception: imports, type errors, a failed link, an entry no host can call.</summary>
    [Fact]
    public void Programs_that_cannot_be_compiled_are_refused()
    {
        var imported = new FunctionBuilder("elsewhere", I32);
        imported.Argument(I32, "n");
        imported.ImportFrom("lib::elsewhere");
        var result = WasmBackend.Compile(new IrModule([], [imported.Build()]));
        Assert.False(result.Success);
        Assert.Equal("the module has imports: link it first", result.Error);
        Assert.Contains("link it first", result.ToString());

        var wrong = new FunctionBuilder("wrong", I32);
        wrong.Assign(FunctionBuilder.ReturnPlace, Rvalue.Zero(F64)).Return(); // `zeroed f64` into an i32
        result = WasmBackend.Compile(new IrModule([], [wrong.Build()]));
        Assert.False(result.Success);
        Assert.Null(result.Error);
        Assert.NotEmpty(result.TypeErrors);
        Assert.Contains("wrong", result.ToString());

        var declared = new IrFunction("declared", 0, [new LocalDecl(Unit, "return", Mutable: true)], []);
        result = WasmBackend.Compile(new IrModule([], [declared]));
        Assert.False(result.Success);
        Assert.Contains("a function without a body", result.ToString()); // the verifier refuses it before the code generator would

        var failed = Link(BasicProgram.Module(), "missing");
        if (!failed.Success)
        {
            result = WasmBackend.Compile(failed);
            Assert.False(result.Success);
            Assert.Equal("the link failed", result.Error);
        }
        else
        {
            result = WasmBackend.Compile(failed);
            Assert.False(result.Success);
            Assert.Contains("missing", result.Error);
        }

        // An entry a host cannot call: a struct argument, or a struct result.
        var point = IrType.Struct(BasicProgram.PointStruct);
        var takes = new FunctionBuilder("main", I32);
        takes.Argument(point, "p");
        takes.Assign(FunctionBuilder.ReturnPlace, Int(0)).Return();
        result = WasmBackend.Compile(Link(new IrModule(BasicProgram.Module().Structs, [takes.Build()]) { Name = "takes" }, "main"));
        Assert.False(result.Success);
        Assert.Contains("executables pass integers, bools or floats", result.Error);
        var gives = new FunctionBuilder("main", point);
        gives.Assign(FunctionBuilder.ReturnPlace, Rvalue.Zero(point)).Return();
        result = WasmBackend.Compile(Link(new IrModule(BasicProgram.Module().Structs, [gives.Build()]) { Name = "gives" }, "main"));
        Assert.False(result.Success);
        Assert.Contains("executables print integers, bools, floats or nothing", result.Error);
    }

    /// <summary>
    /// A program is written as NAME.wasm, NAME.js (the runtime without comments, told its module, GC mode and ABI) and
    /// NAME.html (a page that imports the script).
    /// </summary>
    [Fact]
    public void A_program_is_written_with_its_runtime_and_page()
    {
        var f = new FunctionBuilder("main", Unit);
        f.Return();
        var program = WasmTests.Compile(new IrModule([], [f.Build()]) { Name = "written" }, GcConfig.RefCount);
        string folder = Path.Combine(TestEnvironment.TempFolder("wasm"), "deeper");
        var files = program.Write(Path.Combine(folder, "app.wasm"));
        Assert.Equal(["app.wasm", "app.js", "app.html"], files.Select(Path.GetFileName));
        Assert.All(files, file => Assert.True(File.Exists(file), file));
        Assert.Equal(program.Module, File.ReadAllBytes(files[0]));
        string js = File.ReadAllText(files[1]);
        Assert.Contains("app.wasm", js);
        Assert.Contains("refcount", js);
        Assert.Contains("uniform", js);
        Assert.DoesNotContain("__LARVA_", js);
        Assert.DoesNotContain(js.Split('\n'), line => line.StartsWith("//") || line.StartsWith(' ') || line.Length == 0 && line != js.Split('\n')[^1]);
        string html = File.ReadAllText(files[2]);
        Assert.Contains("<title>app</title>", html);
        Assert.Contains("import { run } from \"./app.js\";", html);
        Assert.Equal(html, WasmBackend.Page("app"));
        string c64 = WasmBackend.Glue("other.wasm", GcConfig.Arena, "c64");
        Assert.Contains("other.wasm", c64);
        Assert.Contains("arena", c64);
        Assert.Contains("c64", c64);
    }

    // ── Programs ───────────────────────────────────────────────────

    /// <summary>The generic program (max, add, first, clamp over Pair and Point), specialized: main() = 8, the process's exit code.</summary>
    [Fact]
    public void A_generic_program_is_specialized_and_its_result_is_the_exit_code()
    {
        var module = GenericsPrograms.ProgramModule() with { Name = "generic" };
        var (exit, output, errors) = WasmTests.Node(module);
        Check("main() = 8 is printed, as the VM gives it", exit == 0 && output.Trim() == "8" && System.Convert.ToInt64(VmResult(module)) == 8, $"exit {exit}, {output} {errors}");
        var basic = BasicProgram.Module() with { Name = "basic" };
        (exit, output, errors) = WasmTests.Node(basic);
        Check("the first program: main() = 5", exit == 0 && output.Trim() == "5" && System.Convert.ToInt64(VmResult(basic)) == 5, $"exit {exit}, {output} {errors}");
        (exit, output, errors) = WasmTests.Node(basic, null, "1");
        Check("an argument main does not take: usage, exit code 2", exit == 2 && errors.Contains("usage: program (0 integer arguments)"), $"exit {exit}, {output} {errors}");

        // A program's entry ([Larva.Program]): its integer result is the exit code, and nothing is printed.
        var f = new FunctionBuilder("main", I32);
        f.Assign(FunctionBuilder.ReturnPlace, Int(3)).Return();
        (exit, output, errors) = WasmTests.Node(new IrModule([], [Program(f)]) { Name = "program" }, null, "any", "words");
        Check("a program's result is its exit code", exit == 3 && output.Length == 0, $"exit {exit}, {output} {errors}");
    }

    private static IrFunction Program(FunctionBuilder main) => main.Build() with { Attributes = [new IrAttribute(Intrinsics.ProgramAttribute, [])] };

    /// <summary>
    /// Intrinsics as the imports declare them: a bool argument is its low byte, an address an i32, a result nobody wants
    /// is dropped; texts (UTF-16 and UTF-8 static data), the printers, handles for other languages, and math.
    /// </summary>
    [Fact]
    public void Intrinsics_print_and_compute_like_the_vm()
    {
        var f = new FunctionBuilder("main", Unit) { Unsafe = true };
        int unit = f.Local(Unit, "unit"), flag = f.Local(Bool, "flag", mutable: true), u = f.Local(U64, "u", mutable: true), d = f.Local(F64, "d", mutable: true), n = f.Local(I64, "n", mutable: true);
        int text = f.Local(IrType.Ref(new ArrayType(U16)), "text"), utf8 = f.Local(IrType.Ref(new ArrayType(U8)), "utf8");
        void Line() => f.Assign(unit, new IntrinsicRvalue("print.line", []));
        foreach (bool value in new[] { true, false })
        {
            f.Assign(flag, Bool(value)).Assign(unit, new IntrinsicRvalue("print.bool", [Copy(flag)]));
            Line();
        }
        f.Assign(flag, Rvalue.Binary(BinaryOp.Lt, Int(1), Int(2))).Assign(unit, new IntrinsicRvalue("print.bool", [Copy(flag)]));
        Line();
        f.Assign(u, Int(ulong.MaxValue, U64)).Assign(unit, new IntrinsicRvalue("print.u64", [Copy(u)]));
        Line();
        foreach (double value in new[] { 0.0, -0.0, 1.0, -2.5, 0.1, 1e21, 1e-7, 123456789.125, 1.0 / 3, double.PositiveInfinity, double.NegativeInfinity, double.NaN, 5e-324, double.MaxValue })
        {
            f.Assign(d, Float(value)).Assign(unit, new IntrinsicRvalue("print.f64", [Copy(d)]));
            Line();
        }
        f.Assign(text, Rvalue.Static(0)).Assign(unit, new IntrinsicRvalue("print.str", [Copy(text)]));
        Line();
        f.Assign(utf8, Rvalue.Static(1)).Assign(unit, new IntrinsicRvalue("print.utf8", [Copy(utf8)]));
        Line();
        // Exact results only: the host's functions may differ in the last bit elsewhere.
        foreach (var (name, argument) in new[] { ("sqrt", 2.25), ("floor", -2.5), ("ceil", -2.5), ("exp", 0.0), ("log", 1.0), ("sin", 0.0), ("cos", 0.0), ("tan", 0.0), ("asin", 0.0), ("acos", 1.0), ("atan", 0.0), ("sqrt", -1.0) })
        {
            f.Assign(d, Float(argument)).Assign(d, new IntrinsicRvalue("math." + name, [Copy(d)]));
            ShowFloat(f, Copy(d), F64);
        }
        f.Assign(d, new IntrinsicRvalue("math.pow", [Float(2), Float(10)]));
        Show(f, Copy(d), F64);
        f.Assign(d, new IntrinsicRvalue("math.atan2", [Float(0), Float(1)]));
        Show(f, Copy(d), F64);
        f.Assign(n, new IntrinsicRvalue("f64.bits", [Float(-0.0)]));
        Show(f, Copy(n), I64);
        // Handles: one is live while it is held.
        var bytes = IrType.PtrMut(U8);
        int g = f.Local(IrType.Gc(I64), "g"), address = f.Local(bytes, "address"), back = f.Local(bytes, "back"), handle = f.Local(U64, "handle");
        f.Assign(g, Rvalue.Gc(Int(9, I64))).Assign(address, Rvalue.Cast(Copy(g), bytes))
         .Assign(n, new IntrinsicRvalue("handle.count", []));
        Show(f, Copy(n), I64);
        f.Assign(handle, new IntrinsicRvalue("handle.new", [Copy(address)])).Assign(n, new IntrinsicRvalue("handle.count", []));
        Show(f, Copy(n), I64);
        f.Assign(back, new IntrinsicRvalue("handle.get", [Copy(handle)])).Assign(flag, Rvalue.Binary(BinaryOp.Eq, Copy(back), Copy(address)));
        Show(f, Copy(flag), Bool);
        f.Assign(unit, new IntrinsicRvalue("handle.free", [Copy(handle)])).Assign(n, new IntrinsicRvalue("handle.count", []));
        Show(f, Copy(n), I64);
        f.Return();
        var module = new IrModule([], [f.Build()])
        {
            Name = "intrinsics",
            Data = [new StaticData(U16, [.. "Larva ñ €".Select(c => (System.Numerics.BigInteger)c)]), new StaticData(U8, [.. System.Text.Encoding.UTF8.GetBytes("utf-8: ñ €").Select(b => (System.Numerics.BigInteger)b)])],
        };
        var lines = Same("intrinsics", module);
        Check("the bools, the largest u64 and the texts", lines.Take(4).SequenceEqual(["true", "false", "true", ulong.MaxValue.ToString()]) && lines.Contains("Larva ñ €") && lines.Contains("utf-8: ñ €"), string.Join(" ", lines));
        Check("the handle is counted while held (0 1 same 0)", lines[^4..].SequenceEqual(["0", "1", "1", "0"]), string.Join(" ", lines[^4..]));
    }

    /// <summary>The command line: its count, each argument's length in UTF-16 units, and its units (0 outside).</summary>
    [Fact]
    public void The_command_line_is_read_a_unit_at_a_time()
    {
        string[] arguments = ["x", "yz€", "two words"];
        var f = new FunctionBuilder("main", Unit);
        int n = f.Local(I64, "n", mutable: true);
        f.Assign(n, new IntrinsicRvalue("args.count", []));
        Show(f, Copy(n), I64);
        for (int i = -1; i <= arguments.Length; i++)
        {
            f.Assign(n, new IntrinsicRvalue("args.length", [Int(i, I64)]));
            Show(f, Copy(n), I64);
            for (int j = -1; j < 4; j++)
            {
                f.Assign(n, new IntrinsicRvalue("args.unit", [Int(i, I64), Int(j, I64)]));
                Show(f, Copy(n), I64);
            }
        }
        f.Return();
        var lines = Same("arguments", new IrModule([], [Program(f)]) { Name = "arguments" }, null, arguments);
        Check("3 arguments; the second is y z €", lines[0] == "3" && lines.Contains(((int)'€').ToString()) && lines.Length == 1 + 5 * 6, string.Join(" ", lines));
    }

    /// <summary>An object with its array in place (the fields, then the length and the elements in one allocation).</summary>
    [Fact]
    public void An_object_ends_with_its_array_in_place()
    {
        var text = new StructType(0);
        foreach (var kind in new[] { AllocKind.Gc, AllocKind.Box })
        {
            var f = new FunctionBuilder("main", Unit) { Unsafe = true };
            int o = f.Local(kind == AllocKind.Gc ? IrType.Gc(text) : IrType.Box(text), "o"), i = f.Local(I64, "i", mutable: true), count = f.Local(U64, "count");
            f.Assign(o, new ArrayRvalue(kind, U16, Int(5, I64)) { Owner = text })
             .Assign(new Place(o).Deref().Field(0), Int(-77));
            for (int n = 0; n < 5; n++)
                f.Assign(i, Int(n, I64)).Assign(new Place(o).Deref().Field(1).Index(i), Int(60000 + n, U16));
            Show(f, Copy(new Place(o).Deref().Field(0)), I32);
            f.Assign(count, Rvalue.Len(new Place(o).Deref().Field(1)));
            Show(f, Copy(count), U64);
            for (int n = 4; n >= 0; n -= 2)
            {
                f.Assign(i, Int(n, I64));
                Show(f, Copy(new Place(o).Deref().Field(1).Index(i)), U16);
            }
            f.Return();
            var lines = Same($"trailing array ({kind})", new IrModule([new StructDef("Text", I32, new ArrayType(U16)) { Mutable = true }], [f.Build()]) { Name = "trailing" });
            Check($"{kind}: -77, 5 elements, 60004 60002 60000", lines.SequenceEqual(["-77", "5", "60004", "60002", "60000"]), string.Join(" ", lines));
        }
    }

    // ── Helpers ────────────────────────────────────────────────────

    private static object? VmResult(IrModule module)
    {
        var result = Compiler.Compile(module, new CompilationOptions { BorrowCheck = BorrowCheckMode.Off });
        Assert.True(result.Success);
        return new Larva.Runtime.Vm.Interpreter(result.Il!).Run("main");
    }

    private static LinkResult Link(IrModule module, string entry)
    {
        var options = new CompilationOptions { BorrowCheck = BorrowCheckMode.Off };
        var compiled = Compiler.CompileObject(module, options);
        Assert.True(compiled.Success);
        return Linker.Link([compiled.Object!], new LinkOptions { Entry = entry, Compilation = options });
    }

    /// <summary>Whether Node accepts the module (it validates it when it compiles it).</summary>
    private static bool Valid(byte[] module)
    {
        string path = Path.Combine(TestEnvironment.TempFolder("wasm"), "module.wasm");
        File.WriteAllBytes(path, module);
        var (exit, _, errors) = RunNode("new WebAssembly.Module(require('fs').readFileSync(process.argv[1]));", path);
        Assert.True(exit == 0, errors);
        return true;
    }

    /// <summary>Runs a script with Node (the test is skipped without it, as <see cref="WasmTests.Node"/> does).</summary>
    private static (int Exit, string Output, string Errors) RunNode(string script, string argument)
    {
        var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add(script.ReplaceLineEndings(" "));
        start.ArgumentList.Add(argument);
        Process process;
        try { process = Process.Start(start)!; }
        catch (System.ComponentModel.Win32Exception) { Assert.Skip("node is not installed"); return default; }
        using (process)
        {
            var errors = process.StandardError.ReadToEndAsync();
            string output = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(120_000))
                process.Kill();
            return (process.ExitCode, output, errors.Result);
        }
    }
}
