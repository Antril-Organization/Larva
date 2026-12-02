using Larva.IR;
using Larva.IR.Linking;
using Larva.Llvm;
using Larva.Native;
using Larva.X64;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// The corners of the direct x86-64 back end (and what LLVM's does with the same programs): what it refuses, by name;
/// frames past half a megabyte; objects with more relocations than a COFF section header counts; symbols nothing
/// defines; and its assembler's own checks.
/// </summary>
public sealed unsafe class X64CodegenTests : NativeVmTest
{
    private static readonly IrType I32 = IrType.I32, I64 = IrType.I64, Unit = IrType.Unit;

    // ── Programs neither back end compiles ─────────────────────────

    /// <summary>fn stray() { resume }  — no exception is being handled.</summary>
    internal static IrModule StrayResume()
    {
        var f = new FunctionBuilder("stray", Unit);
        f.Resume();
        return new IrModule([], [f.Build()]);
    }

    /// <summary>fn id&lt;T&gt;(x: T) -> T, and fn user() -> i32 { id&lt;i32&gt;(5) }, not monomorphized.</summary>
    internal static IrModule SharedGenericCall()
    {
        var id = new FunctionBuilder("id", IrType.Unit);
        var t = id.Generic("T");
        var generic = new FunctionBuilder("id", t);
        var parameter = generic.Generic("T");
        int x = generic.Argument(parameter, "x");
        generic.Assign(FunctionBuilder.ReturnPlace, Copy(x)).Return();
        var user = new FunctionBuilder("user", I32);
        int after = user.NewBlock();
        user.Call(0, [I32], [Int(5)], FunctionBuilder.ReturnPlace, after);
        user.At(after).Return();
        return new IrModule([], [generic.Build(), user.Build()]);
    }

    /// <summary>fn odd() -> i32 with a local of a type parameter's type (never monomorphized), and fn user() -> i32 { odd() } when <paramref name="called"/>.</summary>
    internal static IrModule UnsizedLocal(bool called)
    {
        var odd = new FunctionBuilder("odd", I32);
        odd.Local(IrType.Param(0), "what");
        odd.Assign(FunctionBuilder.ReturnPlace, Int(1)).Return();
        var fine = new FunctionBuilder("fine", I32);
        fine.Assign(FunctionBuilder.ReturnPlace, Int(2)).Return();
        var user = new FunctionBuilder("user", I32);
        int after = user.NewBlock();
        user.Call(called ? 0 : 1, [], FunctionBuilder.ReturnPlace, after);
        user.At(after).Return();
        return new IrModule([], [odd.Build(), fine.Build(), user.Build()]);
    }

