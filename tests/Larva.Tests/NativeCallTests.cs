using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Larva.IR;
using Larva.Runtime.Vm;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// The interpreter calling C and being called back: imports (<c>Larva.Import</c>) with numbers of every width and
/// pointers, calls through a <c>func*</c> (<c>Larva.NativeCall</c>), interpreter functions handed to C as callbacks, and
/// pointers kept in memory C owns. Against the C runtime every Windows has (msvcrt.dll).
/// </summary>
public sealed class NativeCallTests
{
    private const string C = "msvcrt.dll";
    private static readonly IrType Unit = IrType.Unit, I32 = IrType.I32, I64 = IrType.I64, U64 = IrType.U64, U8 = IrType.U8;
    private static readonly IrType Bytes = IrType.PtrMut(U8), Str = IrType.Ref(IrType.ArrayOf(IrType.U16));

    private static void RequireWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "calls into msvcrt.dll");

    /// <summary>A module in the making: imports, helpers and the functions that use them, by index.</summary>
    private sealed class Program
    {
        private readonly List<IrFunction> functions = [];
        private readonly List<StaticData> data = [];
        public List<StructDef> Structs { get; } = [];
        public List<GlobalDef> Globals { get; } = [];

        public int Add(IrFunction function)
        {
            functions.Add(function);
            return functions.Count - 1;
        }

        /// <summary><c>#[Larva.Import(library, symbol)] fn name(parameters…) -> result</c>: its body is what native code would run.</summary>
        public int Import(string name, string symbol, IrType result, params IrType[] parameters) => Import(name, C, symbol, result, parameters);

        public int Import(string name, string library, string symbol, IrType result, IrType[] parameters)
        {
            var f = new FunctionBuilder(name, result) { Unsafe = true };
            foreach (var parameter in parameters)
                f.Argument(parameter);
            f.Assign(FunctionBuilder.ReturnPlace, Rvalue.ZeroFiller(result)).Return();
            return Add(f.Build() with { Attributes = [new IrAttribute("Larva.Import", [new TextArgument(library), new TextArgument(symbol)])] });
        }

        /// <summary><c>#[Larva.NativeCall] fn name(code: func*, args…) -> result { code(args…) }</c></summary>
        public int CallThrough(string name, FunctionType signature)
        {
            var f = new FunctionBuilder(name, signature.Result) { Unsafe = true };
            int code = f.Argument(signature, "code");
            var arguments = signature.Parameters.Select(p => Copy(f.Argument(p))).ToArray();
            int done = f.NewBlock();
            f.CallIndirect(Copy(code), arguments, FunctionBuilder.ReturnPlace, done);
            f.At(done).Return();
            return Add(f.Build() with { Attributes = [new IrAttribute("Larva.NativeCall", [])] });
        }

        /// <summary>A <c>str</c> constant (UTF-16 units).</summary>
        public int Text(string text)
        {
            data.Add(new StaticData(IrType.U16, [.. text.Select(c => (BigInteger)c)]));
            return data.Count - 1;
        }

        /// <summary>A null-terminated C string.</summary>
        public int CString(string text)
        {
            data.Add(new StaticData(U8, [.. Encoding.UTF8.GetBytes(text).Append((byte)0).Select(b => (BigInteger)b)]));
            return data.Count - 1;
        }

        public Interpreter Vm()
        {
            var module = new IrModule([.. Structs], [.. functions]) { Data = [.. data], Globals = [.. Globals] };
            var result = Compiler.Compile(module, new CompilationOptions { Entry = "" });
            if (!result.Success)
                throw new InvalidOperationException(string.Join("\n", result.TypeErrors.Select(e => e.ToString()).Concat(result.Diagnostics.Select(d => d.ToString()))));
            return new Interpreter(result.Il!);
        }
    }

    /// <summary><c>address = native.symbol(library, symbol)</c> where the builder is.</summary>
    private static FunctionBuilder Symbol(FunctionBuilder f, Program program, int address, string symbol)
    {
        int library = f.Local(Str), name = f.Local(Str);
        return f.Assign(library, Rvalue.Static(program.Text(C))).Assign(name, Rvalue.Static(program.Text(symbol)))
                .Assign(address, new IntrinsicRvalue("native.symbol", [Copy(library), Copy(name)]));
    }

    // ── Imports ────────────────────────────────────────────────────

    [Fact]
    public void Numbers_of_every_width_cross_to_c_and_back()
    {
        RequireWindows();
        var program = new Program();
        program.Import("abs_i8", "abs", IrType.I8, IrType.I8);
        program.Import("upper_u8", "toupper", U8, U8);
        program.Import("abs_i16", "abs", IrType.I16, IrType.I16);
        program.Import("upper_u16", "towupper", IrType.U16, IrType.U16);
        program.Import("abs_i32", "abs", I32, I32);
        program.Import("abs_i64", "_abs64", I64, I64);
        program.Import("rotate_u32", "_rotl", IrType.U32, IrType.U32, I32);
        program.Import("rotate_u64", "_rotl64", U64, U64, I32);
        program.Import("root_f64", "sqrt", IrType.F64, IrType.F64);
        program.Import("is_set", "abs", IrType.Bool, IrType.Bool);
        var vm = program.Vm();

        Assert.Equal(5L, vm.Run("abs_i8", -5));
        Assert.Equal(127L, vm.Run("abs_i8", Value.FromInt(-127, IrType.I8)));
        Assert.Equal(65UL, vm.Run("upper_u8", (int)'a'));
        Assert.Equal(300L, vm.Run("abs_i16", -300));
        Assert.Equal(90UL, vm.Run("upper_u16", (int)'z'));
        Assert.Equal(2_000_000_000L, vm.Run("abs_i32", -2_000_000_000));
        Assert.Equal(5_000_000_000_000L, vm.Run("abs_i64", -5_000_000_000_000L));
        Assert.Equal(3UL, vm.Run("rotate_u32", 0x80000001UL, 1));
        // Above 2^63: a u64 is not a signed number, going or coming back.
        Assert.Equal(0xFF00000000000000UL, vm.Run("rotate_u64", 0x7F80000000000000UL, 1));
        Assert.Equal(0x00000000000000FFUL, vm.Run("rotate_u64", 0xFF00000000000000UL, 8));
        Assert.Equal(Math.Sqrt(2), vm.Run("root_f64", 2.0));
        Assert.Equal(3.0, vm.Run("root_f64", 9));             // an integer is converted
        Assert.Equal(true, vm.Run("is_set", true));
        Assert.Equal(false, vm.Run("is_set", false));
        // A call to C is a call: counted, and the function's own body never runs.
        Assert.Equal(14, vm.Stats.Calls);
    }

    [Fact]
    public void An_f32_crosses_to_c_and_back()
    {
        RequireWindows();
        var program = new Program();
        program.Import("root_f32", "sqrtf", IrType.F32, IrType.F32);
        var vm = program.Vm();
        Assert.Equal(1.5, vm.Run("root_f32", 2.25f));
        Assert.Equal(1.5, vm.Run("root_f32", 2.25));          // a double is narrowed
        Assert.Equal(3.0, vm.Run("root_f32", 9));             // an integer is converted
    }

    [Fact]
    public void An_import_that_is_not_in_its_library_or_takes_what_c_cannot_stops_the_program()
    {
        RequireWindows();
        var program = new Program();
        program.Structs.Add(new StructDef("Point", I32, I32));
        program.Import("missing", "no_such_function", I32, I32);
        program.Import("gives_struct", "abs", IrType.Struct(0), I32);
        var vm = program.Vm();
        Assert.Equal($"`no_such_function` not found in `{C}`", Assert.Throws<VmException>(() => vm.Run("missing", 1)).Message);
        Assert.EndsWith("cannot cross to C in the interpreter (numbers, pointers and func* can)", Assert.Throws<VmException>(() => vm.Run("gives_struct", 1)).Message);
        // The wrong number of arguments is refused before anything is called.
        Assert.Equal("`missing` takes 0 witness(es) and 1 argument(s)", Assert.Throws<VmException>(() => vm.Run("missing")).Message);
    }

    [Fact]
    public void A_struct_passed_by_value_to_an_import_is_refused_as_a_type_that_cannot_cross()
    {
        RequireWindows();
        var program = new Program();
        program.Structs.Add(new StructDef("Point", I32, I32));
        program.Import("by_value", "abs", I32, IrType.Struct(0));
        var vm = program.Vm();
        Assert.EndsWith("cannot cross to C in the interpreter (numbers, pointers and func* can)", Assert.Throws<VmException>(() => vm.Run("by_value", new byte[8])).Message);
    }

    [Fact]
    public void A_pointer_into_interpreter_memory_is_lent_to_c_for_the_call()
    {
        RequireWindows();
        var program = new Program();
        int strlen = program.Import("strlen", "strlen", U64, IrType.Ref(U8));
        int memset = program.Import("memset", "memset", Bytes, Bytes, I32, U64);

        // fn length() -> u64 { strlen(&"hello, C"[0]) }: read-only static data, read by C
        var length = new FunctionBuilder("length", U64) { Unsafe = true };
        int text = length.Local(IrType.Ref(IrType.ArrayOf(U8))), zero = length.Local(I64), first = length.Local(IrType.Ref(U8));
        int done = length.NewBlock();
        length.Assign(text, Rvalue.Static(program.CString("hello, C"))).Assign(zero, Int(0, I64)).Assign(first, Rvalue.Ref(new Place(text).Deref().Index(zero)))
              .Call(strlen, [Move(first)], FunctionBuilder.ReturnPlace, done);
        length.At(done).Return();
        program.Add(length.Build());

        // fn filled(i: i64) -> u8 { let a = box [u8; 8]; let p = memset(&mut a[2], 7, 4); *p + a[i] }: written by C, which gives the pointer back
        var filled = new FunctionBuilder("filled", U8) { Unsafe = true };
        int i = filled.Argument(I64, "i");
        int a = filled.Local(IrType.Box(IrType.ArrayOf(U8)), "a", mutable: true), two = filled.Local(I64), borrow = filled.Local(IrType.RefMut(U8));
        int pointer = filled.Local(Bytes, "p"), back = filled.Local(Bytes, "back");
        int after = filled.NewBlock();
        filled.Assign(a, Rvalue.NewArray(AllocKind.Box, U8, Int(8, I64))).Assign(two, Int(2, I64))
              .Assign(borrow, Rvalue.RefMut(new Place(a).Deref().Index(two))).Assign(pointer, Rvalue.Cast(Move(borrow), Bytes))
              .Call(memset, [Copy(pointer), Int(7), Int(4, U64)], back, after);
        filled.At(after).Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(new Place(back).Deref()), Copy(new Place(a).Deref().Index(i)))).Return();
        program.Add(filled.Build());

        var vm = program.Vm();
        Assert.Equal(8UL, vm.Run("length"));
        // C wrote elements 2 to 5; the pointer it returned is the interpreter's own address again (element 2).
        Assert.Equal(7UL, vm.Run("filled", 0L));
        Assert.Equal(7UL, vm.Run("filled", 1L));
        Assert.Equal(14UL, vm.Run("filled", 2L));
        Assert.Equal(14UL, vm.Run("filled", 5L));
        Assert.Equal(7UL, vm.Run("filled", 6L));
        Assert.Equal(0, vm.Heap.Live.Count(x => x.Kind == AllocationKind.Heap));
    }

    [Fact]
    public void Memory_c_allocated_is_read_through_the_pointer_it_gave()
    {
        RequireWindows();
        var program = new Program();
        int duplicate = program.Import("duplicate", "_strdup", Bytes, IrType.Ref(U8));
        int free = program.Import("release", "free", Unit, Bytes);

        // fn third() -> u8 { let copy = _strdup("hello"); let c = *(copy + 2); free(copy); c }
        var third = new FunctionBuilder("third", U8) { Unsafe = true };
        int text = third.Local(IrType.Ref(IrType.ArrayOf(U8))), zero = third.Local(I64), first = third.Local(IrType.Ref(U8));
        int copy = third.Local(Bytes, "copy"), address = third.Local(U64), at = third.Local(Bytes, "at"), unit = third.Local(Unit, "unit", mutable: true);
        int made = third.NewBlock(), freed = third.NewBlock();
        third.Assign(text, Rvalue.Static(program.CString("hello"))).Assign(zero, Int(0, I64)).Assign(first, Rvalue.Ref(new Place(text).Deref().Index(zero)))
             .Call(duplicate, [Move(first)], copy, made);
        third.At(made).Assign(address, Rvalue.Cast(Copy(copy), U64)).Assign(address, Rvalue.Binary(BinaryOp.Add, Copy(address), Int(2, U64)))
             .Assign(at, Rvalue.Cast(Copy(address), Bytes)).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(at).Deref()))
             .Call(free, [Copy(copy)], unit, freed);
        third.At(freed).Return();
        program.Add(third.Build() with { Locals = [.. third.Build().Locals.Select((l, n) => n == address ? l with { Mutable = true } : l)] });

        var vm = program.Vm();
        Assert.Equal((ulong)'l', vm.Run("third"));
        // The host sees C's memory the same way: a native address the interpreter has not met is memory C gave.
        Assert.True(vm.Heap.FromNative(0).IsNull);
        nint block = Marshal.AllocHGlobal(16);
        try
        {
            Marshal.WriteInt32(block, 4, 0x11223344);
            var seen = vm.Heap.FromNative(block);
            Assert.Equal(AllocationKind.Native, vm.Heap.Get(seen).Kind);
            Assert.Equal(seen, vm.Heap.FromNative(block));                      // the same memory, not another one
            Assert.Equal(seen.Plus(4), vm.Heap.FromNative(block + 4));
            Assert.Equal(0x11223344, Heap.AsLong(vm.Heap.Read(I32, seen.Plus(4))));
            vm.Heap.Write(I32, seen.Plus(8), Value.FromInt(-2, I32));
            Assert.Equal(-2, Marshal.ReadInt32(block, 8));
            // To C it is the address it was, with nothing to pin.
            var pins = new List<GCHandle>();
            Assert.Equal(block + 4, vm.Heap.ToNative(seen.Plus(4), pins));
            Assert.Empty(pins);
        }
        finally
        {
            Marshal.FreeHGlobal(block);
        }
    }

    // ── func* ──────────────────────────────────────────────────────

    [Fact]
    public void A_call_through_a_function_pointer_runs_c_code_or_an_interpreter_function()
    {
        RequireWindows();
        var signature = new FunctionType([I32], I32);
        var program = new Program();
        int through = program.CallThrough("through", signature);

        // fn negate(x: i32) -> i32 { -x }
        var negate = new FunctionBuilder("negate", I32);
        int x = negate.Argument(I32, "x");
        negate.Assign(FunctionBuilder.ReturnPlace, Rvalue.Unary(UnaryOp.Neg, Copy(x))).Return();
        int negateFn = program.Add(negate.Build());

        // fn own(x: i32) -> i32 { through(&negate, x) }
        var own = new FunctionBuilder("own", I32) { Unsafe = true };
        x = own.Argument(I32, "x");
        int code = own.Local(signature, "code");
        int done = own.NewBlock();
        own.Assign(code, Rvalue.FunctionRef(negateFn)).Call(through, [Copy(code), Copy(x)], FunctionBuilder.ReturnPlace, done);
        own.At(done).Return();
        program.Add(own.Build());

        // fn native(x: i32) -> i32 { through(native.symbol("msvcrt.dll", "abs") as func*, x) }
        var native = new FunctionBuilder("native", I32) { Unsafe = true };
        x = native.Argument(I32, "x");
        int address = native.Local(U64, "address");
        code = native.Local(signature, "code");
        done = native.NewBlock();
        Symbol(native, program, address, "abs").Assign(code, Rvalue.Cast(Copy(address), signature)).Call(through, [Copy(code), Copy(x)], FunctionBuilder.ReturnPlace, done);
        native.At(done).Return();
        program.Add(native.Build());

        // fn null(x: i32) -> i32 { through(0 as func*, x) }
        var none = new FunctionBuilder("null", I32) { Unsafe = true };
        x = none.Argument(I32, "x");
        code = none.Local(signature, "code");
        done = none.NewBlock();
        none.Assign(code, Rvalue.Cast(Int(0, U64), signature)).Call(through, [Copy(code), Copy(x)], FunctionBuilder.ReturnPlace, done);
        none.At(done).Return();
        program.Add(none.Build());

        // fn round_trip(x: i32) -> i32 { through((&negate as u64) as func*, x) }: an address is the function again
        var round = new FunctionBuilder("round_trip", I32) { Unsafe = true };
        x = round.Argument(I32, "x");
        address = round.Local(U64, "address");
        code = round.Local(signature, "code");
        int again = round.Local(signature, "again");
        done = round.NewBlock();
        round.Assign(code, Rvalue.FunctionRef(negateFn)).Assign(address, Rvalue.Cast(Copy(code), U64)).Assign(again, Rvalue.Cast(Copy(address), signature))
             .Call(through, [Copy(again), Copy(x)], FunctionBuilder.ReturnPlace, done);
        round.At(done).Return();
        program.Add(round.Build());

        var vm = program.Vm();
        Assert.Equal(-5L, vm.Run("own", 5));
        Assert.Equal(5L, vm.Run("native", -5));
        Assert.Equal(-9L, vm.Run("round_trip", 9));
        Assert.Equal("call through a null `func*`", Assert.Throws<VmException>(() => vm.Run("null", 1)).Message);

        // A host passes the code as an address: C's, one of the interpreter's functions (tagged), or none.
        ulong abs = (ulong)NativeLibrary.GetExport(NativeLibrary.Load(C), "abs");
        Assert.Equal(7L, vm.Run("through", abs, -7));
        Assert.Equal(-7L, vm.Run("through", Address.FunctionTag | (uint)negateFn, 7));
        Assert.Equal("call through a null `func*`", Assert.Throws<VmException>(() => vm.Run("through", 0UL, 7)).Message);
    }

    // ── Callbacks ──────────────────────────────────────────────────

    [Fact]
    public void C_calls_an_interpreter_function_back_with_pointers_into_the_memory_it_was_lent()
    {
        RequireWindows();
        var element = IrType.Ptr(I32);
        var comparer = new FunctionType([element, element], I32);
        var program = new Program();
        int qsort = program.Import("qsort", "qsort", Unit, IrType.PtrMut(I32), U64, U64, comparer);

        // unsafe fn ascending(a: *i32, b: *i32) -> i32 { *a - *b }   (descending: *b - *a)
        int Comparer(string name, bool descending)
        {
            var f = new FunctionBuilder(name, I32) { Unsafe = true };
            int a = f.Argument(element, "a"), b = f.Argument(element, "b");
            f.Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Sub, Copy(new Place(descending ? b : a).Deref()), Copy(new Place(descending ? a : b).Deref()))).Return();
            return program.Add(f.Build());
        }
        int ascending = Comparer("ascending", false), descending = Comparer("descending", true);

        // unsafe fn sorted(down: bool, i: i64) -> i32 { let a = box [30, 10, 40, 20]; qsort(&mut a[0], 4, 4, if down { &descending } else { &ascending }); a[i] }
        var sorted = new FunctionBuilder("sorted", I32) { Unsafe = true };
        int down = sorted.Argument(IrType.Bool, "down"), i = sorted.Argument(I64, "i");
        int array = sorted.Local(IrType.Box(IrType.ArrayOf(I32)), "a", mutable: true), at = sorted.Local(I64, "at", mutable: true);
        int borrow = sorted.Local(IrType.RefMut(I32)), pointer = sorted.Local(IrType.PtrMut(I32)), code = sorted.Local(comparer, "code", mutable: true);
        int unit = sorted.Local(Unit, "unit", mutable: true);
        int up = sorted.NewBlock(), downward = sorted.NewBlock(), call = sorted.NewBlock(), done = sorted.NewBlock();
        sorted.Assign(array, Rvalue.NewArray(AllocKind.Box, I32, Int(4, I64)));
        int[] values = [30, 10, 40, 20];
        for (int n = 0; n < values.Length; n++)
            sorted.Assign(at, Int(n, I64)).Assign(new Place(array).Deref().Index(at), Int(values[n]));
        sorted.Assign(at, Int(0, I64)).Assign(borrow, Rvalue.RefMut(new Place(array).Deref().Index(at))).Assign(pointer, Rvalue.Cast(Move(borrow), IrType.PtrMut(I32)))
              .If(Copy(down), downward, up);
        sorted.At(up).Assign(code, Rvalue.FunctionRef(ascending)).Goto(call);
        sorted.At(downward).Assign(code, Rvalue.FunctionRef(descending)).Goto(call);
        sorted.At(call).Call(qsort, [Copy(pointer), Int(4, U64), Int(4, U64), Copy(code)], unit, done);
        sorted.At(done).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(array).Deref().Index(i))).Return();
        program.Add(sorted.Build());

        var vm = program.Vm();
        Assert.Equal([10L, 20L, 30L, 40L], Enumerable.Range(0, 4).Select(n => vm.Run("sorted", false, (long)n)));
        Assert.Equal([40L, 30L, 20L, 10L], Enumerable.Range(0, 4).Select(n => vm.Run("sorted", true, (long)n)));
        Assert.Equal(0, vm.Heap.Live.Count(x => x.Kind == AllocationKind.Heap));
    }

    [Fact]
    public void A_callback_that_returns_nothing_runs_and_c_gives_back_the_function_it_was_given()
    {
        RequireWindows();
        const int Terminate = 15; // SIGTERM: raised by nothing but `raise`
        var handler = new FunctionType([I32], Unit);
        var program = new Program();
        program.Globals.Add(new GlobalDef("seen", I32));
        int signal = program.Import("signal", "signal", handler, I32, handler);
        int raise = program.Import("raise", "raise", I32, I32);

        // fn on_signal(number: i32) { seen = number }
        var onSignal = new FunctionBuilder("on_signal", Unit);
        int number = onSignal.Argument(I32, "number");
        onSignal.StoreGlobal(0, Copy(number)).Return();
        int onSignalFn = program.Add(onSignal.Build());

        // unsafe fn signals() -> i32 {
        //     let abs = native.symbol("msvcrt.dll", "abs");
        //     let before = signal(SIGTERM, &on_signal);        // nothing was installed
        //     raise(SIGTERM);                                  // C calls on_signal(15), having put the default back
        //     signal(SIGTERM, &on_signal);
        //     let ours = signal(SIGTERM, abs as func*);        // what was installed: on_signal, as the interpreter's function
        //     let theirs = signal(SIGTERM, null);              // what was installed: C code, as its address (the default is back)
        //     seen * 1000 + (before == null) * 100 + (ours == &on_signal) * 10 + (theirs == abs)
        // }
        var f = new FunctionBuilder("signals", I32) { Unsafe = true };
        int abs = f.Local(U64, "abs"), absCode = f.Local(handler, "abs_code"), own = f.Local(handler, "own"), none = f.Local(handler, "none");
        int before = f.Local(handler, "before"), ignored = f.Local(handler, "ignored"), ours = f.Local(handler, "ours"), theirs = f.Local(handler, "theirs");
        int raised = f.Local(I32, "raised"), seen = f.Local(I32, "seen"), total = f.Local(I32, "total", mutable: true);
        int left = f.Local(U64, "left", mutable: true), right = f.Local(U64, "right", mutable: true), same = f.Local(IrType.Bool, "same", mutable: true), bit = f.Local(I32, "bit", mutable: true);
        int b1 = f.NewBlock(), b2 = f.NewBlock(), b3 = f.NewBlock(), b4 = f.NewBlock(), b5 = f.NewBlock();
        Symbol(f, program, abs, "abs").Assign(absCode, Rvalue.Cast(Copy(abs), handler)).Assign(own, Rvalue.FunctionRef(onSignalFn)).Assign(none, Rvalue.Cast(Int(0, U64), handler))
            .Call(signal, [Int(Terminate), Copy(own)], before, b1);
        f.At(b1).Call(raise, [Int(Terminate)], raised, b2);
        f.At(b2).Call(signal, [Int(Terminate), Copy(own)], ignored, b3);
        f.At(b3).Call(signal, [Int(Terminate), Copy(absCode)], ours, b4);
        f.At(b4).Call(signal, [Int(Terminate), Copy(none)], theirs, b5);
        f.At(b5).Assign(seen, Rvalue.ReadGlobal(0)).Assign(total, Rvalue.Binary(BinaryOp.Mul, Copy(seen), Int(1000)));
        foreach (var (found, expected, weight) in new[] { (before, none, 100), (ours, own, 10), (theirs, absCode, 1) })
        {
            f.Assign(left, Rvalue.Cast(Copy(found), U64)).Assign(right, Rvalue.Cast(Copy(expected), U64))
             .Assign(same, Rvalue.Binary(BinaryOp.Eq, Copy(left), Copy(right))).Assign(bit, Rvalue.Cast(Copy(same), I32))
             .Assign(bit, Rvalue.Binary(BinaryOp.Mul, Copy(bit), Int(weight))).Assign(total, Rvalue.Binary(BinaryOp.Add, Copy(total), Copy(bit)));
        }
        f.Assign(FunctionBuilder.ReturnPlace, Copy(total)).Return();
        program.Add(f.Build());

        var vm = program.Vm();
        Assert.Equal(15111L, vm.Run("signals"));
        // Again: the entry point C was given for on_signal is the one made the first time.
        Assert.Equal(15111L, vm.Run("signals"));
    }

    // ── Pointers in C's memory ─────────────────────────────────────

    [Fact]
    public void A_pointer_stored_in_native_memory_is_the_real_address_and_reads_back_as_the_interpreter_sees_it()
    {
        // Node { tag: i64, next: *mut u8 };  Seen { raw: u64, block: *mut u8, alone: *mut u8, in_struct: *mut u8, tag: i64, first: *mut u8, second: *mut u8 }
        var program = new Program();
        program.Structs.Add(new StructDef("Node", I64, Bytes));
        program.Structs.Add(new StructDef("Seen", U64, Bytes, Bytes, Bytes, I64, Bytes, Bytes));
        var node = IrType.Struct(0);
        var seen = IrType.Struct(1);
        var pair = new FixedArrayType(Bytes, 2);

        // unsafe fn store() -> Seen {
        //     let block = mem.alloc(64);
        //     *(block as *mut *mut u8) = block;  raw = *(block as *mut u64);  alone = *(block as *mut *mut u8);
        //     *(block as *mut Node) = Node { 7, block };  let n = *(block as *mut Node);
        //     *(block as *mut [*mut u8; 2]) = [block, null];  let a = *(block as *mut [*mut u8; 2]);
        //     Seen { raw, block, alone, n.next, n.tag, a[0], a[1] }
        // }
        var store = new FunctionBuilder("store", seen) { Unsafe = true };
        int block = store.Local(Bytes, "block"), slot = store.Local(IrType.PtrMut(Bytes), "slot"), number = store.Local(IrType.PtrMut(U64), "number");
        int nodes = store.Local(IrType.PtrMut(node), "nodes"), value = store.Local(node, "value", mutable: true), read = store.Local(node, "read");
        int pairs = store.Local(IrType.PtrMut(pair), "pairs"), both = store.Local(pair, "both", mutable: true), readPair = store.Local(pair, "read_pair");
        int at = store.Local(I64, "at", mutable: true);
        var result = FunctionBuilder.ReturnPlace;
        store.Assign(block, new IntrinsicRvalue("mem.alloc", [Int(64, I64)]))
             .Assign(slot, Rvalue.Cast(Copy(block), IrType.PtrMut(Bytes))).Assign(number, Rvalue.Cast(Copy(block), IrType.PtrMut(U64)))
             .Assign(nodes, Rvalue.Cast(Copy(block), IrType.PtrMut(node))).Assign(pairs, Rvalue.Cast(Copy(block), IrType.PtrMut(pair)))
             .Assign(new Place(slot).Deref(), Copy(block))
             .Assign(result.Field(0), Copy(new Place(number).Deref())).Assign(result.Field(1), Copy(block)).Assign(result.Field(2), Copy(new Place(slot).Deref()))
             .Assign(new Place(value).Field(0), Int(7, I64)).Assign(new Place(value).Field(1), Copy(block)).Assign(new Place(nodes).Deref(), Copy(value))
             .Assign(read, Copy(new Place(nodes).Deref())).Assign(result.Field(3), Copy(new Place(read).Field(1))).Assign(result.Field(4), Copy(new Place(read).Field(0)))
             .Assign(both, Rvalue.ZeroFiller(pair)).Assign(at, Int(0, I64)).Assign(new Place(both).Index(at), Copy(block)).Assign(new Place(pairs).Deref(), Copy(both))
             .Assign(readPair, Copy(new Place(pairs).Deref())).Assign(result.Field(5), Copy(new Place(readPair).Index(at)))
             .Assign(at, Int(1, I64)).Assign(result.Field(6), Copy(new Place(readPair).Index(at)))
             .Return();
        program.Add(store.Build());

        // unsafe fn release(block: *mut u8) { mem.free(block) }
        var release = new FunctionBuilder("release", Unit) { Unsafe = true };
        int freed = release.Argument(Bytes, "block");
        release.Assign(FunctionBuilder.ReturnPlace, new IntrinsicRvalue("mem.free", [Copy(freed)])).Return();
        program.Add(release.Build());

        var vm = program.Vm();
        var bytes = Assert.IsType<byte[]>(vm.Run("store"));
        ulong Field(int index) => BitConverter.ToUInt64(bytes, index * 8);
        ulong raw = Field(0), packed = Field(1);
        // What C would read there is the block's real address, not the interpreter's (allocation, offset) pair...
        Assert.NotEqual(packed, raw);
        Assert.Equal(packed, vm.Heap.FromNative((nint)raw).Packed);
        Assert.Equal(AllocationKind.Native, vm.Heap.Get(Address.Unpack(packed)).Kind);
        // ...and read back as a pointer, alone, in a struct or in an inline array, it is the interpreter's address again.
        Assert.Equal(packed, Field(2));
        Assert.Equal(packed, Field(3));
        Assert.Equal(7UL, Field(4));
        Assert.Equal(packed, Field(5));
        Assert.Equal(0UL, Field(6));   // a null pointer stays null
        vm.Run("release", packed);
        Assert.Contains("free", Assert.Throws<VmException>(() => vm.Heap.Get(Address.Unpack(packed))).Message);
    }
}
