using System.Numerics;
using Larva.IR;
using Larva.IR.Reflection;
using Larva.Runtime;
using Larva.Runtime.Vm;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// Reflection at run time, value by value: every kind of field read and written through a borrow (which .NET values
/// each takes and gives, and the ones refused), arguments of every class in a reflective call run on the interpreter,
/// and what a type or a method answers when asked for what it is not.
/// </summary>
public sealed class ReflectionValueTests
{
    private static readonly IrType Unit = IrType.Unit, I32 = IrType.I32, I64 = IrType.I64;
    private const int PointId = 0, AllId = 1, PairId = 2, QuietId = 3;
    private static readonly IrType Point = IrType.Struct(PointId);

    private static readonly StructDef[] Structs =
    [
        new("Point", I32, I32) { FieldNames = ["x", "y"], Reflect = ReflectionLevel.Full },
        new("All", IrType.Bool, IrType.I8, IrType.I16, IrType.U16, IrType.F16, IrType.F32, IrType.F64, IrType.U8, IrType.U32, I64, IrType.U64,
            IrType.U128, IrType.I128, IrType.F128, IrType.PtrMut(IrType.U8), new OptionalType(IrType.Gc(IrType.Struct(PointId))), IrType.Struct(PointId),
            new FixedArrayType(IrType.U8, 4), I32)
        {
            FieldNames = ["flag", "tiny", "small", "word", "half", "single", "double", "byte", "wide", "long", "unsigned", "huge", "signed", "quad", "pointer", "maybe", "inner", "table", "whole"],
            Reflect = ReflectionLevel.Full,
        },
        new("Pair", IrType.Param(0), IrType.Param(1)) { FieldNames = ["first", "second"], Generics = [new GenericParam("A"), new GenericParam("B")], Reflect = ReflectionLevel.Full },
        new("Quiet", IrType.Param(0)) { FieldNames = ["value"], Generics = [new GenericParam("T")], Reflect = ReflectionLevel.Layout },
    ];

