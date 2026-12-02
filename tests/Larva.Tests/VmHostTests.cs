using System.Numerics;
using Larva.IL;
using Larva.IR;
using Larva.IR.Lowering;
using Larva.Runtime.Vm;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// What a host sees of the interpreter's memory and values: values built and compared, the heap read, written and freed
/// through its own interface (and what it refuses), a few operations only hand-written IL has, what shared generic code
/// releases, and the handles another language holds on objects.
/// </summary>
public sealed class VmHostTests
{
    private static readonly IrType Unit = IrType.Unit, I32 = IrType.I32, I64 = IrType.I64, U64 = IrType.U64, U8 = IrType.U8, F64 = IrType.F64;
    private static readonly IrType Bytes = IrType.PtrMut(U8);
    private const int PointId = 0, WideId = 1, TextId = 2, OwnerId = 3;
    private static readonly IrType Point = IrType.Struct(PointId), Wide = IrType.Struct(WideId);
    private static readonly StructDef[] Structs =
    [
        new("Point", I32, I32),
        new("Wide", I32, I32, I64),                                 // starts like a Point
        new("Text", I32, IrType.ArrayOf(IrType.U16)),               // ends with an array kept in place
        new("Owner", I32, IrType.Box(I32)),
    ];

    private static Heap NewHeap() => new(new IrModule(Structs, []));

    private static Interpreter Vm(IrFunction[] functions, GcConfig? gc = null, StaticData[]? data = null)
    {
        var result = Compiler.Compile(new IrModule(Structs, functions) { Data = data ?? [] }, new CompilationOptions { Entry = "", Gc = gc ?? GcConfig.Default });
        if (!result.Success)
            throw new InvalidOperationException(string.Join("\n", result.TypeErrors.Select(e => e.ToString()).Concat(result.Diagnostics.Select(d => d.ToString()))));
        return new Interpreter(result.Il!);
    }

    private static string Stopped(Action action) => Assert.Throws<VmException>(action).Message;

    // ── Values ─────────────────────────────────────────────────────

    [Fact]
    public void A_value_holds_what_it_was_made_from_and_nothing_else()
    {
        var address = new Address(3, 16);
        var quad = SoftFloat.FromDouble(1.5, FloatFormat.Quad);

        var integer = new Value(ValueKind.Int, IrType.U128, Int: BigInteger.Pow(2, 100));
        Assert.Equal((ValueKind.Int, BigInteger.Pow(2, 100), 0.0, default(Address), 0), (integer.Kind, integer.Int, integer.Float, integer.Address, integer.Function));
        var real = new Value(ValueKind.Float, F64, Float: 1.5);
        Assert.Equal((1.5, BigInteger.Zero), (real.Float, real.Int));
        Assert.Equal(new BigInteger(BitConverter.DoubleToInt64Bits(1.5)), real.FloatBits);
        var wide = new Value(ValueKind.Float, IrType.F128, Int: quad, Float: 1.5);
        Assert.Equal((1.5, quad, quad), (wide.Float, wide.Int, wide.FloatBits));   // a wide float keeps its bits and the nearest double
        var pointer = new Value(ValueKind.Pointer, Bytes, Address: address);
        Assert.Equal((address, BigInteger.Zero, (byte[]?)null), (pointer.Address, pointer.Int, pointer.Bytes));
        var deferred = new Value(ValueKind.Deferred, null, Address: address);
        Assert.Equal(address, deferred.Address);
        var witness = new Value(ValueKind.Witness, null, Witness: I32);
        Assert.Equal((I32, (byte[]?)null, 0), (witness.Witness, witness.Bytes, witness.Function));
        var function = new Value(ValueKind.Function, null, Function: 3);
        Assert.Equal((3, (IrType?)null, default(Address)), (function.Function, function.Witness, function.Address));
        var structure = new Value(ValueKind.Struct, Point, Bytes: [1, 0, 0, 0, 2, 0, 0, 0]);
        Assert.Equal([1, 0, 0, 0, 2, 0, 0, 0], structure.Bytes);

        Assert.Equal("()", Value.UnitValue.ToString());
        Assert.Equal("true", Value.FromBool(true).ToString());
        Assert.Equal("false", Value.FromBool(false).ToString());
        Assert.Equal("-5_i32", Value.FromInt(-5, I32).ToString());
        Assert.Equal("7", Value.FromInt(7, null).ToString());
        Assert.Equal("1.5_f64", real.ToString());
        Assert.Equal("@3+16 as *mut u8", pointer.ToString());
        Assert.Equal("null as *mut u8", Value.FromPointer(default, Bytes).ToString());
        Assert.Equal("*@3+16", deferred.ToString());
        Assert.Equal("witness i32", witness.ToString());
        Assert.Equal("fn.3", function.ToString());
        Assert.EndsWith(" [0100000002000000]", structure.ToString());
    }

