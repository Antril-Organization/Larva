using System.Numerics;
using Larva.IR;
using Larva.Native;
using Larva.Runtime.Vm;
using Larva.X64;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// The in-process runtime behind compiled code (what the x64 back end and the JIT call for an intrinsic): one small
/// function per call, compiled by the x64 back end and run here, its answer compared with the host's and with the VM's.
/// Math, time, the console and the command line, printing, folders, files and processes.
/// </summary>
public sealed unsafe class NativeRuntimeTests : CheckedTest
{
    private static readonly IrType Unit = IrType.Unit, I64 = IrType.I64, F64 = IrType.F64;

    private readonly List<StaticData> data = [];
    private readonly List<IrFunction> functions = [];
    private readonly string folder = TestEnvironment.TempFolder("native");

    public override void Dispose()
    {
        if (OperatingSystem.IsWindows()) // the in-process runtime is Windows only
        {
            NativeRuntime.Output = null;
            NativeRuntime.Input = null;
            NativeRuntime.Arguments = [];
        }
        try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
        base.Dispose();
    }

    /// <summary><c>fn name(given…) -> result { intrinsic(given…, texts…) }</c>: an argument is a parameter (a type) or a <c>str</c> constant (a string).</summary>
    private void Add(string name, string intrinsic, params object[] arguments)
    {
        var info = Intrinsics.Find(intrinsic) ?? throw new ArgumentException(intrinsic);
        var f = new FunctionBuilder(name, info.Result);
        var operands = new Operand[arguments.Length];
        for (int a = 0; a < arguments.Length; a++)
        {
            if (arguments[a] is IrType type)
                operands[a] = Copy(f.Argument(type));
        }
        for (int a = 0; a < arguments.Length; a++)
        {
            if (arguments[a] is not string text)
                continue;
            data.Add(new StaticData(IrType.U16, [.. text.Select(c => (BigInteger)c)]));
            int local = f.Local(info.Parameters[a]);
            f.Assign(local, Rvalue.Static(data.Count - 1));
            operands[a] = Copy(local);
        }
        if (info.Result.IsUnit)
            f.Assign(f.Temp(Unit), new IntrinsicRvalue(intrinsic, operands)).Return();
        else
            f.Assign(FunctionBuilder.ReturnPlace, new IntrinsicRvalue(intrinsic, operands)).Return();
        functions.Add(f.Build());
    }

    private IrModule Module() => new([], [.. functions]) { Data = [.. data] };

    private X64Image Load()
    {
        InProcess.RequireWindows();
        NativeRuntime.Reset();
        var result = X64Backend.Compile(Module());
        if (!result.Success)
            throw new InvalidOperationException(result.ToString());
        Assert.Empty(result.Skipped);
        return result.Program!.Load();
    }

    private Interpreter Vm(InterpreterOptions? options = null) => new(Compiler.Compile(Module(), new CompilationOptions { Entry = "" }).Il!, options: options);

