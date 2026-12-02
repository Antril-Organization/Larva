using System.Globalization;
using System.Text;
using Larva.IR;
using Larva.Runtime.Vm;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// The runtime intrinsics on the interpreter, one small function per call: printing and formatting, the console and the
/// command line, math, time, native memory, files and folders, the environment, processes and streams.
/// </summary>
public sealed class IntrinsicTests
{
    private static readonly IrType Unit = IrType.Unit, I64 = IrType.I64, F64 = IrType.F64, U8 = IrType.U8;
    private static readonly IrType Bytes = IrType.Ref(IrType.ArrayOf(IrType.U8)), MutableBytes = IrType.RefMut(IrType.ArrayOf(IrType.U8));

    // ── Programs of one intrinsic call each ────────────────────────

    private abstract record Arg;
    /// <summary>A parameter of the function, passed when it is run.</summary>
    private sealed record Given(IrType Type) : Arg;
    /// <summary>A <c>str</c> constant (UTF-16 units in static data).</summary>
    private sealed record Text(string Value) : Arg;
    /// <summary>A <c>&amp;[u8]</c> constant (UTF-8 bytes in static data).</summary>
    private sealed record Utf8(string Value) : Arg;

    private sealed class Calls
    {
        private readonly List<StaticData> data = [];
        private readonly List<IrFunction> functions = [];

        public int Data(Arg constant)
        {
            data.Add(constant is Text text
                ? new StaticData(IrType.U16, [.. text.Value.Select(c => (System.Numerics.BigInteger)c)])
                : new StaticData(IrType.U8, [.. Encoding.UTF8.GetBytes(((Utf8)constant).Value).Select(b => (System.Numerics.BigInteger)b)]));
            return data.Count - 1;
        }

        /// <summary><c>fn function(given…) -> result { intrinsic(args…) }</c></summary>
        public Calls Add(string function, string intrinsic, params Arg[] arguments)
        {
            var info = Intrinsics.Find(intrinsic) ?? throw new ArgumentException(intrinsic);
            var f = new FunctionBuilder(function, info.Result);
            var operands = new Operand[arguments.Length];
            for (int a = 0; a < arguments.Length; a++)
            {
                if (arguments[a] is Given given)
                    operands[a] = Copy(f.Argument(given.Type));
            }
            for (int a = 0; a < arguments.Length; a++)
            {
                if (arguments[a] is Given)
                    continue;
                int local = f.Local(info.Parameters[a]);
                f.Assign(local, Rvalue.Static(Data(arguments[a])));
                operands[a] = Copy(local);
            }
            f.Assign(FunctionBuilder.ReturnPlace, new IntrinsicRvalue(intrinsic, operands)).Return();
            functions.Add(f.Build());
            return this;
        }

        public Calls Add(IrFunction function)
        {
            functions.Add(function);
            return this;
        }

        public Interpreter Vm(InterpreterOptions? options = null)
        {
            var result = Compiler.Compile(new IrModule([], [.. functions]) { Data = [.. data] }, new CompilationOptions { Entry = "" });
            if (!result.Success)
                throw new InvalidOperationException(string.Join("\n", result.TypeErrors.Select(e => e.ToString()).Concat(result.Diagnostics.Select(d => d.ToString()))));
            return new Interpreter(result.Il!, options: options);
        }
    }

    private static readonly Given Int = new(IrType.I64), Real = new(IrType.F64);

    // ── Printing ───────────────────────────────────────────────────