    [Fact]
    public void Integers_wrap_to_their_type_whatever_they_were_made_from()
    {
        // From a long: the narrow types wrap; the 128 and 256-bit ones take it as it is, but an unsigned one has no negatives.
        Assert.Equal(new BigInteger(-1), Value.FromInt(-1L, IrType.I128).Int);
        Assert.Equal(new BigInteger(long.MinValue), Value.FromInt(long.MinValue, IrType.I256).Int);
        Assert.Equal(BigInteger.Pow(2, 128) - 1, Value.FromInt(-1L, IrType.U128).Int);
        Assert.Equal(BigInteger.Pow(2, 256) - 2, Value.FromInt(-2L, IrType.U256).Int);
        Assert.Equal(new BigInteger(5), Value.FromInt(5L, IrType.U128).Int);
        Assert.Equal(new BigInteger(ulong.MaxValue), Value.FromInt(-1L, U64).Int);
        Assert.Equal(new BigInteger(255), Value.FromInt(-1L, U8).Int);
        Assert.Equal(new BigInteger(-128), Value.FromInt(128L, IrType.I8).Int);
        // From a BigInteger: the same numbers.
        Assert.Equal(BigInteger.Pow(2, 128) - 1, Value.FromInt(BigInteger.MinusOne, IrType.U128).Int);
        Assert.Equal(BigInteger.Zero, Value.FromInt(BigInteger.Pow(2, 128), IrType.U128).Int);
        Assert.Equal(-BigInteger.Pow(2, 127), Value.FromInt(BigInteger.Pow(2, 127), IrType.I128).Int);
        // A type that is not an integer leaves the number alone.
        Assert.Equal(new BigInteger(300), Value.FromInt(300L, IrType.Bool).Int);
        Assert.Equal(new BigInteger(300), Value.FromInt(new BigInteger(300), F64).Int);

        // A float from its bits, of every width; its bits back.
        Assert.Equal(1.5, Value.FromFloatBits(BitConverter.SingleToUInt32Bits(1.5f), IrType.F32).Float);
        Assert.Equal(new BigInteger(BitConverter.SingleToUInt32Bits(1.5f)), Value.FromFloat(1.5, IrType.F32).FloatBits);
        Assert.Equal(new BigInteger(BitConverter.HalfToUInt16Bits((Half)(-0.25))), Value.FromFloat(-0.25, IrType.F16).FloatBits);
        Assert.Equal(-0.25, Value.FromFloatBits(BitConverter.HalfToUInt16Bits((Half)(-0.25)), IrType.F16).Float);
        Assert.Equal(0.1f, Value.FromFloat(0.1, IrType.F32).Float);    // rounded to the type when made
        var quad = Value.FromFloat(0.5, IrType.F128);
        Assert.Equal(SoftFloat.FromDouble(0.5, FloatFormat.Quad), quad.FloatBits);
        Assert.Equal(SoftFloat.FromDouble(0.5, FloatFormat.Octuple), quad.FloatBitsAs(IrType.F256));
        Assert.Equal(quad.FloatBits, quad.FloatBitsAs(IrType.F128));
    }

    [Fact]
    public void Values_are_equal_when_their_kind_type_and_content_are()
    {
        var five = Value.FromInt(5, I32);
        Assert.True(five == Value.FromInt(5, I32));
        Assert.True(five.Equals(Value.FromInt(new BigInteger(5), I32)));      // however the 5 came to be
        Assert.True(five.Equals((object)Value.FromInt(5, I32)));
        Assert.Equal(five.GetHashCode(), Value.FromInt(5, I32).GetHashCode());
        Assert.True(five != Value.FromInt(6, I32));
        Assert.True(five != Value.FromInt(5, I64));
        Assert.True(five != Value.FromInt(5, null));
        Assert.False(five.Equals("5"));
        Assert.False(Value.FromBool(true) == Value.FromInt(1, IrType.Bool));
        Assert.True(Value.FromPointer(new Address(2, 8), Bytes) == Value.FromPointer(new Address(2, 8), Bytes));
        Assert.True(Value.FromPointer(new Address(2, 8), Bytes) != Value.FromPointer(new Address(2, 9), Bytes));
        Assert.True(Value.FromFloat(1.5, F64) == Value.FromFloat(1.5, F64));
        Assert.True(Value.FromFloat(1.5, F64) != Value.FromFloat(1.5, IrType.F32));
        Assert.True(Value.FromInt(BigInteger.Pow(2, 100), IrType.U128) == Value.FromInt(BigInteger.Pow(2, 100), IrType.U128));
        Assert.True(Value.FromInt(BigInteger.Pow(2, 100), IrType.U128) != Value.FromInt(BigInteger.Pow(2, 101), IrType.U128));
        Assert.True(Value.FromFunction(2) == Value.FromFunction(2));
        Assert.True(Value.FromWitness(I32) == Value.FromWitness(I32));
        // Two structs are the same value only when they are the same bytes in memory.
        byte[] bytes = [1, 2, 3, 4, 5, 6, 7, 8];
        Assert.True(Value.FromStruct(bytes, Point) == Value.FromStruct(bytes, Point));
        Assert.True(Value.FromStruct(bytes, Point) != Value.FromStruct([.. bytes], Point));
    }

    [Fact]
    public void Numbers_and_pointers_are_conditions_and_nothing_else_is()
    {
        Assert.True(Value.FromBool(true).IsTrue);
        Assert.False(Value.FromInt(0, I32).IsTrue);
        Assert.True(Value.FromInt(BigInteger.Pow(2, 100), IrType.U128).IsTrue);
        Assert.False(Value.FromInt(BigInteger.Zero, IrType.U128).IsTrue);
        Assert.True(Value.FromFloat(0.5, F64).IsTrue);
        Assert.False(Value.FromFloat(0.0, F64).IsTrue);
        Assert.True(Value.FromPointer(new Address(1, 0), Bytes).IsTrue);
        Assert.False(Value.FromPointer(default, Bytes).IsTrue);
        Assert.Equal("fn.2 is not a condition", Stopped(() => _ = Value.FromFunction(2).IsTrue));
        Assert.Equal("() is not a condition", Stopped(() => _ = Value.UnitValue.IsTrue));
    }