    [Fact]
    public void Math_functions_are_the_hosts()
    {
        var unary = new (string Name, Func<double, double> Host)[]
        {
            ("sqrt", Math.Sqrt), ("sin", Math.Sin), ("cos", Math.Cos), ("tan", Math.Tan), ("asin", Math.Asin), ("acos", Math.Acos), ("atan", Math.Atan),
            ("exp", Math.Exp), ("log", Math.Log), ("log10", Math.Log10), ("floor", Math.Floor), ("ceil", Math.Ceiling),
        };
        foreach (var (name, _) in unary)
            Add(name, "math." + name, F64);
        Add("atan2", "math.atan2", F64, F64);
        Add("pow", "math.pow", F64, F64);
        using var image = Load();
        var vm = Vm();
        double[] samples = [0.0, -0.0, 0.5, -0.5, 1.0, 2.0, -2.5, 100.0, 1e-9, double.PositiveInfinity, double.NegativeInfinity, double.NaN];
        int wrong = 0;
        string first = "";
        foreach (var (name, host) in unary)
        {
            var function = (delegate* unmanaged<double, double>)image.Address(name);
            foreach (double x in samples)
            {
                long got = BitConverter.DoubleToInt64Bits(function(x));
                if ((got != BitConverter.DoubleToInt64Bits(host(x)) || got != BitConverter.DoubleToInt64Bits((double)vm.Run(name, x)!)) && wrong++ == 0)
                    first = $"{name}({x}) = {function(x)}, the host {host(x)}";
            }
        }
        foreach (var (name, host) in new (string, Func<double, double, double>)[] { ("atan2", Math.Atan2), ("pow", Math.Pow) })
        {
            var function = (delegate* unmanaged<double, double, double>)image.Address(name);
            foreach (double x in samples)
            {
                foreach (double y in samples)
                {
                    long got = BitConverter.DoubleToInt64Bits(function(x, y));
                    if ((got != BitConverter.DoubleToInt64Bits(host(x, y)) || got != BitConverter.DoubleToInt64Bits((double)vm.Run(name, x, y)!)) && wrong++ == 0)
                        first = $"{name}({x}, {y}) = {function(x, y)}, the host {host(x, y)}";
                }
            }
        }
        Check("every function gives what the host and the VM give, bit for bit", wrong == 0, $"{wrong} differ; {first}");
    }