    /// <summary>An element read with an i128 index: of a heap array, or of an inline one.</summary>
    internal static IrModule WideIndex(bool inline)
    {
        var f = new FunctionBuilder("pick", I32);
        int index = f.Local(IrType.I128, "i", mutable: true);
        f.Assign(index, Int(1, IrType.I128));
        if (inline)
        {
            int array = f.Local(new FixedArrayType(I32, 4), "a", mutable: true);
            f.Assign(array, Rvalue.Zero(new FixedArrayType(I32, 4))).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(array).Index(index)));
        }
        else
        {
            int array = f.Local(IrType.Box(IrType.ArrayOf(I32)), "a");
            f.Assign(array, Rvalue.NewArray(AllocKind.Box, I32, Int(4, I64))).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(array).Deref().Index(index)));
        }
        f.Return();
        return new IrModule([], [f.Build()]);
    }

    /// <summary>fn odd(a: T, b: T) -> R { a op b }, for an operation the type does not have (the type checker refuses it first).</summary>
    internal static IrModule OddOperation(BinaryOp op, IrType type, IrType result)
    {
        var f = new FunctionBuilder("odd", result);
        int a = f.Argument(type, "a"), b = f.Argument(type, "b");
        f.Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(op, Copy(a), Copy(b))).Return();
        return new IrModule([new StructDef("Point", I32, I32)], [f.Build()]);
    }

    private static string X64Error(IrModule concrete, GcConfig? gc = null)
    {
        var result = X64Backend.CompileConcrete(concrete, new X64Options { Compilation = CompilationOptions.Default with { Gc = gc ?? GcConfig.Manual } });
        return result.Success ? "compiled" : result.ToString().Trim();
    }

    /// <summary>What the back end cannot compile is an error that names it, never bad code.</summary>
    [Fact]
    public void What_is_not_compiled_is_refused_by_name()
    {
        string resume = X64Error(StrayResume());
        Check("a resume outside a handler", resume.Contains("`stray`: resume outside an exception handler"), resume);
        string generic = X64Error(SharedGenericCall());
        Check("a call to shared generic code", generic.Contains("`id` is shared generic code; compile with GenericsMode.Specialize"), generic);
        string heap = X64Error(WideIndex(inline: false));
        Check("a heap array's index that is no machine integer", heap.Contains("index of type `i128` is not supported by the direct x86-64 back end"), heap);
        string inline = X64Error(WideIndex(inline: true));
        Check("an inline array's index that is no machine integer", inline.Contains("inline array indices must be integers"), inline);
        string called = X64Error(UnsizedLocal(called: true));
        Check("a call to a function over a type with no shape", called.Contains("`odd`: values of type") && called.Contains("are not supported by the direct x86-64 back end"), called);

        string handles = X64Error(OddOperation(BinaryOp.Lt, IrType.Gc(IrType.Struct(0)), IrType.Bool), GcConfig.RefCount);
        Check("an order on counted handles", handles.Contains("`Lt` on handles"), handles);
        string floats = X64Error(OddOperation(BinaryOp.And, IrType.F64, IrType.F64));
        Check("a bitwise operation on floats", floats.Contains("`And` on floats is not supported by the direct x86-64 back end"), floats);
        string quads = X64Error(OddOperation(BinaryOp.Xor, IrType.F128, IrType.F128));
        Check("a bitwise operation on wide floats", quads.Contains("`Xor` on `f128` is not supported by the direct x86-64 back end"), quads);

        // Left alone, such a function is only left out: the rest of the module compiles and runs.
        InProcess.RequireWindows();
        var result = X64Backend.CompileConcrete(UnsizedLocal(called: false));
        Check("the module compiles without the function nobody calls", result.Success && result.Program!.Functions.All(f => f.Name != "odd") && result.Program.Functions.Any(f => f.Name == "user"), result.ToString());
        if (result.Success)
        {
            using var image = result.Program!.Load();
            Check("user() = fine() = 2", ((delegate* unmanaged<int>)image.Address("user"))() == 2);
        }
    }

    /// <summary>A module with imports, one that does not type-check and a link that failed give no program, and say why.</summary>
    [Fact]
    public void Modules_that_cannot_be_compiled_say_why()
    {
        var imported = new FunctionBuilder("far", I32).ImportFrom("other::far");
        imported.Argument(I32, "x");
        var user = new FunctionBuilder("user", I32);
        int after = user.NewBlock();
        user.Call(0, [Int(1)], FunctionBuilder.ReturnPlace, after);
        user.At(after).Return();
        var withImports = new IrModule([], [imported.Build(), user.Build()]) { Name = "app" };
        var wrong = new FunctionBuilder("wrong", I32);
        wrong.Assign(FunctionBuilder.ReturnPlace, Rvalue.ReadGlobal(7)).Return(); // no such global
        var illTyped = new IrModule([], [wrong.Build()]);
        var failedLink = new LinkResult(null, []);

        var x64 = X64Backend.Compile(withImports);
        Check("x64: imports", !x64.Success && x64.Error == "the module has imports: link it first" && x64.ToString().Contains("link it first"), x64.ToString());
        x64 = X64Backend.Compile(illTyped);
        Check("x64: type errors", !x64.Success && x64.TypeErrors.Count > 0 && x64.Error is null && x64.ToString().Contains(x64.TypeErrors[0].ToString()), x64.ToString());
        x64 = X64Backend.Compile(failedLink);
        Check("x64: a failed link", !x64.Success && x64.Error == "the link failed", x64.ToString());
        Check("x64: a compiled module says ok", X64Backend.Compile(BasicProgram.Module()).ToString() == "ok");

        var llvm = LlvmBackend.Compile(withImports);
        Check("LLVM: imports", !llvm.Success && llvm.Error == "the module has imports: link it first" && llvm.ToString().Contains("link it first"), llvm.ToString());
        llvm = LlvmBackend.Compile(illTyped);
        Check("LLVM: type errors", !llvm.Success && llvm.TypeErrors.Count > 0 && llvm.ToString().Contains(llvm.TypeErrors[0].ToString()), llvm.ToString());
        llvm = LlvmBackend.Compile(failedLink);
        Check("LLVM: a failed link", !llvm.Success && llvm.Error == "the link failed", llvm.ToString());
        var (objects, error) = LlvmBackend.CompileObjects(failedLink, LlvmOptions.Default, TestEnvironment.TempFolder("llvm-failed"));
        Check("LLVM: no objects from a failed link", objects is null && error == "the link failed", error);
    }

    /// <summary>The same refusals from LLVM's code generator.</summary>
    [Fact]
    public void Llvm_refuses_the_same_programs_by_name()
    {
        string Error(IrModule concrete)
        {
            var result = LlvmBackend.CompileConcrete(concrete, new LlvmOptions { OptimizationLevel = 0 });
            using var program = result.Program;
            return result.Success ? "compiled" : result.ToString().Trim();
        }
        string resume = Error(StrayResume());
        Check("a resume outside a handler", resume.Contains("`stray`: resume outside an exception handler"), resume);
        string generic = Error(SharedGenericCall());
        Check("a call to shared generic code", generic.Contains("`id` is shared generic code; compile with GenericsMode.Specialize"), generic);
        var reference = new FunctionBuilder("user", new FunctionType([I32], I32));
        reference.Assign(FunctionBuilder.ReturnPlace, Rvalue.FunctionRef(0, I32)).Return();
        string taken = Error(new IrModule([], [SharedGenericCall().Functions[0], reference.Build()]));
        Check("a reference to shared generic code", taken.Contains("`id` is shared generic code"), taken);
        var counted = LlvmBackend.CompileConcrete(OddOperation(BinaryOp.Lt, IrType.Gc(IrType.Struct(0)), IrType.Bool), new LlvmOptions { OptimizationLevel = 0, Compilation = CompilationOptions.Default with { Gc = GcConfig.RefCount } });
        counted.Program?.Dispose();
        Check("an order on counted handles", counted.ToString().Contains("`Lt` on handles"), counted.ToString());
        string floats = Error(OddOperation(BinaryOp.And, IrType.F64, IrType.F64));
        Check("a bitwise operation on floats", floats.Contains("`And` on floats"), floats);
        string quads = Error(OddOperation(BinaryOp.Xor, IrType.F128, IrType.F128));
        Check("a bitwise operation on wide floats", quads.Contains("`Xor` on `f128`"), quads);
        string odd = Error(UnsizedLocal(called: true));
        Check("a local whose type is no native value", odd.Contains("cannot be a native value"), odd);
    }

    /// <summary>
    /// A frame of more than 512 KB does not fit UWOP_ALLOC_LARGE's 16-bit count of slots: its unwind code carries the
    /// size in 32 bits (three slots, so the codes are padded to an even number), and an exception thrown below such a
    /// frame unwinds through it.
    /// </summary>
    [Fact]
    public void Frames_past_half_a_megabyte_unwind()
    {
        InProcess.RequireWindows();
        var module = RuntimeFeaturePrograms.ExceptionModule();
        // fn deep(n: i32) -> i32 { let buffer: [u8; 600000]; buffer[5] = 7; thrower(n) + buffer[5] }
        var deep = new FunctionBuilder("deep", I32);
        int n = deep.Argument(I32, "n");
        int buffer = deep.Local(new FixedArrayType(IrType.U8, 600_000), "buffer", mutable: true), index = deep.Local(I64, "i"), got = deep.Local(I32, "got"), kept = deep.Local(I32, "kept");
        int after = deep.NewBlock();
        deep.Assign(index, Int(599_999, I64)).Assign(new Place(buffer).Index(index), Int(7, IrType.U8))
            .Call(RuntimeFeaturePrograms.ThrowerFn, [Copy(n)], got, after);
        deep.At(after).Assign(kept, Rvalue.Cast(Copy(new Place(buffer).Index(index)), I32))
            .Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(got), Copy(kept))).Return();
        // fn guarded(n: i32) -> i32 { try { deep(n) } catch (e: i32) { e - 100 } }
        int deepFn = module.Functions.Length;
        var guarded = new FunctionBuilder("guarded", I32);
        int gn = guarded.Argument(I32, "n"), e = guarded.Local(I32, "e");
        int ok = guarded.NewBlock(), handler = guarded.NewBlock();
        guarded.Call(deepFn, [], [Copy(gn)], FunctionBuilder.ReturnPlace, ok, [new CatchClause(I32, handler)]);
        guarded.At(ok).Return();
        guarded.At(handler).Assign(e, Rvalue.Caught).Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Sub, Copy(e), Int(100))).Return();
        module = module with { Functions = [.. module.Functions, deep.Build(), guarded.Build()] };

        var program = X64(module);
        var function = program.Function("deep");
        var info = function.UnwindInfo;
        Check("the frame holds the buffer", function.FrameSize >= 600_000, $"frame {function.FrameSize}");
        Check("5 unwind slots: UWOP_ALLOC_LARGE with a 32-bit size, then the frame register and the push", info[2] == 5 && info[5] == 0x11 && BitConverter.ToInt32(info, 6) == function.FrameSize,
            Convert.ToHexString(info));
        Check("the codes are padded to an even number of slots", info.Length >= 16 && info[14] == 0 && info[15] == 0, Convert.ToHexString(info));
        var small = program.Function("thrower").UnwindInfo;
        Check("a small frame's size is a 16-bit count of slots (4 unwind slots)", small[2] == 4 && small[5] == 0x01, Convert.ToHexString(small));

        using var image = program.Load();
        var call = (delegate* unmanaged<int, int>)image.Address("guarded");
        int normal = 0, thrown = 0;
        var thread = new Thread(() =>
        {
            normal = call(5);
            thrown = call(-3);
        }, 8 * 1024 * 1024);
        thread.Start();
        thread.Join();
        var vm = new Larva.Runtime.Vm.Interpreter(Compiler.Compile(module).Il!);
        Check("guarded(5) = 10 + 7, as in the VM", normal == 17 && Equals(vm.Run("guarded", 5), 17L), $"{normal}, the VM {vm.Run("guarded", 5)}");
        Check("guarded(-3) = -103: the exception unwound through the large frame", thrown == -103 && Equals(vm.Run("guarded", -3), -103L), $"{thrown}, the VM {vm.Run("guarded", -3)}");
    }

    /// <summary>
    /// A section with 65535 relocations or more: its header says 0xFFFF and IMAGE_SCN_LNK_NRELOC_OVFL, and a first
    /// relocation record holds the real count (itself included).
    /// </summary>
    [Fact]
    public void Coff_sections_count_relocations_past_16_bits()
    {
        const int Calls = 66_000;
        var f = new FunctionBuilder("lines", Unit);
        int unit = f.Temp(Unit);
        for (int i = 0; i < Calls; i++)
            f.Assign(unit, new IntrinsicRvalue("print.line", []));
        f.Return();
        var program = X64(new IrModule([], [f.Build()]), GcConfig.Manual);
        int relocations = program.Relocations.Count;
        Check("one relocation per call", relocations >= Calls, relocations.ToString());
        var bytes = program.ToObject();
        // The first section header (.text) follows the 20-byte file header: name (8), sizes and addresses (16), the pointer
        // to its relocations (4), line numbers (4), the two counts (2 + 2) and its characteristics (4).
        Check("machine 0x8664", BitConverter.ToUInt16(bytes, 0) == 0x8664);
        string name = System.Text.Encoding.ASCII.GetString(bytes, 20, 8).TrimEnd('\0');
        int pointer = BitConverter.ToInt32(bytes, 20 + 24);
        ushort count = BitConverter.ToUInt16(bytes, 20 + 32);
        uint characteristics = BitConverter.ToUInt32(bytes, 20 + 36);
        Check(".text is the first section", name == ".text", name);
        Check("the header's count is 0xFFFF, with IMAGE_SCN_LNK_NRELOC_OVFL", count == 0xFFFF && (characteristics & 0x01000000) != 0, $"{count}, {characteristics:X8}");
        Check("the first record holds the real count, itself included", BitConverter.ToUInt32(bytes, pointer) == (uint)relocations + 1 && BitConverter.ToUInt32(bytes, pointer + 4) == 0 && BitConverter.ToUInt16(bytes, pointer + 8) == 0,
            BitConverter.ToUInt32(bytes, pointer).ToString());
        Check("the next record is the first call's (REL32 = 4)", BitConverter.ToUInt16(bytes, pointer + 10 + 8) == 4, BitConverter.ToUInt16(bytes, pointer + 18).ToString());

        var few = X64(BasicProgram.Module()).ToObject();
        Check("a small object counts them in its header", BitConverter.ToUInt16(few, 20 + 32) != 0xFFFF && (BitConverter.ToUInt32(few, 20 + 36) & 0x01000000) == 0);
    }

    /// <summary>Code that calls a symbol nothing defines is not loaded; an image is released once however often it is disposed.</summary>
    [Fact]
    public void Images_resolve_their_symbols_or_are_not_loaded()
    {
        InProcess.RequireWindows();
        // A declaration (no body): defined in another native image, called by its symbol.
        var elsewhere = new IrFunction("larva_test_defined_nowhere", 0, [new LocalDecl(I32)], []);
        var user = new FunctionBuilder("user", I32);
        int after = user.NewBlock();
        user.Call(0, [], FunctionBuilder.ReturnPlace, after);
        user.At(after).Return();
        var result = X64Backend.CompileConcrete(new IrModule([], [elsewhere, user.Build()]));
        Check("a call to a declaration compiles, by symbol", result.Success && result.Program!.Externals.Contains("larva_test_defined_nowhere"), result.ToString());
        if (result.Success)
        {
            string? message = null;
            try { result.Program!.Load().Dispose(); }
            catch (X64BackendException e) { message = e.Message; }
            Check("loading it names the symbol", message == "unresolved symbol `larva_test_defined_nowhere`", message ?? "it loaded");
        }

        var image = X64(BasicProgram.Module()).Load();
        Check("sum(10) = 45", ((delegate* unmanaged<int, int>)image.Address("sum"))(10) == 45);
        image.Dispose();
        image.Dispose();
        Check("a program has no function it did not define", Throws<KeyNotFoundException>(() => X64(BasicProgram.Module()).Function("nothing")));
    }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return true; }
        return false;
    }

    /// <summary>The assembler refuses what it has no encoding for, and encodes movq both ways.</summary>
    [Fact]
    public void The_assembler_checks_sizes_and_registers()
    {
        var a = new Assembler();
        Check("a load of 3 bytes", Throws<ArgumentException>(() => a.Load(Reg.Rax, Mem.At(Reg.Rbp, -8), 3, false)));
        Check("a store of 3 bytes", Throws<ArgumentException>(() => a.Store(Mem.At(Reg.Rbp, -8), Reg.Rax, 3)));
        Check("a half conversion past xmm7", Throws<X64BackendException>(() => a.HalfToSingle(Xmm.X0, (Xmm)8)) && Throws<X64BackendException>(() => a.SingleToHalf((Xmm)9, Xmm.X1)));
        Check("nothing was emitted for them", a.ToArray().Length == 0, Convert.ToHexString(a.ToArray()));
        a.FloatToBits(Reg.Rax, Xmm.X0);
        a.BitsToFloat(Xmm.X1, Reg.Rcx);
        Check("movq rax, xmm0 = 66 48 0F 7E C0; movq xmm1, rcx = 66 48 0F 6E C9", Convert.ToHexString(a.ToArray()) == "66480F7EC066480F6EC9", Convert.ToHexString(a.ToArray()));
    }
}