    // ── The heap, through its own interface ────────────────────────

    [Fact]
    public void A_value_is_converted_to_the_type_of_the_slot_it_goes_into()
    {
        var heap = NewHeap();
        // A number or a pointer as a number; anything else is not one.
        Assert.Equal(new BigInteger(new Address(2, 8).Packed), Heap.AsInteger(Value.FromPointer(new Address(2, 8), Bytes)));
        Assert.Equal(BigInteger.Zero, Heap.AsInteger(Value.FromFunction(int.MinValue)));                 // the null function
        Assert.Equal(new BigInteger(Address.FunctionTag | 7), Heap.AsInteger(Value.FromFunction(7)));    // one of the interpreter's: tagged
        Assert.Equal(new BigInteger(2), Heap.AsInteger(Value.FromFloat(2.9, F64)));
        Assert.Equal(BigInteger.Zero, Heap.AsInteger(Value.FromFloat(double.NaN, F64)));
        Assert.EndsWith(" is not an integer", Stopped(() => Heap.AsInteger(Value.FromStruct(new byte[8], Point))));
        Assert.Equal(new Address(2, 8), Heap.AsAddress(Value.FromInt((long)new Address(2, 8).Packed, U64)));
        Assert.Equal("1.5_f64 is not an address", Stopped(() => Heap.AsAddress(Value.FromFloat(1.5, F64))));

        // An address as a function: none, one of the interpreter's (tagged), or C code (a negative index, its address kept).
        var signature = new FunctionType([I32], I32);
        Assert.Equal(int.MinValue, heap.Coerce(Value.FromInt(0, U64), signature).Function);
        Assert.Equal(7, heap.Coerce(Value.FromInt(new BigInteger(Address.FunctionTag | 7), U64), signature).Function);
        var native = heap.Coerce(Value.FromInt(0x7FF6_1234_5678L, U64), signature);
        Assert.True(native.Function < 0);
        Assert.Equal((nint)0x7FF6_1234_5678L, Heap.NativeAddressOf(native.Function));
        Assert.Equal(new BigInteger(0x7FF6_1234_5678L), Heap.AsInteger(native));
        Assert.Equal(native, Heap.NativeFunction((nint)0x7FF6_1234_5678L));                               // the same address, the same function
        Assert.Equal(Value.FromFunction(3), heap.Coerce(Value.FromFunction(3), signature));

        // A struct as a struct of its size; an object seen as its base keeps the fields they share.
        byte[] wide = [1, 0, 0, 0, 2, 0, 0, 0, 3, 0, 0, 0, 0, 0, 0, 0];
        var asPoint = heap.Coerce(Value.FromStruct(wide, Wide), Point);
        Assert.Equal((Point, 8), (asPoint.Type, asPoint.Bytes!.Length));
        Assert.Equal([1, 0, 0, 0, 2, 0, 0, 0], asPoint.Bytes);
        Assert.EndsWith(" does not have the size of `Point`", Stopped(() => heap.Coerce(Value.FromStruct(new byte[4], Point), Point)));
        Assert.Equal("cannot use 5_i32 as `Point`", Stopped(() => heap.Coerce(Value.FromInt(5, I32), Point)));
        Assert.Equal(Value.UnitValue, heap.Coerce(Value.FromInt(5, I32), Unit));
        Assert.Equal(Value.FromBool(true), heap.Coerce(Value.FromInt(5, I32), IrType.Bool));
        Assert.Equal(Value.FromInt(-1, IrType.I8), heap.Coerce(Value.FromInt(255, I32), IrType.I8));
        Assert.Equal(2.0, heap.Coerce(Value.FromInt(2, I32), F64).Float);

        // The bytes memory holds for a value, and the value those bytes are.
        Assert.Equal([0xFE, 0xFF], heap.EncodeBytes(IrType.I16, Value.FromInt(-2, I64)));
        Assert.Equal([1], heap.EncodeBytes(IrType.Bool, Value.FromInt(9, I32)));
        Assert.Empty(heap.EncodeBytes(Unit, Value.FromInt(9, I32)));
        Assert.Equal(BitConverter.GetBytes(1.5f), heap.EncodeBytes(IrType.F32, Value.FromFloat(1.5, F64)));
        Assert.Equal(Value.FromInt(-2, IrType.I16), heap.DecodeBytes(IrType.I16, [0xFE, 0xFF]));
        Assert.Equal(Value.FromPointer(new Address(2, 8), Bytes), heap.DecodeBytes(Bytes, BitConverter.GetBytes(new Address(2, 8).Packed)));
        Assert.Equal(Value.UnitValue, heap.DecodeBytes(Unit, []));
    }

    [Fact]
    public void Memory_is_freed_from_its_start_once_and_never_used_after()
    {
        var heap = NewHeap();
        var first = heap.Allocate(AllocationKind.Heap, I64);
        var address = new Address(first.Id, 0);
        heap.Write(I64, address, Value.FromInt(41, I64));
        Assert.Equal(41, Heap.AsLong(heap.Read(I64, address)));
        Assert.Equal($"write of 8B at {address.Plus(4)} overruns {first}", Stopped(() => heap.Write(I64, address.Plus(4), Value.FromInt(1, I64))));
        Assert.Equal($"read of 8B at {address.Plus(4)} overruns {first}", Stopped(() => heap.Read(I64, address.Plus(4))));
        heap.Write(I32, address.Plus(4), Value.FromInt(-1, I32));   // a narrower write inside it is fine
        Assert.Equal(-1L << 32 | 41, Heap.AsLong(heap.Read(I64, address)));

        Assert.Equal($"free: {address.Plus(4)} is not the start of an allocation", Stopped(() => heap.Free(address.Plus(4), "free")));
        Assert.Equal(1, heap.Live.Count());
        heap.Free(default, "free");                                  // freeing null does nothing
        heap.Free(address, "free");
        Assert.Equal((0, 1L), (heap.Live.Count(), heap.TotalFrees));
        Assert.Equal($"free: use after free of #{first.Id}", Stopped(() => heap.Free(address, "free")));
        Assert.Equal($"read: use after free of #{first.Id}", Stopped(() => heap.Read(I64, address)));
        Assert.Equal("access: null dereference", Stopped(() => heap.Get(default)));
        Assert.Equal("access: invalid address @99+0", Stopped(() => heap.Get(new Address(99, 0))));
    }