    [Fact]
    public void Time_is_the_systems()
    {
        Add("utc", "time.utc");
        Add("offset", "time.offset", I64);
        Add("now", "time.now");
        Add("precise", "time.precise");
        using var image = Load();
        var vm = Vm();
        long before = DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks;
        long utc = ((delegate* unmanaged<long>)image.Address("utc"))();
        long after = DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks;
        Check("time.utc is the ticks since 1970", utc >= before && utc <= after, $"{before} {utc} {after}");
        var offset = (delegate* unmanaged<long, long>)image.Address("offset");
        foreach (long seconds in new[] { 0L, 1_700_000_000, 1_720_000_000, -1_000_000_000, long.MaxValue, long.MinValue })
        {
            long max = (DateTime.MaxValue.Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerSecond, min = (DateTime.MinValue.Ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerSecond;
            long expected = (long)TimeZoneInfo.Local.GetUtcOffset(DateTime.UnixEpoch.AddSeconds(Math.Clamp(seconds, min, max))).TotalSeconds;
            Check($"time.offset({seconds}) is the local zone's offset then (clamped to the calendar)", offset(seconds) == expected && System.Convert.ToInt64(vm.Run("offset", seconds)) == expected,
                $"{offset(seconds)}, the host {expected}, the VM {vm.Run("offset", seconds)}");
        }
        long now = ((delegate* unmanaged<long>)image.Address("now"))(), precise = ((delegate* unmanaged<long>)image.Address("precise"))();
        Check("time.now and time.precise do not go back", ((delegate* unmanaged<long>)image.Address("now"))() >= now && ((delegate* unmanaged<long>)image.Address("precise"))() >= precise);
    }

    [Fact]
    public void The_console_and_the_command_line()
    {
        Add("line", "read.line");
        Add("unit", "read.unit", I64);
        Add("count", "args.count");
        Add("length", "args.length", I64);
        Add("argument", "args.unit", I64, I64);
        Add("real", "print.f64", F64);
        Add("text", "print.str", "Larva ñ €");
        Add("end", "print.line");
        using var image = Load();
        var line = (delegate* unmanaged<long>)image.Address("line");
        var unit = (delegate* unmanaged<long, long>)image.Address("unit");
        Check("no line read yet: unit 0 is 0", unit(0) == 0);
        NativeRuntime.Input = new StringReader("héllo\n\nlast");
        Check("the first line has 5 units", line() == 5);
        Check("its units: h é o, and 0 outside", unit(0) == 'h' && unit(1) == 'é' && unit(4) == 'o' && unit(5) == 0 && unit(-1) == 0, $"{unit(0)} {unit(1)} {unit(4)} {unit(5)} {unit(-1)}");
        Check("an empty line has 0, the last 4, the end -1", line() == 0 && line() == 4 && line() == -1 && unit(0) == 0);

        NativeRuntime.Arguments = ["x", "", "yz€"];
        var length = (delegate* unmanaged<long, long>)image.Address("length");
        var argument = (delegate* unmanaged<long, long, long>)image.Address("argument");
        var vm = Vm(new InterpreterOptions { Arguments = ["x", "", "yz€"] });
        Check("3 arguments", ((delegate* unmanaged<long>)image.Address("count"))() == 3);
        foreach (long i in new[] { -1L, 0, 1, 2, 3 })
        {
            Check($"args.length({i}) as in the VM", length(i) == System.Convert.ToInt64(vm.Run("length", i)), length(i).ToString());
            foreach (long j in new[] { -1L, 0, 1, 2, 3 })
                Check($"args.unit({i}, {j}) as in the VM", argument(i, j) == System.Convert.ToInt64(vm.Run("argument", i, j)), argument(i, j).ToString());
        }
        Check("the third argument's last unit is €", argument(2, 2) == '€');

        double[] values = [0.0, -0.0, 1.0, -2.5, 0.1, 1e21, 1e-7, 123456789.125, 1.0 / 3, double.PositiveInfinity, double.NegativeInfinity, double.NaN, 5e-324, double.MaxValue];
        var written = new StringWriter();
        NativeRuntime.Output = written;
        foreach (double value in values)
        {
            ((delegate* unmanaged<double, void>)image.Address("real"))(value);
            ((delegate* unmanaged<void>)image.Address("end"))();
        }
        ((delegate* unmanaged<void>)image.Address("text"))();
        NativeRuntime.Output = null;
        var expected = new StringWriter();
        var printing = Vm(new InterpreterOptions { Output = expected });
        foreach (double value in values)
        {
            printing.Run("real", value);
            printing.Run("end");
        }
        printing.Run("text");
        Check("floats and text are printed as the VM prints them", written.ToString() == expected.ToString(), $"{written}\nthe VM:\n{expected}");
        Check("15 digits, e+NN exponents, inf and nan, then the text", written.ToString().Contains("0.333333333333333\n") && written.ToString().Contains("1e+21\n") && written.ToString().Contains("-inf\nnan\n")
            && written.ToString().EndsWith("Larva ñ €"), written.ToString());
    }

    [Fact]
    public void Folders_files_and_processes()
    {
        string listed = Path.Combine(folder, "listed"), empty = Path.Combine(folder, "empty"), missing = Path.Combine(folder, "missing"), file = Path.Combine(listed, "b.txt");
        Directory.CreateDirectory(Path.Combine(listed, "sub"));
        Directory.CreateDirectory(empty);
        File.WriteAllText(file, "b");
        File.WriteAllText(Path.Combine(listed, "a ñ.txt"), "a");
        Add("list", "dir.list", listed);
        Add("list_missing", "dir.list", missing);
        Add("entry_length", "dir.length", I64);
        Add("entry_unit", "dir.unit", I64, I64);
        Add("time", "file.time", file);
        Add("time_folder", "file.time", listed);
        Add("time_missing", "file.time", missing);
        Add("kind_missing", "file.kind", missing);
        Add("read_missing", "file.read", missing);
        Add("delete_folder", "file.delete", empty);
        Add("delete_missing", "file.delete", missing);
        Add("delete_full", "file.delete", listed);
        Add("create_under_file", "dir.create", Path.Combine(file, "under"));
        Add("run", "process.run", "exit 3");
        Add("run_nothing", "process.run", "larva-no-such-command-here 2>nul");
        Add("flush", "stream.flush", I64);
        Add("close", "stream.close", I64);
        using var image = Load();
        var vm = Vm();
        long Call(string name) => ((delegate* unmanaged<long>)image.Address(name))();
        var entryLength = (delegate* unmanaged<long, long>)image.Address("entry_length");
        var entryUnit = (delegate* unmanaged<long, long, long>)image.Address("entry_unit");

        Check("a missing folder lists as -1, and leaves no entries", Call("list_missing") == -1 && entryLength(0) == 0 && entryUnit(0, 0) == 0);
        Check("3 entries", Call("list") == 3);
        string[] names = ["a ñ.txt", "b.txt", "sub"];
        var read = Enumerable.Range(0, 3).Select(i => new string([.. Enumerable.Range(0, (int)entryLength(i)).Select(j => (char)entryUnit(i, j))])).ToArray();
        Check("their names, in ordinal order", read.SequenceEqual(names), string.Join("|", read));
        Check("outside the entries, or outside a name: 0", entryLength(3) == 0 && entryLength(-1) == 0 && entryUnit(3, 0) == 0 && entryUnit(0, 99) == 0 && entryUnit(0, -1) == 0);
        Check("the VM lists the same", System.Convert.ToInt64(vm.Run("list")) == 3 && System.Convert.ToInt64(vm.Run("entry_length", 0L)) == names[0].Length && System.Convert.ToInt64(vm.Run("entry_unit", 0L, 2L)) == 'ñ');

        long stamp = new DateTimeOffset(File.GetLastWriteTimeUtc(file)).ToUnixTimeMilliseconds();
        Check("file.time is the last write in milliseconds, of a file or a folder; -1 for neither", Call("time") == stamp && Call("time_folder") > 0 && Call("time_missing") == System.Convert.ToInt64(vm.Run("time_missing")),
            $"{Call("time")} {stamp} {Call("time_missing")}");
        Check("the VM gives the same time", System.Convert.ToInt64(vm.Run("time")) == stamp);
        Check("a missing path: kind, read and delete as in the VM", Call("kind_missing") == System.Convert.ToInt64(vm.Run("kind_missing")) && Call("read_missing") == System.Convert.ToInt64(vm.Run("read_missing"))
            && Call("delete_missing") == System.Convert.ToInt64(vm.Run("delete_missing")), $"{Call("kind_missing")} {Call("read_missing")} {Call("delete_missing")}");
        Check("reading a missing file is -1", Call("read_missing") == -1);
        long vmFull = System.Convert.ToInt64(vm.Run("delete_full"));
        Check("a folder with entries is not deleted", Call("delete_full") == vmFull && vmFull != 0 && Directory.Exists(listed), $"{vmFull}");
        Check("an empty folder is deleted", Call("delete_folder") == 0 && !Directory.Exists(empty));
        Check("a folder cannot be made under a file", Call("create_under_file") == System.Convert.ToInt64(vm.Run("create_under_file")) && Call("create_under_file") != 0, Call("create_under_file").ToString());

        Assert.SkipUnless(OperatingSystem.IsWindows(), "the command lines are cmd's");
        Check("process.run gives the command's exit code", Call("run") == 3 && System.Convert.ToInt64(vm.Run("run")) == 3, Call("run").ToString());
        Check("a command that does not exist gives the shell's error code", Call("run_nothing") == System.Convert.ToInt64(vm.Run("run_nothing")) && Call("run_nothing") != 0, Call("run_nothing").ToString());
        var flush = (delegate* unmanaged<long, long>)image.Address("flush");
        var close = (delegate* unmanaged<long, long>)image.Address("close");
        Check("flushing or closing a stream that is not open fails as in the VM", flush(987654) == System.Convert.ToInt64(vm.Run("flush", 987654L)) && close(987654) == System.Convert.ToInt64(vm.Run("close", 987654L)),
            $"{flush(987654)} {close(987654)}");
    }
}