    private static IrFunction[] Functions()
    {
        // #[reflect(full)] fn narrow(a: i8, b: i16, c: u8) -> i64 { a as i64 * 10000 + b as i64 + c as i64 }
        var narrow = new FunctionBuilder("narrow", I64) { Reflect = ReflectionLevel.Full };
        int a = narrow.Argument(IrType.I8, "a"), b = narrow.Argument(IrType.I16, "b"), c = narrow.Argument(IrType.U8, "c");
        int wa = narrow.Local(I64, "wa", mutable: true), wb = narrow.Local(I64), wc = narrow.Local(I64);
        narrow.Assign(wa, Rvalue.Cast(Copy(a), I64)).Assign(wa, Rvalue.Binary(BinaryOp.Mul, Copy(wa), Int(10000, I64)))
              .Assign(wb, Rvalue.Cast(Copy(b), I64)).Assign(wc, Rvalue.Cast(Copy(c), I64))
              .Assign(wa, Rvalue.Binary(BinaryOp.Add, Copy(wa), Copy(wb))).Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(wa), Copy(wc))).Return();

        // #[reflect(full)] fn remember(n: i32) { last = n }
        var remember = new FunctionBuilder("remember", Unit) { Reflect = ReflectionLevel.Full };
        int n = remember.Argument(I32, "n");
        remember.StoreGlobal(0, Copy(n)).Return();

        // #[reflect(full)] fn last() -> i32 { last }
        var last = new FunctionBuilder("last", I32) { Reflect = ReflectionLevel.Full };
        last.Assign(FunctionBuilder.ReturnPlace, Rvalue.ReadGlobal(0)).Return();

        // #[reflect(full)] fn refuse(n: i32) -> i32 { throw n }
        var refuse = new FunctionBuilder("refuse", I32) { Reflect = ReflectionLevel.Full };
        n = refuse.Argument(I32, "n");
        refuse.Throw(Copy(n));

        // #[reflect(full)] fn sum(p: Point) -> i32 { p.x + p.y }
        var sum = new FunctionBuilder("sum", I32) { Reflect = ReflectionLevel.Full };
        int p = sum.Argument(Point, "p");
        sum.Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(new Place(p).Field(0)), Copy(new Place(p).Field(1)))).Return();

        // #[reflect(full)] fn twice(v: i128) -> i128 { v + v }
        var twice = new FunctionBuilder("twice", IrType.I128) { Reflect = ReflectionLevel.Full };
        int v = twice.Argument(IrType.I128, "v");
        twice.Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(v), Copy(v))).Return();

        // #[reflect(full)] fn identity<T>(x: T) -> T
        var identity = new FunctionBuilder("identity", IrType.Param(0)) { Reflect = ReflectionLevel.Full };
        int x = identity.Argument(identity.Generic("T"), "x");
        identity.Assign(FunctionBuilder.ReturnPlace, Move(x)).Return();

        // fn uses() -> i64 { let pair: Pair<i32, i64> = { 1, 2 }; pair.second }: an instantiation compiled into the program
        var uses = new FunctionBuilder("uses", I64) { Reflect = ReflectionLevel.Full };
        int pair = uses.Local(IrType.Struct(PairId, I32, I64), "pair", mutable: true);
        uses.Assign(new Place(pair).Field(0), Int(1)).Assign(new Place(pair).Field(1), Int(2, I64)).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(pair).Field(1))).Return();

        return [narrow.Build(), remember.Build(), last.Build(), refuse.Build(), sum.Build(), twice.Build(), identity.Build(), uses.Build()];
    }

    private static readonly Lazy<Larva.IR.Lowering.IlModule> Compiled = new(() =>
    {
        var module = new IrModule(Structs, Functions()) { Globals = [new GlobalDef("last", I32)] };
        var result = Compiler.Compile(module, new CompilationOptions { Entry = "", Reflection = ReflectionLevel.None });
        if (!result.Success)
            throw new InvalidOperationException(string.Join("\n", result.TypeErrors.Select(e => e.ToString()).Concat(result.Diagnostics.Select(d => d.ToString()))));
        return result.Il!;
    });

    private static RuntimeModule Runtime() => RuntimeModule.Load(MetadataEncoding.Encode(Compiled.Value.Metadata));

    private static string Refused(Action action) => Assert.Throws<ReflectionException>(action).Message;

    // ── Fields ─────────────────────────────────────────────────────

    [Fact]
    public void Each_kind_of_field_takes_and_gives_its_own_net_values()
    {
        var runtime = Runtime();
        var all = runtime.New(runtime.GetType("All"));
        using var w = all.BorrowMut();

        w["flag"] = true;
        Assert.Equal(true, w["flag"]);
        w["flag"] = false;
        Assert.Equal(false, w["flag"]);

        // Signed integers come back as long, unsigned ones as ulong, the wide ones as BigInteger; any .NET integer that fits goes in.
        w["tiny"] = (sbyte)-5;
        Assert.Equal(-5L, w["tiny"]);
        w["small"] = (short)-300;
        Assert.Equal(-300L, w["small"]);
        w["word"] = (ushort)30000;
        Assert.Equal(30000UL, w["word"]);
        w["byte"] = (byte)100;
        Assert.Equal(100UL, w["byte"]);
        w["wide"] = 2_000_000_000U;
        Assert.Equal(2_000_000_000UL, w["wide"]);
        w["long"] = long.MinValue;
        Assert.Equal(long.MinValue, w["long"]);
        w["long"] = 1;                       // a small value over a negative one: every byte is rewritten
        Assert.Equal(1L, w["long"]);
        w["unsigned"] = (ulong)long.MaxValue;
        Assert.Equal((ulong)long.MaxValue, w["unsigned"]);
        w["huge"] = BigInteger.Pow(2, 127) - 1;
        Assert.Equal(BigInteger.Pow(2, 127) - 1, w["huge"]);
        w["signed"] = -BigInteger.Pow(2, 100);
        Assert.Equal(-BigInteger.Pow(2, 100), w["signed"]);
        w["signed"] = 7UL;
        Assert.Equal(new BigInteger(7), w["signed"]);

        // Floats: each takes the three .NET float types and gives its own; f128 is its bit pattern.
        w["half"] = (Half)1.5;
        Assert.Equal((Half)1.5, w["half"]);
        w["half"] = 0.25f;
        Assert.Equal((Half)0.25, w["half"]);
        w["half"] = -2.0;
        Assert.Equal((Half)(-2.0), w["half"]);
        w["single"] = 1.5f;
        Assert.Equal(1.5f, w["single"]);
        w["single"] = 0.1;                   // rounded to the nearest f32
        Assert.Equal(0.1f, w["single"]);
        w["single"] = (Half)0.5;
        Assert.Equal(0.5f, w["single"]);
        w["double"] = 0.1;
        Assert.Equal(0.1, w["double"]);
        w["double"] = 0.5f;
        Assert.Equal(0.5, w["double"]);
        w["double"] = (Half)(-0.25);
        Assert.Equal(-0.25, w["double"]);
        var one = SoftFloat.FromInteger(1, FloatFormat.Quad);
        w["quad"] = one;
        Assert.Equal(one, w["quad"]);

        // Pointers and handles are their 64 bits.
        w["pointer"] = 0x1234_5678_9ABC_DEF0UL;
        Assert.Equal(0x1234_5678_9ABC_DEF0UL, w["pointer"]);
        Assert.Equal(0UL, w["maybe"]);
        w["maybe"] = 5UL;
        Assert.Equal(5UL, w["maybe"]);

        // A struct field is a view of the same memory; the fields after it are where the layout says.
        w["whole"] = -1;
        var inner = Assert.IsType<RuntimeObject>(w["inner"]);
        Assert.Equal("Point", inner.Type.Name);
        Assert.Equal(8, inner.Size);
        Assert.Equal(-1L, w["whole"]);
        // What was written is in the object's bytes, little-endian, at each field's offset.
        var bytes = all.ToArray();
        var type = runtime.GetType("All");
        Assert.Equal(0xFB, bytes[type.GetField("tiny").Offset]);
        Assert.Equal([0xD4, 0xFE], bytes.AsSpan(type.GetField("small").Offset, 2).ToArray());
        Assert.Equal(BitConverter.SingleToInt32Bits(0.5f), BitConverter.ToInt32(bytes, type.GetField("single").Offset));
    }

    [Fact]
    public void An_unsigned_value_with_its_top_bit_set_is_written_whole()
    {
        var runtime = Runtime();
        var all = runtime.New(runtime.GetType("All"));
        using var w = all.BorrowMut();
        w["byte"] = (byte)200;
        Assert.Equal(200UL, w["byte"]);
        w["word"] = (ushort)65535;
        Assert.Equal(65535UL, w["word"]);
        w["wide"] = 4_000_000_000U;
        Assert.Equal(4_000_000_000UL, w["wide"]);
        w["unsigned"] = ulong.MaxValue;
        Assert.Equal(ulong.MaxValue, w["unsigned"]);
        w["huge"] = BigInteger.Pow(2, 128) - 1;
        Assert.Equal(BigInteger.Pow(2, 128) - 1, w["huge"]);
        // In a reflective call too: narrow(0, 0, 255) = 255.
        var narrow = runtime.GetMethod("narrow");
        Assert.Equal([0UL, 0UL, 255UL], narrow.PrepareInvoke(0, 0, 255).Slots);
        Assert.Equal(255L, new Interpreter(Compiled.Value, runtime).Invoke(narrow, narrow.PrepareInvoke(0, 0, 255)));
    }

    [Fact]
    public void A_field_refuses_a_value_of_another_kind_or_out_of_its_range()
    {
        var runtime = Runtime();
        var all = runtime.New(runtime.GetType("All"));
        using var w = all.BorrowMut();
        Assert.Equal("`flag` expects `bool`, got Int32 1", Refused(() => w["flag"] = 1));
        Assert.Equal("`tiny` expects `i8`, got Boolean True", Refused(() => w["tiny"] = true));
        Assert.Equal("`half` expects `f16`, got Int32 1", Refused(() => w["half"] = 1));
        Assert.Equal("`single` expects `f32`, got Int64 1", Refused(() => w["single"] = 1L));
        Assert.Equal("`double` expects `f64`, got String 1.5", Refused(() => w["double"] = "1.5"));
        Assert.Equal("`quad` expects `f128`, got Double 1", Refused(() => w["quad"] = 1.0));
        Assert.Equal("`pointer` expects `*mut u8`, got Int64 1", Refused(() => w["pointer"] = 1L));
        Assert.Equal("128 does not fit `tiny` (i8)", Refused(() => w["tiny"] = 128));
        Assert.Equal("-129 does not fit `tiny` (i8)", Refused(() => w["tiny"] = -129));
        Assert.Equal("-1 does not fit `byte` (u8)", Refused(() => w["byte"] = -1));
        Assert.Equal("65536 does not fit `word` (u16)", Refused(() => w["word"] = 65536));
        Assert.Equal($"{BigInteger.Pow(2, 128)} does not fit `huge` (u128)", Refused(() => w["huge"] = BigInteger.Pow(2, 128)));
        // The limits themselves fit.
        w["tiny"] = 127;
        w["tiny"] = -128;
        Assert.Equal(-128L, w["tiny"]);
        // An inline array is neither read nor written whole.
        Assert.Equal("cannot read a value of type `[u8; 4]` directly", Refused(() => _ = w["table"]));
        Assert.Equal("cannot write `table` of type `[u8; 4]` directly", Refused(() => w["table"] = new byte[4]));
        Assert.Equal("`All` has no field `nope`", Refused(() => _ = w["nope"]));
        // Nothing refused was written.
        Assert.Equal(false, w["flag"]);
        Assert.Equal(0UL, w["word"]);
    }

    [Fact]
    public void A_borrow_released_twice_is_released_once()
    {
        var runtime = Runtime();
        var point = runtime.New(runtime.GetType("Point"));
        var first = point.Borrow();
        var second = point.Borrow();
        first.Dispose();
        first.Dispose();
        // The second shared borrow still holds: a writer must wait for it.
        Assert.Equal("`Point` is borrowed (1 shared)", Assert.Throws<BorrowConflictException>(() => point.BorrowMut()).Message);
        second.Dispose();
        using var writer = point.BorrowMut();
        Assert.Equal("`Point` is mutably borrowed", Assert.Throws<BorrowConflictException>(() => point.Borrow()).Message);
        Assert.Equal("`Point` is already mutably borrowed", Assert.Throws<BorrowConflictException>(() => point.BorrowMut()).Message);
        Assert.Equal("Point (8 bytes)", point.ToString());
    }

    // ── Types and methods ──────────────────────────────────────────

    [Fact]
    public void A_module_lists_its_types_and_methods_and_names_what_is_wrong_with_a_request()
    {
        var runtime = Runtime();
        Assert.Equal(["All", "Pair", "Point", "Quiet"], runtime.Types.Where(t => !t.Name.Contains('<')).Select(t => t.Name).Order());
        Assert.Equal(["identity", "last", "narrow", "refuse", "remember", "sum", "twice", "uses"], runtime.Methods.Select(m => m.Name).Order());

        var point = runtime.GetType("Point");
        var pair = runtime.GetType("Pair");
        var i32 = runtime.TypeOf(I32);
        Assert.Equal("`Point` is not a generic definition", Refused(() => point.MakeGeneric(i32)));
        Assert.Equal("`Pair` takes 2 type argument(s), got 1", Refused(() => pair.MakeGeneric(i32)));
        Assert.Equal("`Quiet` needs `#[reflect(full)]` to be instantiated at run time", Refused(() => runtime.GetType("Quiet").MakeGeneric(i32)));
        Assert.Equal("`Pair<T0, i32>` is open; instantiate its generic parameters first", Refused(() => runtime.TypeOf(IrType.Struct(PairId, IrType.Param(0), I32))));
        Assert.Equal("no type named `Nope` (unknown, or trimmed below `layout`)", Refused(() => runtime.GetType("Nope")));

        // An instantiation the program itself uses was compiled: asked for by its arguments, it is that very type.
        var used = new StructType(PairId, [I32, I64]);
        int id = Array.FindIndex(runtime.Metadata.Structs, s => s.InstanceOf == used);
        Assert.True(id > QuietId);
        Assert.Same(runtime.TypeOf(new StructType(id)), runtime.TypeOf(used));
        Assert.Same(runtime.TypeOf(used), pair.MakeGeneric(i32, runtime.TypeOf(I64)));
        Assert.Equal([0, 8], runtime.TypeOf(used).Fields.Select(f => f.Offset));
        Assert.Equal("second @8: i64", runtime.TypeOf(used).GetField("second").ToString());

        var narrow = runtime.GetMethod("narrow");
        var identity = runtime.GetMethod("identity");
        Assert.Equal("narrow(i8, i16, u8) -> i64", narrow.ToString());
        Assert.Equal("identity<T>(T) -> T", identity.ToString());
        Assert.Equal("identity<Point>(Point) -> Point", identity.MakeGeneric(point).ToString());
        Assert.Equal("`narrow` is not a generic definition", Refused(() => narrow.MakeGeneric(i32)));
        Assert.Equal("`identity` takes 1 type argument(s), got 2", Refused(() => identity.MakeGeneric(i32, i32)));
        Assert.Equal("`identity` is generic; call MakeGeneric first", Refused(() => identity.PrepareInvoke(1)));
        Assert.Equal("`narrow` takes 3 argument(s), got 1", Refused(() => narrow.PrepareInvoke(1)));
    }

    // ── Reflective calls ───────────────────────────────────────────

    [Fact]
    public void Arguments_of_every_class_reach_the_function_and_its_result_comes_back()
    {
        var runtime = Runtime();
        var vm = new Interpreter(Compiled.Value, runtime);

        // Narrow signed integers are sign-extended in their slot: the callee sees the same number.
        var narrow = runtime.GetMethod("narrow");
        var plan = narrow.PrepareInvoke(-1, -2, 100);
        Assert.Equal([ulong.MaxValue, ulong.MaxValue - 1, 100UL], plan.Slots);
        Assert.Equal(-10000L - 2 + 100, vm.Invoke(narrow, plan));
        Assert.Equal(1270000L + 32767 + 0, vm.Invoke(narrow, narrow.PrepareInvoke((sbyte)127, (short)32767, (byte)0)));
        Assert.Equal("300 does not fit `narrow argument 0` (i8)", Refused(() => narrow.PrepareInvoke(300, 0, 0)));
        Assert.Equal("`narrow argument 2` expects `u8`, got Double 2", Refused(() => narrow.PrepareInvoke(0, 0, 2.0)));

        // A function that returns nothing gives null, and ran.
        var remember = runtime.GetMethod("remember");
        Assert.Null(vm.Invoke(remember, remember.PrepareInvoke(41)));
        var last = runtime.GetMethod("last");
        Assert.Equal(41L, vm.Invoke(last, last.PrepareInvoke()));

        // A struct goes by pointer, as the object's bytes; a wide number too, from any integer.
        var point = runtime.New(runtime.GetType("Point"));
        using (var w = point.BorrowMut())
        {
            w["x"] = 30;
            w["y"] = 12;
        }
        var sum = runtime.GetMethod("sum");
        Assert.Equal(42L, vm.Invoke(sum, sum.PrepareInvoke(point)));
        Assert.Equal(42L, vm.Run("sum", point));      // or passed to the interpreter directly
        var other = runtime.New(runtime.GetType("All"));
        Assert.StartsWith("`sum argument 0` expects `", Refused(() => sum.PrepareInvoke(other)));
        Assert.Equal("cannot write `sum argument 0` of type `struct#0` directly", Refused(() => sum.PrepareInvoke(new byte[8])));
        var twice = runtime.GetMethod("twice");
        var widePlan = twice.PrepareInvoke(BigInteger.Pow(2, 100));
        Assert.Equal([16, 16], widePlan.Buffers.Select(b => b.Length));
        Assert.Equal(BigInteger.Pow(2, 101), vm.Invoke(twice, widePlan));
        Assert.Equal(BigInteger.Pow(2, 101), new BigInteger(widePlan.Buffers[widePlan.ResultBuffer!.Value]));   // also left in the plan's buffer
        Assert.Equal(new BigInteger(-6), vm.Invoke(twice, twice.PrepareInvoke(-3)));

        // An exception the function throws reaches the host with its value.
        var refuse = runtime.GetMethod("refuse");
        var thrown = Assert.Throws<UnhandledException>(() => vm.Invoke(refuse, refuse.PrepareInvoke(7)));
        Assert.Equal(new BigInteger(7), thrown.Value.Int);
        // The buffers of every call were released, whether it returned or threw.
        Assert.Equal(0, vm.Heap.Live.Count(a => a.Kind == AllocationKind.Buffer));
    }
}