    [Fact]
    public void Arrays_know_their_length_on_their_own_or_at_the_end_of_an_object()
    {
        var heap = NewHeap();
        var array = heap.AllocateArray(AllocationKind.Heap, IrType.U16, 3);
        var start = new Address(array.Id, 0);
        Assert.Equal(3UL, heap.ArrayLength(start));
        Assert.Equal(new Address(array.Id, 8 + 2 * 2), heap.Element(start, 2, out var element));
        Assert.Equal(IrType.U16, element);
        Assert.Equal("index 3 out of bounds for array of length 3", Stopped(() => heap.Element(start, 3, out _)));
        Assert.Equal("index -1 out of bounds for array of length 3", Stopped(() => heap.Element(start, -1, out _)));
        Assert.Equal("invalid array length -1", Stopped(() => heap.AllocateArray(AllocationKind.Heap, IrType.U16, -1)));

        // Text { i32, [u16] }: the length is where the array field is, the elements right after the struct's fields.
        var text = new StructType(TextId, []);
        var owner = heap.AllocateTrailing(AllocationKind.Gc, text, 5);
        Assert.Equal(16 + 5 * 2, owner.Length);
        var field = new Address(owner.Id, 8);
        Assert.Equal(5UL, heap.ArrayLength(field));
        Assert.Equal(new Address(owner.Id, 16 + 4 * 2), heap.Element(field, 4, out element));
        Assert.Equal(IrType.U16, element);
        Assert.Equal("index 5 out of bounds for array of length 5", Stopped(() => heap.Element(field, 5, out _)));
        Assert.Equal("index -1 out of bounds for array of length 5", Stopped(() => heap.Element(field, -1, out _)));
        // Anywhere else in the object there is no array.
        Assert.Equal($"{owner} is not an array", Stopped(() => heap.ArrayLength(new Address(owner.Id, 0))));
        Assert.Equal($"{owner} is not an array", Stopped(() => heap.Element(new Address(owner.Id, 0), 0, out _)));
        Assert.Equal("invalid array length -1", Stopped(() => heap.AllocateTrailing(AllocationKind.Gc, text, -1)));
        Assert.Equal("invalid array length 4294967296", Stopped(() => heap.AllocateTrailing(AllocationKind.Gc, text, 1L << 32)));
        Assert.Equal("`Point` does not end with an array", Stopped(() => heap.AllocateTrailing(AllocationKind.Gc, new StructType(PointId, []), 1)));

        // An inline array has the length its type says.
        var inline = new FixedArrayType(I32, 4);
        Assert.Equal(start.Plus(12), heap.InlineElement(start, inline, 3, out element));
        Assert.Equal(I32, element);
        Assert.Equal("index 4 out of bounds for inline array of length 4", Stopped(() => heap.InlineElement(start, inline, 4, out _)));
        Assert.Equal("`[i32]` has no layout", Stopped(() => heap.LayoutOf(IrType.ArrayOf(I32))));
    }