    [Fact]
    public void Printing_writes_numbers_text_and_lines_to_the_output()
    {
        var output = new StringWriter();
        var vm = new Calls()
            .Add("print_i64", "print.i64", Int)
            .Add("print_u64", "print.u64", new Given(IrType.U64))
            .Add("print_f64", "print.f64", Real)
            .Add("print_bool", "print.bool", new Given(IrType.Bool))
            .Add("print_str", "print.str", new Text("héllo, 世界 😀"))
            .Add("print_empty", "print.str", new Text(""))
            .Add("print_utf8", "print.utf8", new Utf8("añ€😀"))
            .Add("print_line", "print.line")
            .Vm(new InterpreterOptions { Output = output });
        string Printed(string function, params object[] arguments)
        {
            output.GetStringBuilder().Clear();
            Assert.Null(vm.Run(function, arguments));
            return output.ToString();
        }
        Assert.Equal("-5", Printed("print_i64", -5L));
        Assert.Equal("-9223372036854775808", Printed("print_i64", long.MinValue));
        Assert.Equal("18446744073709551615", Printed("print_u64", ulong.MaxValue));
        Assert.Equal("0", Printed("print_u64", 0UL));
        Assert.Equal("true", Printed("print_bool", true));
        Assert.Equal("false", Printed("print_bool", false));
        Assert.Equal("héllo, 世界 😀", Printed("print_str"));
        Assert.Equal("", Printed("print_empty"));
        Assert.Equal("añ€😀", Printed("print_utf8"));
        Assert.Equal("\n", Printed("print_line"));
        // Floats as C's %.15g writes them, whatever the host's culture.
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("es-ES");
            foreach (var (value, text) in FloatTexts)
                Assert.Equal(text, Printed("print_f64", value));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    private static readonly (double Value, string Text)[] FloatTexts =
    [
        (1.5, "1.5"), (-0.25, "-0.25"), (0.0, "0"), (-0.0, "-0"), (100.0, "100"), (0.1, "0.1"), (1.0 / 3.0, "0.333333333333333"), (2.0 / 3.0, "0.666666666666667"),
        (123456789.125, "123456789.125"), (1e15, "1e+15"), (1e20, "1e+20"), (1.5e300, "1.5e+300"), (1e-7, "1e-07"), (-2.5e-10, "-2.5e-10"), (123456789012345678.0, "1.23456789012346e+17"),
        (double.NaN, "nan"), (double.PositiveInfinity, "inf"), (double.NegativeInfinity, "-inf"), (double.MaxValue, "1.79769313486232e+308"), (double.Epsilon, "4.94065645841247e-324"),
    ];

    [Fact]
    public void A_float_is_formatted_into_a_buffer_read_a_unit_at_a_time()
    {
        var vm = new Calls().Add("format", "format.f64", Real).Add("unit", "format.unit", Int).Vm();
        Assert.Equal(0L, vm.Run("unit", 0L)); // nothing formatted yet
        foreach (var (value, text) in FloatTexts)
        {
            long length = (long)vm.Run("format", value)!;
            Assert.Equal(text, new string([.. Enumerable.Range(0, (int)length).Select(i => (char)(long)vm.Run("unit", (long)i)!)]));
            Assert.Equal(0L, vm.Run("unit", length));
            Assert.Equal(0L, vm.Run("unit", -1L));
        }
    }

    // ── The console and the command line ───────────────────────────

    [Fact]
    public void Lines_are_read_from_the_input_a_unit_at_a_time()
    {
        var vm = new Calls().Add("line", "read.line").Add("unit", "read.unit", Int).Vm(new InterpreterOptions { Input = new StringReader("ab\n\ncé") });
        Assert.Equal(0L, vm.Run("unit", 0L)); // no line read yet
        Assert.Equal(2L, vm.Run("line"));
        Assert.Equal(['a', 'b', '\0', '\0'], new[] { 0L, 1L, 2L, -1L }.Select(i => (char)(long)vm.Run("unit", i)!));
        Assert.Equal(0L, vm.Run("line"));
        Assert.Equal(0L, vm.Run("unit", 0L));
        Assert.Equal(2L, vm.Run("line"));
        Assert.Equal((long)'é', vm.Run("unit", 1L));
        Assert.Equal(-1L, vm.Run("line")); // the end of the input
        Assert.Equal(0L, vm.Run("unit", 0L));
        Assert.Equal(-1L, vm.Run("line"));
    }

    [Fact]
    public void Arguments_are_counted_measured_and_read_a_unit_at_a_time()
    {
        var calls = new Calls().Add("count", "args.count").Add("length", "args.length", Int).Add("unit", "args.unit", Int, Int);
        var vm = calls.Vm(new InterpreterOptions { Arguments = ["x", "", "yz€"] });
        Assert.Equal(3L, vm.Run("count"));
        Assert.Equal([1L, 0L, 3L, 0L, 0L], new[] { 0L, 1L, 2L, 3L, -1L }.Select(i => vm.Run("length", i)));
        Assert.Equal((long)'x', vm.Run("unit", 0L, 0L));
        Assert.Equal((long)'z', vm.Run("unit", 2L, 1L));
        Assert.Equal((long)'€', vm.Run("unit", 2L, 2L));
        // Outside the arguments, or outside one: 0.
        Assert.Equal([0L, 0L, 0L, 0L, 0L], new[] { (0L, 1L), (0L, -1L), (1L, 0L), (3L, 0L), (-1L, 0L) }.Select(p => vm.Run("unit", p.Item1, p.Item2)));
        Assert.Equal(0L, calls.Vm().Run("count"));
    }

    // ── Math ───────────────────────────────────────────────────────

    [Fact]
    public void Math_functions_give_what_the_host_computes()
    {
        var unary = new (string Name, Func<double, double> Host)[]
        {
            ("sqrt", Math.Sqrt), ("sin", Math.Sin), ("cos", Math.Cos), ("tan", Math.Tan), ("asin", Math.Asin), ("acos", Math.Acos), ("atan", Math.Atan),
            ("exp", Math.Exp), ("log", Math.Log), ("log10", Math.Log10), ("floor", Math.Floor), ("ceil", Math.Ceiling),
        };
        var calls = new Calls().Add("atan2", "math.atan2", Real, Real).Add("pow", "math.pow", Real, Real).Add("bits", "f64.bits", Real).Add("from_bits", "f64.from_bits", Int);
        foreach (var (name, _) in unary)
            calls.Add(name, "math." + name, Real);
        var vm = calls.Vm();
        double[] samples = [0.0, -0.0, 0.5, -0.5, 1.0, 2.0, -2.5, 2.5, 100.0, 1e-9, double.PositiveInfinity, double.NegativeInfinity, double.NaN];
        foreach (var (name, host) in unary)
        {
            foreach (double x in samples)
                Assert.Equal(BitConverter.DoubleToInt64Bits(host(x)), BitConverter.DoubleToInt64Bits((double)vm.Run(name, x)!));
        }
        Assert.Equal(2.0, vm.Run("sqrt", 4.0));
        Assert.Equal(-3.0, vm.Run("floor", -2.5));
        Assert.Equal(-2.0, vm.Run("ceil", -2.5));
        Assert.Equal(1.0, vm.Run("exp", 0.0));
        foreach (double x in samples)
        {
            foreach (double y in samples)
            {
                Assert.Equal(BitConverter.DoubleToInt64Bits(Math.Atan2(x, y)), BitConverter.DoubleToInt64Bits((double)vm.Run("atan2", x, y)!));
                Assert.Equal(BitConverter.DoubleToInt64Bits(Math.Pow(x, y)), BitConverter.DoubleToInt64Bits((double)vm.Run("pow", x, y)!));
            }
        }
        // The arguments in their order: atan2(y, x), pow(base, exponent).
        Assert.Equal(Math.PI / 2, vm.Run("atan2", 1.0, 0.0));
        Assert.Equal(0.0, vm.Run("atan2", 0.0, 1.0));
        Assert.Equal(8.0, vm.Run("pow", 2.0, 3.0));
        Assert.Equal(9.0, vm.Run("pow", 3.0, 2.0));

        Assert.Equal(0x3FF8000000000000L, vm.Run("bits", 1.5));
        Assert.Equal(long.MinValue, vm.Run("bits", -0.0));
        Assert.Equal(-2.0, vm.Run("from_bits", unchecked((long)0xC000000000000000UL)));
        Assert.True(double.IsNaN((double)vm.Run("from_bits", 0x7FF0000000000001L)!));
    }

    [Fact]
    public void Text_is_parsed_to_the_bits_of_the_nearest_float()
    {
        var calls = new Calls();
        string[] texts = ["1.5", "-0", "1e308", "1e400", "0.1", "4.9e-324", "abc", "", "1,5", " 2 ", "0x10", "Infinity", "NaN"];
        for (int i = 0; i < texts.Length; i++)
            calls.Add($"parse{i}", "parse.f64", new Text(texts[i]));
        var vm = calls.Vm();
        long Parse(string text) => (long)vm.Run($"parse{Array.IndexOf(texts, text)}")!;
        Assert.Equal(BitConverter.DoubleToInt64Bits(1.5), Parse("1.5"));
        Assert.Equal(long.MinValue, Parse("-0"));
        Assert.Equal(BitConverter.DoubleToInt64Bits(1e308), Parse("1e308"));
        Assert.Equal(BitConverter.DoubleToInt64Bits(double.PositiveInfinity), Parse("1e400"));
        Assert.Equal(BitConverter.DoubleToInt64Bits(0.1), Parse("0.1"));
        Assert.Equal(1L, Parse("4.9e-324"));
        Assert.Equal(BitConverter.DoubleToInt64Bits(2.0), Parse(" 2 "));
        // What is not a number is NaN (the library checks the syntax first).
        foreach (string text in new[] { "abc", "", "1,5", "0x10" })
            Assert.True(double.IsNaN(BitConverter.Int64BitsToDouble(Parse(text))), text);
    }

    // ── Time and the collector ─────────────────────────────────────

    [Fact]
    public void Clocks_tell_the_time_of_the_host()
    {
        var vm = new Calls().Add("utc", "time.utc").Add("offset", "time.offset", Int).Add("precise", "time.precise").Add("now", "time.now").Add("sleep", "time.sleep", Int).Vm();
        long before = DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks;
        long utc = (long)vm.Run("utc")!;
        long after = DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks;
        Assert.InRange(utc, before, after);

        // The local zone's offset at a moment, in seconds east of UTC; moments outside the calendar are its ends.
        foreach (long seconds in new[] { 0L, 1_700_000_000L, 1_720_000_000L, -86_400L * 365 * 30 })
            Assert.Equal((long)TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime).TotalSeconds, vm.Run("offset", seconds));
        Assert.Equal((long)TimeZoneInfo.Local.GetUtcOffset(DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)).TotalSeconds, vm.Run("offset", long.MaxValue));
        Assert.Equal((long)TimeZoneInfo.Local.GetUtcOffset(DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc)).TotalSeconds, vm.Run("offset", long.MinValue));

        long start = (long)vm.Run("precise")!, startMs = (long)vm.Run("now")!;
        Assert.Null(vm.Run("sleep", 30L));
        long elapsed = (long)vm.Run("precise")! - start, elapsedMs = (long)vm.Run("now")! - startMs;
        Assert.InRange(elapsed, 20_000_000L, 5_000_000_000L);   // nanoseconds
        Assert.InRange(elapsedMs, 20L, 5_000L);                 // milliseconds
        // No wait for zero or less.
        start = (long)vm.Run("precise")!;
        vm.Run("sleep", 0L);
        vm.Run("sleep", -1000L);
        Assert.InRange((long)vm.Run("precise")! - start, 0L, 1_000_000_000L);
    }

    [Fact]
    public void A_custom_collector_is_ignored_and_the_collector_reports_its_work()
    {
        var vm = new Calls()
            .Add("custom", "gc.custom", new Given(IrType.U64), new Given(IrType.U64), new Given(IrType.U64))
            .Add("request", "gc.request").Add("collections", "gc.collections").Add("objects", "gc.objects").Vm();
        Assert.Null(vm.Run("custom", 1UL, 2UL, 3UL)); // the interpreter keeps its own heap
        Assert.Equal(0L, vm.Run("collections"));
        Assert.Equal(0L, vm.Run("objects"));
        Assert.Null(vm.Run("request"));
        Assert.Equal(0, vm.Heap.Live.Count());
    }

    // ── Native memory ──────────────────────────────────────────────

    /// <summary>fn compare(a: u8, b: u8, count: i64) -> i64 { p = mem.alloc(4); q = mem.alloc(4); *p = a; *q = b; r = mem.cmp(p, q, count); free both; r }</summary>
    private static IrFunction Compare()
    {
        var pointer = IrType.PtrMut(U8);
        var f = new FunctionBuilder("compare", I64) { Unsafe = true };
        int a = f.Argument(U8, "a"), b = f.Argument(U8, "b"), count = f.Argument(I64, "count");
        int p = f.Local(pointer, "p"), q = f.Local(pointer, "q"), unit = f.Local(Unit, "unit", mutable: true);
        f.Assign(p, new IntrinsicRvalue("mem.alloc", [Operand.Int(4, I64)]))
         .Assign(q, new IntrinsicRvalue("mem.alloc", [Operand.Int(4, I64)]))
         .Assign(new Place(p).Deref(), Copy(a))
         .Assign(new Place(q).Deref(), Copy(b))
         .Assign(FunctionBuilder.ReturnPlace, new IntrinsicRvalue("mem.cmp", [Copy(p), Copy(q), Copy(count)]))
         .Assign(unit, new IntrinsicRvalue("mem.free", [Copy(p)]))
         .Assign(unit, new IntrinsicRvalue("mem.free", [Copy(q)]))
         .Return();
        return f.Build();
    }

    /// <summary>fn copied(value: u8, count: i64) -> i64 { p = mem.alloc(4); q = mem.alloc(4); *p = value; mem.copy(q, p, count); r = *q; free both; r }</summary>
    private static IrFunction Copied()
    {
        var pointer = IrType.PtrMut(U8);
        var f = new FunctionBuilder("copied", I64) { Unsafe = true };
        int value = f.Argument(U8, "value"), count = f.Argument(I64, "count");
        int p = f.Local(pointer, "p"), q = f.Local(pointer, "q"), unit = f.Local(Unit, "unit", mutable: true);
        f.Assign(p, new IntrinsicRvalue("mem.alloc", [Operand.Int(4, I64)]))
         .Assign(q, new IntrinsicRvalue("mem.alloc", [Operand.Int(4, I64)]))
         .Assign(new Place(p).Deref(), Copy(value))
         .Assign(unit, new IntrinsicRvalue("mem.copy", [Copy(q), Copy(p), Copy(count)]))
         .Assign(FunctionBuilder.ReturnPlace, Rvalue.Cast(Copy(new Place(q).Deref()), I64))
         .Assign(unit, new IntrinsicRvalue("mem.free", [Copy(p)]))
         .Assign(unit, new IntrinsicRvalue("mem.free", [Copy(q)]))
         .Return();
        return f.Build();
    }

    [Fact]
    public void Native_memory_is_zeroed_copied_compared_and_freed()
    {
        var vm = new Calls().Add(Compare()).Add(Copied()).Vm();
        Assert.Equal(0L, vm.Run("compare", 1, 1, 4L));
        Assert.Equal(2L, vm.Run("compare", 5, 3, 4L));
        Assert.Equal(-2L, vm.Run("compare", 3, 5, 4L));
        Assert.Equal(-254L, vm.Run("compare", 1, 255, 1L)); // bytes compare unsigned
        Assert.Equal(0L, vm.Run("compare", 5, 3, 0L));      // nothing compared
        Assert.Equal(0L, vm.Run("compare", 5, 3, -1L));
        Assert.Equal(2L, vm.Run("compare", 5, 3, 100L));    // they differ before either block ends
        Assert.Equal(0, vm.Heap.Live.Count());

        Assert.Equal(7L, vm.Run("copied", 7, 4L));
        Assert.Equal(7L, vm.Run("copied", 7, 1L));
        Assert.Equal(0L, vm.Run("copied", 7, 0L)); // new memory is zeroed, and nothing was copied over it
        Assert.Equal(0, vm.Heap.Live.Count());

        // Equal as far as the blocks go, and asked to go on: reading past the end is an error, as a loop would find.
        Assert.Throws<VmException>(() => vm.Run("compare", 1, 1, 5L));
        Assert.Throws<VmException>(() => vm.Run("copied", 7, 5L));
    }

    [Fact]
    public void A_native_symbol_is_the_address_of_a_library_export()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "looks a symbol up in kernel32.dll");
        var vm = new Calls()
            .Add("found", "native.symbol", new Text("kernel32.dll"), new Text("GetCurrentProcessId"))
            .Add("missing", "native.symbol", new Text("kernel32.dll"), new Text("NoSuchExport"))
            .Vm();
        ulong address = (ulong)vm.Run("found")!;
        Assert.Equal((ulong)System.Runtime.InteropServices.NativeLibrary.GetExport(System.Runtime.InteropServices.NativeLibrary.Load("kernel32.dll"), "GetCurrentProcessId"), address);
        Assert.Equal("`NoSuchExport` not found in `kernel32.dll`", Assert.Throws<VmException>(() => vm.Run("missing")).Message);
    }

    // ── Files, folders, the environment and processes ──────────────

    /// <summary>fn byte_at(i: i64) -> i64 { let size = file.read(path); let buffer = box [u8; size]; file.take(&amp;mut buffer); buffer[i] } (-1 when the file cannot be read)</summary>
    private static IrFunction ByteAt(int path, long capacity)
    {
        var f = new FunctionBuilder("byte_at", I64);
        int i = f.Argument(I64, "i");
        int text = f.Local(IrType.Ref(IrType.ArrayOf(IrType.U16)), "text");
        int size = f.Local(I64, "size"), buffer = f.Local(IrType.Box(IrType.ArrayOf(U8)), "buffer", mutable: true), view = f.Local(MutableBytes, "view");
        int unit = f.Local(Unit, "unit"), index = f.Local(IrType.U64, "index");
        f.Assign(text, Rvalue.Static(path))
         .Assign(size, new IntrinsicRvalue("file.read", [Copy(text)]))
         .Assign(buffer, Rvalue.NewArray(AllocKind.Box, U8, Operand.Int(capacity, I64)))
         .Assign(view, Rvalue.RefMut(new Place(buffer).Deref()))
         .Assign(unit, new IntrinsicRvalue("file.take", [Move(view)]))
         .Assign(index, Rvalue.Cast(Copy(i), IrType.U64))
         .Assign(FunctionBuilder.ReturnPlace, Rvalue.Cast(Copy(new Place(buffer).Deref().Index(index)), I64))
         .Return();
        return f.Build();
    }

    [Fact]
    public void Files_and_folders_are_written_read_listed_and_deleted()
    {
        string folder = TestEnvironment.TempFolder("intrinsics");
        string file = Path.Combine(folder, "data.bin"), sub = Path.Combine(folder, "sub"), missing = Path.Combine(folder, "missing"), nested = Path.Combine(missing, "deep", "x.bin");
        var calls = new Calls()
            .Add("write", "file.write", new Text(file), new Utf8("abc"), Int)
            .Add("write_more", "file.write", new Text(file), new Utf8("dé"), Int)
            .Add("write_empty", "file.write", new Text(file), new Utf8(""), Int)
            .Add("write_folder", "file.write", new Text(folder), new Utf8("abc"), Int)
            .Add("write_nested", "file.write", new Text(nested), new Utf8("abc"), Int)
            .Add("read", "file.read", new Text(file))
            .Add("read_missing", "file.read", new Text(missing))
            .Add("read_folder", "file.read", new Text(folder))
            .Add("kind_file", "file.kind", new Text(file)).Add("kind_folder", "file.kind", new Text(folder)).Add("kind_missing", "file.kind", new Text(missing))
            .Add("time_file", "file.time", new Text(file)).Add("time_folder", "file.time", new Text(folder)).Add("time_missing", "file.time", new Text(missing))
            .Add("create", "dir.create", new Text(sub))
            .Add("create_over_file", "dir.create", new Text(file))
            .Add("list", "dir.list", new Text(folder)).Add("list_missing", "dir.list", new Text(missing)).Add("list_file", "dir.list", new Text(file))
            .Add("entry_length", "dir.length", Int).Add("entry_unit", "dir.unit", Int, Int)
            .Add("delete_file", "file.delete", new Text(file)).Add("delete_sub", "file.delete", new Text(sub)).Add("delete_missing", "file.delete", new Text(missing))
            .Add("delete_folder", "file.delete", new Text(folder));
        calls.Add(ByteAt(calls.Data(new Text(file)), 8));
        var vm = calls.Vm();
        string Entry(long index) => new([.. Enumerable.Range(0, (int)(long)vm.Run("entry_length", index)!).Select(at => (char)(long)vm.Run("entry_unit", index, (long)at)!)]);

        Assert.Equal(0L, vm.Run("kind_file"));
        Assert.Equal(-1L, vm.Run("read"));
        Assert.Equal(0L, vm.Run("byte_at", 0L)); // nothing read: nothing taken, the buffer stays zeroed

        // Write (0: a new file, anything else: append) and read back.
        Assert.Equal(0L, vm.Run("write", 0L));
        Assert.Equal("abc", File.ReadAllText(file));
        Assert.Equal(3L, vm.Run("read"));
        Assert.Equal(['a', 'b', 'c', '\0'], new[] { 0L, 1L, 2L, 3L }.Select(i => (char)(long)vm.Run("byte_at", i)!));
        Assert.Equal(0L, vm.Run("write_more", 1L));
        Assert.Equal("abcdé", File.ReadAllText(file));
        Assert.Equal(6L, vm.Run("read"));
        Assert.Equal(0xA9L, vm.Run("byte_at", 5L));
        Assert.Equal(0L, vm.Run("write", 0L));
        Assert.Equal("abc", File.ReadAllText(file));
        Assert.Equal(0L, vm.Run("write_empty", 7L));
        Assert.Equal("abc", File.ReadAllText(file));
        // What cannot be written or read is -1.
        Assert.Equal(-1L, vm.Run("write_folder", 0L));
        Assert.Equal(-1L, vm.Run("write_nested", 0L));
        Assert.Equal(-1L, vm.Run("read_missing"));
        Assert.Equal(-1L, vm.Run("read_folder"));
        Assert.Equal((long)'a', vm.Run("byte_at", 0L)); // (the file is read again)

        // Kinds and times.
        Assert.Equal([1L, 2L, 0L], new[] { "kind_file", "kind_folder", "kind_missing" }.Select(k => vm.Run(k)));
        Assert.Equal(new DateTimeOffset(File.GetLastWriteTimeUtc(file)).ToUnixTimeMilliseconds(), vm.Run("time_file"));
        Assert.Equal(new DateTimeOffset(Directory.GetLastWriteTimeUtc(folder)).ToUnixTimeMilliseconds(), vm.Run("time_folder"));
        Assert.Equal(-1L, vm.Run("time_missing"));
        Assert.InRange((long)vm.Run("time_file")!, DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds(), DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeMilliseconds());

        // Folders: created (again is fine), listed in ordinal order.
        Assert.Equal(0L, vm.Run("entry_length", 0L)); // nothing listed yet
        Assert.Equal(0L, vm.Run("create"));
        Assert.Equal(0L, vm.Run("create"));
        Assert.True(Directory.Exists(sub));
        Assert.Equal(-1L, vm.Run("create_over_file"));
        File.WriteAllText(Path.Combine(folder, "Zed.txt"), "");
        Assert.Equal(3L, vm.Run("list"));
        Assert.Equal(["Zed.txt", "data.bin", "sub"], new[] { 0L, 1L, 2L }.Select(Entry));
        Assert.Equal(0L, vm.Run("entry_length", 3L));
        Assert.Equal(0L, vm.Run("entry_length", -1L));
        Assert.Equal([0L, 0L, 0L, 0L], new[] { (0L, 7L), (0L, -1L), (3L, 0L), (-1L, 0L) }.Select(p => vm.Run("entry_unit", p.Item1, p.Item2)));
        // A folder that cannot be listed: -1, and no entries left from before.
        Assert.Equal(-1L, vm.Run("list_missing"));
        Assert.Equal(0L, vm.Run("entry_length", 0L));
        Assert.Equal(3L, vm.Run("list"));
        Assert.Equal(-1L, vm.Run("list_file"));

        // Deleting: a file, an empty folder; not a missing path, not a folder with things in it.
        Assert.Equal(-1L, vm.Run("delete_folder"));
        Assert.Equal(0L, vm.Run("delete_file"));
        Assert.False(File.Exists(file));
        Assert.Equal(-1L, vm.Run("delete_file"));
        Assert.Equal(0L, vm.Run("delete_sub"));
        Assert.False(Directory.Exists(sub));
        Assert.Equal(-1L, vm.Run("delete_missing"));
        File.Delete(Path.Combine(folder, "Zed.txt"));
        Assert.Equal(0L, vm.Run("delete_folder"));
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void Environment_variables_are_read_a_unit_at_a_time()
    {
        string name = "LARVA_TEST_" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var vm = new Calls().Add("get", "env.get", new Text(name)).Add("unit", "env.unit", Int).Vm();
        Assert.Equal(0L, vm.Run("unit", 0L));
        Assert.Equal(-1L, vm.Run("get"));
        Assert.Equal(0L, vm.Run("unit", 0L));
        Environment.SetEnvironmentVariable(name, "hí€");
        try
        {
            Assert.Equal(3L, vm.Run("get"));
            Assert.Equal(['h', 'í', '€', '\0', '\0'], new[] { 0L, 1L, 2L, 3L, -1L }.Select(i => (char)(long)vm.Run("unit", i)!));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
        Assert.Equal(-1L, vm.Run("get"));
        Assert.Equal(0L, vm.Run("unit", 0L));
    }

    [Fact]
    public void A_command_runs_in_the_shell_and_gives_its_exit_code()
    {
        var output = new StringWriter();
        var vm = new Calls()
            .Add("three", "process.run", new Text("exit 3"))
            .Add("zero", "process.run", new Text("exit 0"))
            .Add("unknown", "process.run", new Text("larva-no-such-command-" + Guid.NewGuid().ToString("N") + (OperatingSystem.IsWindows() ? " 2>nul" : " 2>/dev/null")))
            .Vm(new InterpreterOptions { Output = output });
        Assert.Equal(3L, vm.Run("three"));
        Assert.Equal(0L, vm.Run("zero"));
        Assert.NotEqual(0L, vm.Run("unknown")); // the shell's own code for a command it cannot find
        Assert.Equal("", output.ToString());
    }

    // ── Streams ────────────────────────────────────────────────────

    /// <summary>
    /// fn read_at(handle: i64, offset: i64, count: i64, i: i64) -> i64 { let buffer = box [u8; 8]; let n = stream.read(handle, &amp;mut buffer, offset, count); if i &lt; 0 { n } else { buffer[i] } }
    /// </summary>
    private static IrFunction ReadAt()
    {
        var f = new FunctionBuilder("read_at", I64);
        int handle = f.Argument(I64, "handle"), offset = f.Argument(I64, "offset"), count = f.Argument(I64, "count"), i = f.Argument(I64, "i");
        int buffer = f.Local(IrType.Box(IrType.ArrayOf(U8)), "buffer", mutable: true), view = f.Local(MutableBytes, "view");
        int n = f.Local(I64, "n"), index = f.Local(IrType.U64, "index"), negative = f.Local(IrType.Bool, "negative");
        int count_ = f.NewBlock(), element = f.NewBlock();
        f.Assign(buffer, Rvalue.NewArray(AllocKind.Box, U8, Operand.Int(8, I64)))
         .Assign(view, Rvalue.RefMut(new Place(buffer).Deref()))
         .Assign(n, new IntrinsicRvalue("stream.read", [Copy(handle), Move(view), Copy(offset), Copy(count)]))
         .Assign(negative, Rvalue.Binary(BinaryOp.Lt, Copy(i), Operand.Int(0, I64)))
         .If(Copy(negative), count_, element);
        f.At(count_).Assign(FunctionBuilder.ReturnPlace, Copy(n)).Return();
        f.At(element).Assign(index, Rvalue.Cast(Copy(i), IrType.U64))
         .Assign(FunctionBuilder.ReturnPlace, Rvalue.Cast(Copy(new Place(buffer).Deref().Index(index)), I64)).Return();
        return f.Build();
    }

    [Fact]
    public void Streams_open_write_seek_read_and_close_files_by_handle()
    {
        const long Read = 1, Write = 2, Create = 4, Truncate = 8, Append = 16, New = 32;
        string folder = TestEnvironment.TempFolder("intrinsics");
        string file = Path.Combine(folder, "stream.bin");
        var output = new StringWriter();
        var vm = new Calls()
            .Add("open", "stream.open", new Text(file), Int)
            .Add("open_folder", "stream.open", new Text(folder), Int)
            .Add("write", "stream.write", Int, new Utf8("hello, world"), Int, Int)
            .Add("seek", "stream.seek", Int, Int, Int)
            .Add("length", "stream.length", Int)
            .Add("flush", "stream.flush", Int)
            .Add("close", "stream.close", Int)
            .Add(ReadAt())
            .Vm(new InterpreterOptions { Output = output, Input = new StringReader("hi\nthere") });

        // A file that is not there opens only with `create`.
        Assert.Equal(-1L, vm.Run("open", Read));
        Assert.Equal(-1L, vm.Run("open", Write));
        Assert.Equal(-1L, vm.Run("open_folder", Read));
        long handle = (long)vm.Run("open", Read | Write | Create)!;
        Assert.Equal(3L, handle); // 0, 1 and 2 are the standard streams
        Assert.Equal(-1L, vm.Run("open", Write | Create | New)); // only a new file: it exists now

        // Write a range of the bytes; a range outside them is refused.
        Assert.Equal(5L, vm.Run("write", handle, 0L, 5L));
        Assert.Equal(7L, vm.Run("write", handle, 5L, 7L));
        Assert.Equal(0L, vm.Run("write", handle, 12L, 0L));
        Assert.Equal([-1L, -1L, -1L, -1L], new[] { (0L, 13L), (12L, 1L), (-1L, 2L), (2L, -1L) }.Select(r => vm.Run("write", handle, r.Item1, r.Item2)));
        Assert.Equal(0L, vm.Run("flush", handle));
        Assert.Equal(12L, vm.Run("length", handle));
        Assert.Equal("hello, world", Encoding.UTF8.GetString(ReadShared(file)));

        // Seek from the start (0), the position (1) and the end (2); read into a range of the buffer.
        Assert.Equal(7L, vm.Run("seek", handle, 7L, 0L));
        Assert.Equal(3L, vm.Run("read_at", handle, 2L, 3L, -1L)); // "wor" into buffer[2..5]
        Assert.Equal(10L, vm.Run("seek", handle, 0L, 1L));
        Assert.Equal(8L, vm.Run("seek", handle, -2L, 1L));
        Assert.Equal(['\0', 'o', 'r', 'l', 'd', '\0'], new[] { 0L, 1L, 2L, 3L, 4L, 5L }.Select(i => { vm.Run("seek", handle, 8L, 0L); return (char)(long)vm.Run("read_at", handle, 1L, 7L, i)!; }));
        Assert.Equal(11L, vm.Run("seek", handle, -1L, 2L));
        Assert.Equal(1L, vm.Run("read_at", handle, 0L, 8L, -1L));
        Assert.Equal(0L, vm.Run("read_at", handle, 0L, 8L, -1L)); // the end
        Assert.Equal([-1L, -1L, -1L, -1L], new[] { (0L, 9L), (8L, 1L), (-1L, 1L), (0L, -1L) }.Select(r => vm.Run("read_at", handle, r.Item1, r.Item2, -1L)));
        Assert.Equal(-1L, vm.Run("seek", handle, -100L, 0L)); // before the start

        // A second handle on the same file; closed handles and handles never opened are refused.
        long second = (long)vm.Run("open", Read)!;
        Assert.Equal(4L, second);
        Assert.Equal(-1L, vm.Run("write", second, 0L, 5L)); // opened to read
        Assert.Equal(5L, vm.Run("read_at", second, 0L, 5L, -1L));
        Assert.Equal(0L, vm.Run("close", second));
        Assert.Equal(-1L, vm.Run("close", second));
        Assert.Equal([-1L, -1L, -1L, -1L, -1L], new[] { vm.Run("length", second), vm.Run("flush", second), vm.Run("seek", second, 0L, 0L), vm.Run("write", second, 0L, 1L), vm.Run("read_at", second, 0L, 1L, -1L) });
        Assert.Equal(0L, vm.Run("close", handle));

        // Append writes at the end; truncate empties.
        long appending = (long)vm.Run("open", Append)!;
        Assert.Equal(2L, vm.Run("write", appending, 0L, 2L));
        Assert.Equal(0L, vm.Run("close", appending));
        Assert.Equal("hello, worldhe", File.ReadAllText(file));
        long truncating = (long)vm.Run("open", Write | Truncate)!;
        Assert.Equal(0L, vm.Run("length", truncating));
        Assert.Equal(0L, vm.Run("close", truncating));
        Assert.Equal("", File.ReadAllText(file));

        // The standard streams: 1 is the interpreter's output, 0 its input (a line at a time); they do not close, seek or measure.
        Assert.Equal(5L, vm.Run("write", 1L, 7L, 5L));
        Assert.Equal(0L, vm.Run("flush", 1L));
        Assert.Equal("world", output.ToString());
        Assert.Equal(3L, vm.Run("read_at", 0L, 0L, 8L, -1L)); // "hi\n"
        Assert.Equal(5L, vm.Run("read_at", 0L, 0L, 8L, -1L)); // "there"
        Assert.Equal(0L, vm.Run("read_at", 0L, 0L, 8L, -1L));
        Assert.Equal(0L, vm.Run("flush", 0L));
        Assert.Equal([0L, 0L, 0L], new[] { 0L, 1L, 2L }.Select(h => vm.Run("close", h)));
        Assert.Equal([-1L, -1L], new[] { vm.Run("seek", 1L, 0L, 0L), vm.Run("length", 0L) });
        Directory.Delete(folder, recursive: true);
    }

    private static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