    [Fact]
    public void An_exception_thrown_from_a_local_is_caught_by_its_type()
    {
        // fn thrower() -> i32 { let o = 1; throw o }      fn catcher() -> i32 { thrower() catch e: i32 => e + 1 }
        var thrower = new FunctionBuilder("thrower", I32);
        int o = thrower.Local(I32, "o");
        thrower.Assign(o, Int(1)).Throw(Copy(o));
        var catcher = new FunctionBuilder("catcher", I32);
        int caught = catcher.Local(I32, "e", mutable: true);
        int normal = catcher.NewBlock(), handler = catcher.NewBlock();
        catcher.Call(0, [], [], FunctionBuilder.ReturnPlace, normal, [new CatchClause(I32, handler)]);
        catcher.At(normal).Return();
        catcher.At(handler).Assign(caught, Rvalue.Caught).Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(caught), Int(1))).Return();
        Assert.Equal(2L, Vm([thrower.Build(), catcher.Build()]).Run("catcher"));
    }

    [Fact]
    public void Static_data_is_read_only_for_the_host_and_for_the_program()
    {
        // fn address() -> &[u8] { static }      unsafe fn overwrite() { mem.copy(static[0] as *mut u8, block, 2) }
        var address = new FunctionBuilder("address", IrType.Ref(IrType.ArrayOf(U8)));
        address.Assign(FunctionBuilder.ReturnPlace, Rvalue.Static(0)).Return();
        var overwrite = new FunctionBuilder("overwrite", Unit) { Unsafe = true };
        int data = overwrite.Local(IrType.Ref(IrType.ArrayOf(U8))), zero = overwrite.Local(I64), first = overwrite.Local(IrType.Ref(U8));
        int target = overwrite.Local(Bytes), block = overwrite.Local(Bytes), unit = overwrite.Local(Unit, "unit", mutable: true);
        overwrite.Assign(data, Rvalue.Static(0)).Assign(zero, Int(0, I64)).Assign(first, Rvalue.Ref(new Place(data).Deref().Index(zero)))
                 .Assign(target, Rvalue.Cast(Move(first), Bytes)).Assign(block, new IntrinsicRvalue("mem.alloc", [Int(4, I64)]))
                 .Assign(unit, new IntrinsicRvalue("mem.copy", [Copy(target), Copy(block), Int(2, I64)])).Return();
        var vm = Vm([address.Build(), overwrite.Build()], data: [new StaticData(U8, [72, 105])]);

        var packed = Address.Unpack(Assert.IsType<ulong>(vm.Run("address")));
        Assert.Equal(2UL, vm.Heap.ArrayLength(packed));
        var element = vm.Heap.Element(packed, 1, out _);
        Assert.Equal(105, Heap.AsLong(vm.Heap.Read(U8, element)));
        Assert.Equal($"write: {element} is read-only static data", Stopped(() => vm.Heap.Write(U8, element, Value.FromInt(1, U8))));
        Assert.Equal($"write: {packed.Plus(8)} is read-only static data", Stopped(() => vm.Run("overwrite")));
        Assert.Equal(105, Heap.AsLong(vm.Heap.Read(U8, element)));
    }

    // ── Programs ───────────────────────────────────────────────────

    [Fact]
    public void An_argument_the_host_passes_of_the_wrong_kind_stops_the_call_before_it_starts()
    {
        var add = new FunctionBuilder("add", I64);
        int a = add.Argument(I64, "a"), b = add.Argument(I64, "b");
        add.Assign(FunctionBuilder.ReturnPlace, Rvalue.Binary(BinaryOp.Add, Copy(a), Copy(b))).Return();
        var vm = Vm([add.Build()]);
        Assert.EndsWith(" is not an integer", Stopped(() => vm.Run("add", 1, new byte[8])));
        // The frame that was being opened is gone, and the interpreter runs on.
        Assert.Equal(0, vm.Heap.Live.Count());
        Assert.Equal(3L, vm.Run("add", 1, 2));
        Assert.Equal(1, vm.Stats.Calls);
    }

    [Fact]
    public void A_region_with_nothing_in_it_closes_and_frees_nothing()
    {
        // fn empty() -> i32 { region {} 3 }
        var empty = new FunctionBuilder("empty", I32);
        empty.RegionEnter(0).RegionExit(0).Assign(FunctionBuilder.ReturnPlace, Int(3)).Return();
        var vm = Vm([empty.Build()], GcConfig.Arena);
        Assert.Equal(3L, vm.Run("empty"));
        Assert.Equal(0L, vm.Heap.TotalFrees);
    }

    [Fact]
    public void Comparing_memory_past_the_end_of_the_shorter_block_is_an_error_once_the_bytes_before_are_equal()
    {
        // unsafe fn compare(count: i64) -> i64 { p = mem.alloc(8); q = mem.alloc(4); mem.cmp(p, q, count) }
        var compare = new FunctionBuilder("compare", I64) { Unsafe = true };
        int count = compare.Argument(I64, "count"), p = compare.Local(Bytes, "p"), q = compare.Local(Bytes, "q");
        compare.Assign(p, new IntrinsicRvalue("mem.alloc", [Int(8, I64)])).Assign(q, new IntrinsicRvalue("mem.alloc", [Int(4, I64)]))
               .Assign(FunctionBuilder.ReturnPlace, new IntrinsicRvalue("mem.cmp", [Copy(p), Copy(q), Copy(count)])).Return();
        var vm = Vm([compare.Build()]);
        Assert.Equal(0L, vm.Run("compare", 4L));
        Assert.StartsWith("read of 1B at ", Stopped(() => vm.Run("compare", 5L)));
    }

    /// <summary>fn discard&lt;T&gt;(x: T) {}: shared code, which releases what a T owns from its witness.</summary>
    private static IrFunction Discard()
    {
        var discard = new FunctionBuilder("discard", Unit);
        discard.Argument(discard.Generic("T"), "x");
        discard.Return();
        return discard.Build();
    }

    [Fact]
    public void Shared_generic_code_releases_a_box_it_is_given()
    {
        // fn boxed() { discard::<box i32>(box 1) }      fn owner() { discard::<Owner>(Owner { 1, box 2 }) }
        var boxed = new FunctionBuilder("boxed", Unit);
        int b = boxed.Local(IrType.Box(I32), "b"), unit = boxed.Local(Unit, "unit", mutable: true);
        int done = boxed.NewBlock();
        boxed.Assign(b, Rvalue.Box(Int(1))).Call(0, [IrType.Box(I32)], [Move(b)], unit, done);
        boxed.At(done).Return();
        var owner = new FunctionBuilder("owner", Unit);
        int o = owner.Local(IrType.Struct(OwnerId), "o", mutable: true);
        unit = owner.Local(Unit, "unit", mutable: true);
        done = owner.NewBlock();
        owner.Assign(new Place(o).Field(0), Int(1)).Assign(new Place(o).Field(1), Rvalue.Box(Int(2))).Call(0, [IrType.Struct(OwnerId)], [Move(o)], unit, done);
        owner.At(done).Return();
        // fn maybe() { discard::<?box i32>(null) }: nothing to free
        var maybe = new FunctionBuilder("maybe", Unit);
        int none = maybe.Local(new OptionalType(IrType.Box(I32)), "none");
        unit = maybe.Local(Unit, "unit", mutable: true);
        done = maybe.NewBlock();
        maybe.Assign(none, Rvalue.ZeroFiller(new OptionalType(IrType.Box(I32)))).Call(0, [new OptionalType(IrType.Box(I32))], [Move(none)], unit, done);
        maybe.At(done).Return();

        var vm = Vm([Discard(), boxed.Build(), owner.Build(), maybe.Build()], GcConfig.Manual);
        vm.Run("boxed");
        Assert.Equal((0, 1L), (vm.Heap.Live.Count(a => a.Kind == AllocationKind.Heap), vm.Heap.TotalFrees));
        vm.Run("owner");
        Assert.Equal((0, 2L), (vm.Heap.Live.Count(a => a.Kind == AllocationKind.Heap), vm.Heap.TotalFrees));
        vm.Run("maybe");
        Assert.Equal((0, 2L), (vm.Heap.Live.Count(a => a.Kind == AllocationKind.Heap), vm.Heap.TotalFrees));
    }

    [Fact]
    public void Shared_generic_code_gives_up_its_reference_to_an_object_under_reference_counting()
    {
        // fn handed() { discard::<gc Point>(gc Point { 1, 2 }) }
        var handed = new FunctionBuilder("handed", Unit);
        int p = handed.Local(Point, "p", mutable: true), g = handed.Local(IrType.Gc(Point), "g"), unit = handed.Local(Unit, "unit", mutable: true);
        int done = handed.NewBlock();
        handed.Assign(new Place(p).Field(0), Int(1)).Assign(new Place(p).Field(1), Int(2)).Assign(g, Rvalue.Gc(Move(p)))
              .Call(0, [IrType.Gc(Point)], [Move(g)], unit, done);
        handed.At(done).Return();

        var counted = Vm([Discard(), handed.Build()], GcConfig.RefCount);
        counted.Run("handed");
        Assert.Equal(0, counted.Heap.Live.Count(a => a.Kind == AllocationKind.Gc));
        Assert.Equal(1L, counted.Heap.TotalFrees);
        // Under tracing nothing is released by hand: the object waits for a collection.
        var traced = Vm([Discard(), handed.Build()], GcConfig.Default);
        traced.Run("handed");
        Assert.Equal(1, traced.Heap.Live.Count(a => a.Kind == AllocationKind.Gc));
        Assert.Equal(0L, traced.Heap.TotalFrees);
    }

    // ── Handles ────────────────────────────────────────────────────

    private static IrFunction Intrinsic(string name, string intrinsic, params IrType[] parameters)
    {
        var info = Intrinsics.Find(intrinsic) ?? throw new ArgumentException(intrinsic);
        var f = new FunctionBuilder(name, info.Result) { Unsafe = true };
        var arguments = parameters.Select(p => Copy(f.Argument(p))).ToArray();
        f.Assign(FunctionBuilder.ReturnPlace, new IntrinsicRvalue(intrinsic, arguments)).Return();
        return f.Build();
    }

    [Fact]
    public void A_handle_names_an_object_until_it_is_freed_and_its_slot_is_used_again_under_another_name()
    {
        // unsafe fn make(x: i32) -> *mut u8 { gc Point { x, x } as *mut u8 }      unsafe fn x_of(p: *mut u8) -> i32 { (*(p as *mut Point)).0 }
        var make = new FunctionBuilder("make", Bytes) { Unsafe = true };
        int x = make.Argument(I32, "x"), value = make.Local(Point, "value", mutable: true), g = make.Local(IrType.Gc(Point), "g");
        make.Assign(new Place(value).Field(0), Copy(x)).Assign(new Place(value).Field(1), Copy(x)).Assign(g, Rvalue.Gc(Move(value)))
            .Assign(FunctionBuilder.ReturnPlace, Rvalue.Cast(Copy(g), Bytes)).Return();
        var xOf = new FunctionBuilder("x_of", I32) { Unsafe = true };
        int raw = xOf.Argument(Bytes, "p"), typed = xOf.Local(IrType.PtrMut(Point), "typed");
        xOf.Assign(typed, Rvalue.Cast(Copy(raw), IrType.PtrMut(Point))).Assign(FunctionBuilder.ReturnPlace, Copy(new Place(typed).Deref().Field(0))).Return();
        var vm = Vm(
        [
            make.Build(), xOf.Build(), Intrinsic("new", "handle.new", Bytes), Intrinsic("get", "handle.get", U64), Intrinsic("free", "handle.free", U64),
            Intrinsic("count", "handle.count"), Intrinsic("collect", "gc.request"),
        ]);

        ulong first = (ulong)vm.Run("new", vm.Run("make", 11)!)!, second = (ulong)vm.Run("new", vm.Run("make", 22)!)!;
        Assert.Equal((1UL, 2UL, 2L), (first, second, vm.HandleCount));
        Assert.Equal(2L, vm.Run("count"));
        // A handle is a root: its object survives a collection that nothing else keeps it through.
        vm.Run("collect");
        vm.Run("count");
        Assert.Equal(11L, vm.Run("x_of", vm.Run("get", first)!));
        Assert.Equal(22L, vm.Run("x_of", vm.Run("get", second)!));

        // No object, no handle: null gives 0, and 0 gives null and frees nothing.
        Assert.Equal(0UL, vm.Run("new", 0UL));
        Assert.Equal(0UL, vm.Run("get", 0UL));
        vm.Run("free", 0UL);
        Assert.Equal(2L, vm.HandleCount);

        vm.Run("free", first);
        Assert.Equal(1L, vm.HandleCount);
        Assert.Equal("handle 1 is not one the runtime gave, or was freed", Stopped(() => vm.Run("get", first)));
        Assert.Equal("handle 1 is not one the runtime gave, or was freed", Stopped(() => vm.Run("free", first)));
        Assert.Equal("handle 63 is not one the runtime gave, or was freed", Stopped(() => vm.Run("get", 99UL)));
        // The freed slot is given again, under a new generation: the old handle stays dead.
        ulong third = (ulong)vm.Run("new", vm.Run("make", 33)!)!;
        Assert.Equal(1UL << 32 | 1, third);
        Assert.Equal(33L, vm.Run("x_of", vm.Run("get", third)!));
        Assert.Equal("handle 1 is not one the runtime gave, or was freed", Stopped(() => vm.Run("get", first)));
        Assert.Equal(2L, vm.Run("count"));
    }

    [Fact]
    public void Calls_in_from_another_language_are_counted_in_and_out()
    {
        var vm = Vm(
        [
            Intrinsic("enter", "runtime.enter"), Intrinsic("leave", "runtime.leave"), Intrinsic("callout", "runtime.callout"), Intrinsic("callin", "runtime.callin"),
            Intrinsic("detach", "thread.detach"),
        ]);
        Assert.Equal("runtime.leave without runtime.enter", Stopped(() => vm.Run("leave")));
        vm.Run("enter");
        vm.Run("enter");
        vm.Run("callout");      // a call out and back changes nothing here: the interpreter's threads are its own
        vm.Run("callin");
        vm.Run("leave");
        vm.Run("leave");
        Assert.Equal("runtime.leave without runtime.enter", Stopped(() => vm.Run("leave")));
        // A thread that detaches is out, however many calls it was in.
        vm.Run("enter");
        vm.Run("enter");
        vm.Run("detach");
        Assert.Equal("runtime.leave without runtime.enter", Stopped(() => vm.Run("leave")));
    }

    [Fact]
    public void The_interpreter_loads_no_code_at_run_time()
    {
        // fn load() -> i64 { plugin.load("p.dll") }      fn resolve() -> i64 { ids.resolve(manifest, &mut box [i32; 2]) }      fn publish() { ids.publish(text) }
        var bytes = IrType.Ref(IrType.ArrayOf(U8));
        var load = new FunctionBuilder("load", I64);
        int path = load.Local(bytes);
        load.Assign(path, Rvalue.Static(0)).Assign(FunctionBuilder.ReturnPlace, new IntrinsicRvalue("plugin.load", [Copy(path)])).Return();
        var resolve = new FunctionBuilder("resolve", I64);
        int manifest = resolve.Local(bytes), ids = resolve.Local(IrType.Box(IrType.ArrayOf(I32)), "ids", mutable: true), slots = resolve.Local(IrType.RefMut(IrType.ArrayOf(I32)));
        resolve.Assign(manifest, Rvalue.Static(0)).Assign(ids, Rvalue.NewArray(AllocKind.Box, I32, Int(2, I64))).Assign(slots, Rvalue.RefMut(new Place(ids).Deref()))
               .Assign(FunctionBuilder.ReturnPlace, new IntrinsicRvalue("ids.resolve", [Copy(manifest), Move(slots)])).Return();
        var publish = new FunctionBuilder("publish", Unit);
        int text = publish.Local(bytes);
        publish.Assign(text, Rvalue.Static(0)).Assign(FunctionBuilder.ReturnPlace, new IntrinsicRvalue("ids.publish", [Copy(text)])).Return();
        var vm = Vm([load.Build(), resolve.Build(), publish.Build(), Intrinsic("is", "class.is", I32, I32, I32)], data: [new StaticData(U8, [112, 46, 100, 108, 108])]);

        Assert.Equal(1L, vm.Run("load"));        // not loadable
        Assert.Equal(3L, vm.Run("resolve"));     // built for another runtime
        Assert.Null(vm.Run("publish"));
        // With no loaded classes, a class is in a range by its own id: [low, high).
        Assert.Equal(1L, vm.Run("is", 5, 3, 8));
        Assert.Equal(1L, vm.Run("is", 3, 3, 8));
        Assert.Equal(0L, vm.Run("is", 8, 3, 8));
        Assert.Equal(0L, vm.Run("is", 2, 3, 8));
        Assert.Equal(0, vm.Heap.Live.Count(a => a.Kind == AllocationKind.Heap));
    }

    // ── Operations only hand-written IL has ────────────────────────

    private static readonly IrType[] Types = [I64, F64, IrType.Bool, U8, U64, IrType.I128, IrType.F128, IrType.U128, IrType.F32];
    private const int TI64 = 0, TF64 = 1, TBool = 2, TU8 = 3, TU64 = 4, TI128 = 5, TF128 = 6, TU128 = 7, TF32 = 8;

    private static Operation Op(OpCode code, params long[] operands) => new(code, operands);
    private static Operation Op<T>(OpCode code, T sub, params long[] operands) where T : struct, Enum => new(code, sub, operands);

    /// <summary>Runs <paramref name="operations"/> as a function returning <paramref name="result"/> whose arguments have the given types.</summary>
    private static object? Run(int result, (int Type, object Value)[] arguments, params Operation[] operations)
    {
        var function = new IlFunction("f", arguments.Length, [result], new OperationBlock("f", operations)) { ArgumentTypes = [.. arguments.Select(a => a.Type)] };
        var vm = new Interpreter(new IlModule(Types, [], [], [], [function]));
        return vm.Run("f", [.. arguments.Select(a => a.Value)]);
    }

    [Fact]
    public void Rotations_carry_the_bits_that_leave_one_end_in_at_the_other()
    {
        object? Rotate(AluOp op, int type, object value, long by) =>
            Run(type, [(type, value)], Op(OpCode.LoadArgument, 0), Op(OpCode.Const, by), Op(OpCode.Alu, op), Op(OpCode.Return));
        Assert.Equal(long.MinValue >> 0 | 0, Rotate(AluOp.Rol, TI64, 1L, 63));
        Assert.Equal(3L, Rotate(AluOp.Rol, TI64, long.MinValue | 1, 1));
        Assert.Equal(long.MinValue | 1, Rotate(AluOp.Ror, TI64, 3L, 1));
        Assert.Equal(0x81UL, Rotate(AluOp.Rol, TU8, 0xC0, 1));
        Assert.Equal(0x60UL, Rotate(AluOp.Ror, TU8, 0xC0, 1));
        Assert.Equal(0xC000_0000_0000_0000UL, Rotate(AluOp.Ror, TU64, 3UL, 2));
        var top = BigInteger.Pow(2, 127);
        Assert.Equal(new BigInteger(3), Rotate(AluOp.Rol, TU128, top | 1, 1));
        Assert.Equal(top | 1, Rotate(AluOp.Ror, TU128, new BigInteger(3), 1));
        Assert.Equal(-top + 1, Rotate(AluOp.Ror, TI128, new BigInteger(3), 1));   // the same bits, read as signed
    }

    [Fact]
    public void A_float_and_an_integer_add_as_floats_and_a_bool_is_negated_as_a_bool()
    {
        object? Mixed(OpCode op, int type, object left, long right) =>
            Run(type, [(type, left)], Op(OpCode.LoadArgument, 0), Op(OpCode.Const, right), Op(op), Op(OpCode.Return));
        Assert.Equal(4.5, Mixed(OpCode.Add, TF64, 2.5, 2));
        Assert.Equal(0.5, Mixed(OpCode.Sub, TF64, 2.5, 2));
        Assert.Equal(5.0, Mixed(OpCode.Mul, TF64, 2.5, 2));
        Assert.Equal(4.5, Mixed(OpCode.Add, TF128, 2.5, 2));
        Assert.Equal(0.5, Mixed(OpCode.Sub, TF128, 2.5, 2));
        Assert.Equal(5.0, Mixed(OpCode.Mul, TF128, 2.5, 2));
        // The integer first: still a float.
        Assert.Equal(-0.5, Run(TF64, [(TF64, 2.5)], Op(OpCode.Const, 2), Op(OpCode.LoadArgument, 0), Op(OpCode.Sub), Op(OpCode.Return)));

        object? Not(bool value) => Run(TBool, [(TBool, value)], Op(OpCode.LoadArgument, 0), Op(OpCode.Alu, AluOp.Not), Op(OpCode.Return));
        Assert.Equal(false, Not(true));
        Assert.Equal(true, Not(false));
    }

    [Fact]
    public void A_type_has_its_size_a_value_is_popped_and_a_safepoint_with_nothing_to_do_goes_on()
    {
        Assert.Equal(4UL, Run(TU64, [], Op(OpCode.Object, ObjectOp.SizeOf, TF32), Op(OpCode.Return)));
        Assert.Equal(16UL, Run(TU64, [], Op(OpCode.Object, ObjectOp.SizeOf, TI128), Op(OpCode.Return)));
        Assert.Equal(1UL, Run(TU64, [], Op(OpCode.Object, ObjectOp.SizeOf, TBool), Op(OpCode.Return)));
        Assert.Equal(1L, Run(TI64, [], Op(OpCode.Const, 1), Op(OpCode.Const, 2), Op(OpCode.Stack, StackOp.Pop), Op(OpCode.Return)));
        Assert.Equal(7L, Run(TI64, [], Op(OpCode.System, SystemOp.Safepoint), Op(OpCode.System, SystemOp.Poll), Op(OpCode.System, SystemOp.Nop), Op(OpCode.Const, 7), Op(OpCode.Return)));
        Assert.Equal(5L, Assert.Throws<VmTrapException>(() => Run(TI64, [], Op(OpCode.System, SystemOp.Trap, 5))).Code);
    }

    [Fact]
    public void A_region_exit_that_does_not_close_the_innermost_region_stops_the_program()
    {
        Assert.Equal("gc.rexit 0 does not close the innermost region", Stopped(() => Run(TI64, [], Op(OpCode.Gc, GcOp.RegionExit, 0), Op(OpCode.Const, 1), Op(OpCode.Return))));
        Assert.Equal("gc.rexit 0 does not close the innermost region",
            Stopped(() => Run(TI64, [], Op(OpCode.Gc, GcOp.RegionEnter, 0), Op(OpCode.Gc, GcOp.RegionEnter, 1), Op(OpCode.Gc, GcOp.RegionExit, 0), Op(OpCode.Const, 1), Op(OpCode.Return))));
        Assert.Equal(1L, Run(TI64, [], Op(OpCode.Gc, GcOp.RegionEnter, 0), Op(OpCode.Gc, GcOp.RegionEnter, 1), Op(OpCode.Gc, GcOp.RegionExit, 1), Op(OpCode.Gc, GcOp.RegionExit, 0),
            Op(OpCode.Const, 1), Op(OpCode.Return)));
    }
}
