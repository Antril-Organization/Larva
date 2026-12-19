using System.Numerics;
using Larva.IL.Encoding;
using Larva.IR;
using Larva.IR.Encoding;
using Larva.IR.Linking;
using Larva.IR.Lowering;
using Larva.IR.Text;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// The encoded IR and the <c>.lvo</c> object around it: a module with every kind of type, constraint, attribute,
/// statement and terminator reads back as it was written, and each way a stream can be wrong is one
/// <see cref="InvalidDataException"/> that names it.
/// </summary>
public sealed class IrFormatTests
{
    private static readonly IrType Unit = IrType.Unit, I32 = IrType.I32, I64 = IrType.I64, Bool = IrType.Bool;

    // ── A module with one of everything ────────────────────────────

    private const int PointId = 0, ShapeId = 1, CircleId = 2, PairId = 3;
    private const int EverythingFn = 0, FarFn = 1, HandlerFn = 2;

    private static IrModule Everything()
    {
        IrType t = IrType.Param(0), point = IrType.Struct(PointId);
        var add = new Requirement("add", [t, t], t);
        var structs = new[]
        {
            new StructDef("Point", I32, I32)
            {
                FieldNames = ["x", "y"], Linkage = Linkage.Export, Reflect = ReflectionLevel.Full,
                Attributes =
                [
                    new IrAttribute("packed", [new ConstantArgument((ConstOperand)Int(-4)), new TextArgument("tight ñ"), new TypeArgument(IrType.Ref(point))]),
                    new IrAttribute("plain", []),
                ],
                FieldAttributes = [[new IrAttribute("key", [new ConstantArgument((ConstOperand)Bool(true))])], []],
            },
            new StructDef("Shape", I32) { Mutable = true, Linkage = Linkage.Import, Symbol = "geom::Shape", Reflect = ReflectionLevel.None },
            new StructDef("Circle", I32, IrType.F64) { Mutable = true, Base = new StructType(ShapeId), Reflect = ReflectionLevel.Layout },
            new StructDef("Pair", t, IrType.Param(1))
            {
                Linkage = Linkage.LinkOnce,
                Generics =
                [
                    new GenericParam("A", new AndConstraint([TypeConstraint.Numeric, new NotConstraint(TypeConstraint.Exact(IrType.F32))])) { Requirements = [add, new Requirement("zero", [], t)] },
                    new GenericParam("B", new OrConstraint([TypeConstraint.Exact(point), TypeConstraint.SizeAtMost(64), TypeConstraint.Any, TypeConstraint.Unborrowed])),
                ],
            },
        };

        var locals = new List<LocalDecl> { new(I32, "return", Mutable: true, Region: 0) };
        int L(IrType type, string? name = null, bool mutable = false, int? region = null)
        {
            locals.Add(new LocalDecl(type, name, mutable, region));
            return locals.Count - 1;
        }
        int x = L(t, "x"), handle = L(IrType.Gc(point), "handle", mutable: true, region: 0);
        int n = L(I32, "n", mutable: true), i = L(I64), flag = L(Bool, "flag", mutable: true), unit = L(Unit);
        int p = L(point, "p", mutable: true), reference = L(IrType.RefMut(point)), shared = L(IrType.Ref(point));
        int boxed = L(IrType.Box(IrType.ArrayOf(I32))), raw = L(IrType.PtrMut(I32)), readOnly = L(IrType.Ptr(IrType.U8));
        int maybe = L(new OptionalType(IrType.Gc(IrType.Struct(CircleId)))), circle = L(IrType.Gc(IrType.Struct(CircleId))), shape = L(IrType.Gc(IrType.Struct(ShapeId)));
        int code = L(new FunctionType([I32, t], Unit)), finalizer = L(new FunctionType([IrType.Gc(point)], Unit));
        int pair = L(IrType.Struct(PairId, I32, point)), inline = L(new FixedArrayType(IrType.U8, 16)), sized = L(new FixedArrayType(IrType.U8, 3, t)), one = L(new FixedArrayType(IrType.U8, 1, point));
        int text = L(IrType.Ref(IrType.ArrayOf(IrType.U16))), handlers = L(IrType.Box(IrType.ArrayOf(new FunctionType([], Unit))));
        foreach (var primitive in Enum.GetValues<Primitive>())
            L(new PrimitiveType(primitive));
        L(new PrimitiveType(Primitive.U8) { Enum = "Game.Color" });
        L(IrType.ArrayOf(new PrimitiveType(Primitive.U128) { Enum = "Wide ñ" }));

        var entry = new List<Statement>
        {
            new StorageLiveStatement(n),
            new NopStatement(),
            new AssignStatement(n, Int(-7)),
            new AssignStatement(unit, Const(0, Unit)),
            new AssignStatement(flag, Bool(true)),
            new AssignStatement(i, Int(long.MinValue, I64)),
            new AssignStatement(n, Rvalue.Use(Int(-(BigInteger.One << 255), IrType.I256))),
            new AssignStatement(n, Rvalue.Use(Int((BigInteger.One << 256) - 1, IrType.U256))),
            new AssignStatement(n, Rvalue.Use(FloatBits((BigInteger.One << 128) - 1, IrType.F128))),
            new AssignStatement(n, Rvalue.Use(Float(-1.5))),
            new AssignStatement(n, Rvalue.Use(Half((Half)0.5))),
            new AssignStatement(n, Rvalue.Use(Float32(float.Epsilon))),
            new AssignStatement(new Place(p).Field(1), Move(n)),
            new AssignStatement(n, Copy(new Place(boxed).Deref().Index(i))),
            new AssignStatement(n, Rvalue.Unary(UnaryOp.Neg, Copy(n))),
            new AssignStatement(flag, Rvalue.Unary(UnaryOp.Not, Copy(flag))),
            new AssignStatement(shared, Rvalue.Ref(p)),
            new AssignStatement(reference, Rvalue.RefMut(new Place(handle).Deref())),
            new AssignStatement(i, Rvalue.Cast(Copy(n), I64)),
            new AssignStatement(i, Rvalue.SizeOf(IrType.Struct(PairId, I64, point))),
            new AssignStatement(boxed, Rvalue.Box(Copy(n))),
            new AssignStatement(handle, Rvalue.Gc(Move(p), Copy(finalizer))),
            new AssignStatement(handle, Rvalue.Gc(Move(p))),
            new AssignStatement(raw, Rvalue.Alloc(Int(1))),
            new FreeStatement(new Place(raw)),
            new RegionEnterStatement(0),
            new RegionExitStatement(0),
            new AssignStatement(boxed, Rvalue.NewArray(AllocKind.Box, I32, Copy(i))),
            new AssignStatement(boxed, Rvalue.NewFilledArray(AllocKind.Gc, IrType.Box(I32), Int(2))),
            new AssignStatement(boxed, new ArrayRvalue(AllocKind.Raw, IrType.U16, Int(3)) { Owner = new StructType(PairId, I32, I32), Filled = true }),
            new AssignStatement(i, Rvalue.Len(new Place(boxed).Deref())),
            new AssignStatement(text, Rvalue.Static(1)),
            new AssignStatement(p, Rvalue.Zero(point)),
            new AssignStatement(p, Rvalue.ZeroFiller(point)),
            new AssignStatement(n, Rvalue.ReadGlobal(0)),
            new AssignStatement(n, Rvalue.ReadGlobal(2, [I32, point])),
            new StoreGlobalStatement(0, Copy(n)),
            new StoreGlobalStatement(2, Int(5)) { TypeArguments = [I32, IrType.Gc(point)] },
            new AssignStatement(code, Rvalue.FunctionRef(HandlerFn, t, I64)),
            new AssignStatement(code, Rvalue.FunctionRef(FarFn)),
            new AssignStatement(shape, Rvalue.HandleCast(Copy(circle), IrType.Gc(IrType.Struct(ShapeId)))),
            new AssignStatement(maybe, Rvalue.Wrap(Copy(circle))),
            new AssignStatement(flag, Rvalue.IsNull(maybe)),
            new AssignStatement(circle, Rvalue.Unwrap(Move(maybe))),
            new AssignStatement(n, Rvalue.TypeId(new OptionalType(IrType.RefMut(t)))),
            new AssignStatement(unit, new IntrinsicRvalue("print.i64", [Copy(i)])),
            new AssignStatement(i, new IntrinsicRvalue("args.count", [])),
            new AssignStatement(n, Rvalue.ClassId(IrType.Struct(CircleId))),
            new AssignStatement(n, Rvalue.ClassId(IrType.Struct(CircleId), end: true)),
            new AssignStatement(handlers, Rvalue.Instances(HandlerFn)),
            new AssignStatement(code, Rvalue.Implementation(add)),
            new AssignStatement(code, Rvalue.Implementation(new Requirement("make", [], point))),
            new StorageDeadStatement(n),
        };
        foreach (var op in Enum.GetValues<BinaryOp>())
            entry.Add(new AssignStatement(n, Rvalue.Binary(op, Copy(n), Int((int)op))));

        var blocks = new[]
        {
            new BasicBlock([.. entry], new GotoTerminator(1)),
            new BasicBlock([], new IfTerminator(Copy(flag), 2, 3)),
            new BasicBlock([], new SwitchTerminator(Copy(n), [3, 4, 5], 6)),
            new BasicBlock([], new CallTerminator(HandlerFn, [Copy(n), Copy(x)], unit, 4) { TypeArguments = [t, I32], Handlers = [new CatchClause(I32, 10), new CatchClause(null, 11)] }),
            new BasicBlock([], new CallTerminator(-1, [Copy(x), Copy(x)], x, 5) { Required = new RequirementRef(0, 0) }),
            new BasicBlock([], new CallTerminator(-1, [Int(1), Copy(x)], unit, 6) { Callee = Copy(code), Handlers = [new CatchClause(IrType.Gc(point), 10)] }),
            new BasicBlock([], new CallTerminator(FarFn, [], n, 7)),
            new BasicBlock([], new DropTerminator(new Place(pair).Field(1), 8)),
            new BasicBlock([], new ThrowTerminator(Copy(n)) { Handlers = [new CatchClause(I32, 10)] }),
            new BasicBlock([], new UnreachableTerminator()),
            new BasicBlock([new AssignStatement(n, Rvalue.Caught)], new ResumeTerminator { Handlers = [new CatchClause(null, 11)] }),
            new BasicBlock([], new ResumeTerminator()),
            new BasicBlock([], new ReturnTerminator()),
            new BasicBlock([], new ThrowTerminator(Int(0))),
        };
        _ = (inline, sized, one, readOnly);

        var everything = new IrFunction("everything", 2, [.. locals], blocks)
        {
            Generics = [new GenericParam("T", TypeConstraint.Copy) { Requirements = [add] }],
            RegionParams = ["a", "b"],
            Unsafe = true,
            Mangled = true,
            Reflect = ReflectionLevel.Full,
            Linkage = Linkage.Export,
            CallerRegion = 1,
            Attributes = [new IrAttribute(IrFunction.InlineAttribute, []), new IrAttribute("doc", [new TextArgument("all of it")])],
        };
        var far = new IrFunction("far", 0, [new LocalDecl(I32)], []) { Linkage = Linkage.Import, Symbol = "lib::far", Reflect = ReflectionLevel.None };
        var handler = new IrFunction("handler", 2, [new LocalDecl(Unit, "return", Mutable: true), new LocalDecl(I32, Mutable: true), new LocalDecl(t, "value")],
            [new BasicBlock([], new ReturnTerminator())])
        {
            Generics = [new GenericParam("T"), new GenericParam("U", TypeConstraint.Object)],
            Reflect = ReflectionLevel.Layout,
            Linkage = Linkage.LinkOnce,
        };
        return new IrModule(structs, [everything, far, handler])
        {
            Name = "everything",
            Data = [new StaticData(IrType.I128, [-(BigInteger.One << 127), 0, (BigInteger.One << 127) - 1]), new StaticData(IrType.U16, [72, 105]), new StaticData(IrType.U8, [])],
            Globals =
            [
                new GlobalDef("count", I32, -3),
                new GlobalDef("far", I64) { Linkage = Linkage.Import, Symbol = "lib::far" },
                new GlobalDef("slot", IrType.Param(1)) { GenericCount = 2, Linkage = Linkage.LinkOnce },
                new GlobalDef("big", IrType.U128, (BigInteger.One << 128) - 1) { Linkage = Linkage.Export },
                new GlobalDef("origin", point),
            ],
            Implementations = [new Implementation("add(i32, i32)", HandlerFn), new Implementation("zero()", EverythingFn)],
        };
    }

    [Fact]
    public void A_module_with_one_of_everything_reads_back_as_written()
    {
        var module = Everything();
        byte[] bytes = IrEncoder.Encode(module);
        var decoded = IrDecoder.Decode(bytes);

        Assert.Equal(IrPrinter.Print(module), IrPrinter.Print(decoded));
        Assert.Equal(bytes, IrEncoder.Encode(decoded));
        Assert.InRange(IrEncoder.SizeInNibbles(module), bytes.Length * 2 - 1, bytes.Length * 2);

        // What the text does not show.
        Assert.Equal("everything", decoded.Name);
        var point = decoded.Structs[PointId];
        Assert.Equal((ReflectionLevel.Full, Linkage.Export, false, null), (point.Reflect!.Value, point.Linkage, point.Mutable, point.Symbol));
        Assert.Equal(["x", "y"], point.FieldNames);
        Assert.Equal("[packed(-4_i32, \"tight ñ\", typeof(&struct#0))] [plain]", string.Join(" ", point.Attributes.Select(a => a.ToString())));
        Assert.Equal("[key(true)]", Assert.Single(point.FieldAttributes[0]).ToString());
        Assert.Empty(point.FieldAttributes[1]);
        Assert.Equal((ReflectionLevel.None, Linkage.Import, true, "geom::Shape"), (decoded.Structs[ShapeId].Reflect!.Value, decoded.Structs[ShapeId].Linkage, decoded.Structs[ShapeId].Mutable, decoded.Structs[ShapeId].Symbol));
        Assert.Equal(new StructType(ShapeId), decoded.Structs[CircleId].Base);
        Assert.Null(decoded.Structs[PairId].Reflect);
        var generics = decoded.Structs[PairId].Generics;
        Assert.Equal("(numeric & !f32)", $"({generics[0].Constraint})");
        Assert.Equal("struct#0 | size <= 64 | any | unborrowed", generics[1].Constraint.ToString());
        Assert.Equal(["add(T0, T0) -> T0", "zero() -> T0"], generics[0].Requirements.Select(r => r.ToString()));

        var function = decoded.Functions[EverythingFn];
        Assert.True(function.Unsafe && function.Mangled && function.IsGeneric && !function.IsDeclaration);
        Assert.Equal((ReflectionLevel.Full, Linkage.Export, 1, 2), (function.Reflect!.Value, function.Linkage, function.CallerRegion!.Value, function.ArgumentCount));
        Assert.Equal(["a", "b"], function.RegionParams);
        Assert.Equal(["larva.inline", "doc"], function.Attributes.Select(a => a.Name)); // the caller's region travels as an attribute and is taken out again
        Assert.Equal(module.Functions[EverythingFn].Locals, function.Locals);
        Assert.Equal(new LocalDecl(IrType.Gc(IrType.Struct(PointId)), "handle", Mutable: true, Region: 0), function.Locals[2]);
        Assert.Equal(module.Functions[EverythingFn].Blocks.Length, function.Blocks.Length);
        Assert.Equal(module.Functions[EverythingFn].Blocks[0].Statements.Select(s => s.ToString()), function.Blocks[0].Statements.Select(s => s.ToString()));
        var call = Assert.IsType<CallTerminator>(function.Blocks[3].Terminator);
        Assert.Equal([new CatchClause(I32, 10), new CatchClause(null, 11)], call.Handlers);
        Assert.Equal(new RequirementRef(0, 0), Assert.IsType<CallTerminator>(function.Blocks[4].Terminator).Required);
        Assert.Equal(-1, Assert.IsType<CallTerminator>(function.Blocks[4].Terminator).Function);
        Assert.Equal(Copy(16), Assert.IsType<CallTerminator>(function.Blocks[5].Terminator).Callee);

        var far = decoded.Functions[FarFn];
        Assert.Equal((true, Linkage.Import, "lib::far", ReflectionLevel.None), (far.IsDeclaration, far.Linkage, far.Symbol, far.Reflect!.Value));
        Assert.Null(far.CallerRegion);

        Assert.Equal(module.Data.Select(d => d.ToString()), decoded.Data.Select(d => d.ToString()));
        Assert.Equal(module.Globals, decoded.Globals);
        Assert.Equal(module.Implementations, decoded.Implementations);
    }

    [Fact]
    public void Positions_are_not_part_of_the_encoding()
    {
        var f = new FunctionBuilder("at", Unit) { Position = new SourcePosition("a.lv", 3, 5) };
        f.Return();
        var built = f.Build();
        Assert.Equal(new SourcePosition("a.lv", 3, 5), built.PositionOf(0, 0));
        var decoded = IrDecoder.Decode(IrEncoder.Encode(new IrModule([], [built])));
        Assert.Null(decoded.Functions[0].Positions);
        Assert.Null(decoded.Functions[0].PositionOf(0, 0));
    }

    [Fact]
    public void Kinds_of_node_the_format_does_not_know_are_refused_by_the_encoder()
    {
        static IrModule With(Statement statement, Terminator? terminator = null, IrType? local = null) =>
            new([], [new IrFunction("f", 0, [new LocalDecl(local ?? IrType.Unit)], [new BasicBlock([statement], terminator ?? new ReturnTerminator())])]);
        Assert.Equal("OddStatement", Assert.Throws<NotSupportedException>(() => IrEncoder.Encode(With(new OddStatement()))).Message);
        Assert.Equal("OddRvalue", Assert.Throws<NotSupportedException>(() => IrEncoder.Encode(With(new AssignStatement(0, new OddRvalue())))).Message);
        Assert.Equal("OddOperand", Assert.Throws<NotSupportedException>(() => IrEncoder.Encode(With(new AssignStatement(0, new OddOperand())))).Message);
        Assert.Equal("OddTerminator", Assert.Throws<NotSupportedException>(() => IrEncoder.Encode(With(new NopStatement(), new OddTerminator()))).Message);
        Assert.Equal("OddType", Assert.Throws<NotSupportedException>(() => IrEncoder.Encode(With(new NopStatement(), local: new OddType()))).Message);
        var constrained = new IrModule([new StructDef("S") { Generics = [new GenericParam("T", new OddConstraint())] }], []);
        Assert.Equal("OddConstraint", Assert.Throws<NotSupportedException>(() => IrEncoder.Encode(constrained)).Message);
    }

    private sealed record OddStatement : Statement;
    private sealed record OddRvalue : Rvalue;
    private sealed record OddOperand : Operand;
    private sealed record OddType : IrType;
    private sealed record OddConstraint : TypeConstraint;
    private sealed record OddTerminator : Terminator
    {
        public override IEnumerable<int> Successors => [];
    }

    // ── Damaged streams ────────────────────────────────────────────

    /// <summary>Every cut and a spread of changed bytes: what is not read and not an <see cref="InvalidDataException"/> with a message.</summary>
    private static List<string> Sweep(byte[] valid, Action<byte[]> read)
    {
        var wrong = new List<string>();
        void Try(string what, byte[] bytes)
        {
            try
            {
                read(bytes);
            }
            catch (InvalidDataException e) when (!string.IsNullOrWhiteSpace(e.Message))
            {
            }
            catch (Exception e)
            {
                wrong.Add($"{what}: {e.GetType().Name}: {e.Message.Split('\n')[0]}");
            }
        }
        for (int at = 0; at < valid.Length; at++)
        {
            Try($"cut at {at}", valid[..at]);
            foreach (byte value in new byte[] { 0x00, 0xFF, 0x7F, 0x88, (byte)(valid[at] ^ 0x10), (byte)(valid[at] ^ 0x01), (byte)(valid[at] + 0x11) })
            {
                var damaged = (byte[])valid.Clone();
                damaged[at] = value;
                Try($"byte {at} = {value:x2}", damaged);
            }
        }
        return wrong;
    }

    [Fact]
    public void Every_damaged_variant_of_the_module_reads_or_is_one_format_error()
    {
        var wrong = Sweep(IrEncoder.Encode(Everything()), bytes => IrDecoder.Decode(bytes));
        Assert.True(wrong.Count == 0, $"{wrong.Count} wrong: {string.Join("; ", wrong.Take(8))}");
    }

    [Fact]
    public void Every_damaged_variant_of_an_object_reads_or_is_one_format_error()
    {
        var obj = new LarvaObject(Everything(), GcConfig.Plugin("mine", GcCapabilities.Tracing | GcCapabilities.Regions))
        {
            Declarations = [new DeclarationFile("geom/point.lv", "struct Point { x: i32, y: i32 }")],
            Dependencies = ["System", "geom"],
            NativeIds = ["0 Point", "1 Shape"],
        };
        var wrong = Sweep(ObjectFile.Write(obj, compress: false), bytes => ObjectFile.Read(bytes));
        Assert.True(wrong.Count == 0, $"uncompressed, {wrong.Count} wrong: {string.Join("; ", wrong.Take(8))}");
        wrong = Sweep(ObjectFile.Write(obj, compress: true), bytes => ObjectFile.Read(bytes));
        Assert.True(wrong.Count == 0, $"compressed, {wrong.Count} wrong: {string.Join("; ", wrong.Take(8))}");
    }

    /// <summary>A stream written by hand; the error of reading it.</summary>
    private static string Refused(Action<NibbleWriter> write)
    {
        NibbleWriter writer = new();
        write(writer);
        byte[] bytes = writer.ToArray();
        return Assert.Throws<InvalidDataException>(() => IrDecoder.Decode(bytes)).Message;
    }

    /// <summary>The same, for an error at the end of what was written: <c>{at}</c> in <paramref name="expected"/> is that position, in nibbles.</summary>
    private static void RefusedAtEnd(string expected, Action<NibbleWriter> write)
    {
        int length = 0;
        string message = Refused(w =>
        {
            write(w);
            length = w.Length;
        });
        Assert.Equal(expected.Replace("{at}", length.ToString()), message);
    }

    /// <summary>The start of a module with one struct, up to its generic parameters.</summary>
    private static NibbleWriter StructStart(NibbleWriter w)
    {
        w.WriteUnsigned(0);         // the module's name
        w.WriteUnsigned(1);         // structs
        w.WriteUnsigned(0);         // its name
        return w;
    }

    /// <summary>The start of a module with one function of <paramref name="locals"/> unit locals, up to the first statement of its only block.</summary>
    private static NibbleWriter FunctionStart(NibbleWriter w, int locals = 1, int statements = 1)
    {
        w.WriteUnsigned(0);         // the module's name
        w.WriteUnsigned(0);         // structs
        w.WriteUnsigned(1);         // functions
        w.WriteUnsigned(0);         // its name
        w.WriteNibble(0);           // flags
        w.WriteNibble(0);           // linkage
        w.WriteUnsigned(0);         // generics
        w.WriteUnsigned(0);         // region parameters
        w.WriteUnsigned(0);         // arguments
        w.WriteUnsigned((ulong)locals);
        for (int l = 0; l < locals; l++)
        {
            w.WriteNibble(0);       // flags
            w.WriteNibble(0);       // ()
        }
        w.WriteUnsigned(0);         // attributes
        w.WriteUnsigned(1);         // blocks
        w.WriteUnsigned((ulong)statements);
        return w;
    }

    /// <summary>A name as the format writes it: its UTF-8 length, then its bytes.</summary>
    private static void Name(NibbleWriter w, string name)
    {
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(name);
        w.WriteUnsigned((ulong)bytes.Length);
        foreach (byte b in bytes)
            w.WriteByte(b);
    }

    /// <summary>What follows a function's blocks in a module without data, globals or implementations.</summary>
    private static void ModuleEnd(NibbleWriter w)
    {
        w.WriteUnsigned(0);
        w.WriteUnsigned(0);
        w.WriteUnsigned(0);
    }

    [Fact]
    public void A_hand_written_minimal_module_is_read()
    {
        NibbleWriter w = new();
        FunctionStart(w, statements: 0).WriteNibble(3); // return
        ModuleEnd(w);
        var module = IrDecoder.Decode(w.ToArray());
        Assert.Equal("fn () -> () {\n    let _0: ();\n\n    bb0: {\n        return;\n    }\n}\n", module.Functions[0].ToString());
        Assert.Empty(IrDecoder.Decode(new byte[3]).Functions); // an empty module: three zero counts and nothing else
    }

    [Fact]
    public void Unknown_tags_are_named_with_their_position()
    {
        // Struct headers.
        RefusedAtEnd("Unknown type group 15 at nibble {at}.", w =>
        {
            StructStart(w).WriteUnsigned(1);    // generics
            w.WriteUnsigned(0);                 // its name
            w.WriteNibble(1);                   // a group constraint
            w.WriteNibble(15);
        });
        RefusedAtEnd("Unknown constraint tag 9 at nibble {at}.", w =>
        {
            StructStart(w).WriteUnsigned(1);
            w.WriteUnsigned(0);
            w.WriteNibble(9);
        });
        RefusedAtEnd("Unknown constraint tag 7 at nibble {at}.", w =>
        {
            StructStart(w).WriteUnsigned(1);
            w.WriteUnsigned(0);
            w.WriteNibble(5);                   // not …
            w.WriteNibble(3);                   // … and of
            w.WriteUnsigned(2);
            w.WriteNibble(0);                   // any,
            w.WriteNibble(7);
        });
        RefusedAtEnd("Unknown linkage 4 at nibble {at}.", w =>
        {
            StructStart(w).WriteUnsigned(0);    // generics
            w.WriteNibble(0);                   // flags
            w.WriteNibble(4);
        });
        Assert.Equal("unknown attribute argument kind 3", Refused(w =>
        {
            StructStart(w).WriteUnsigned(0);
            w.WriteNibble(0);
            w.WriteNibble(0);                   // linkage
            w.WriteUnsigned(0);                 // fields
            w.WriteNibble(0);                   // no base
            w.WriteUnsigned(1);                 // attributes
            w.WriteUnsigned(0);                 // its name
            w.WriteUnsigned(1);                 // arguments
            w.WriteNibble(3);
        }));
        Assert.Equal("corrupt file: Unable to cast object of type 'Larva.IR.PrimitiveType' to type 'Larva.IR.StructType'.", Refused(w =>
        {
            StructStart(w).WriteUnsigned(0);
            w.WriteNibble(0);
            w.WriteNibble(0);
            w.WriteUnsigned(0);
            w.WriteNibble(1);                   // a base …
            w.WriteNibble(4);                   // … that is i32
            w.WriteUnsigned(0);
            w.WriteUnsigned(0);
            ModuleEnd(w);
            w.WriteUnsigned(0);
        }));

        // Function bodies.
        RefusedAtEnd("Unknown statement tag 35 at nibble {at}.", w =>
        {
            FunctionStart(w).WriteNibble(15);   // tags from 15 on are escaped: 15 + 15 + 5
            w.WriteNibble(15);
            w.WriteNibble(5);
            w.WriteUnsigned(0);                 // the target place
            w.WriteUnsigned(0);
        });
        RefusedAtEnd("Unknown unary op 2 at nibble {at}.", w =>
        {
            FunctionStart(w).WriteNibble(2);    // AssignUnary
            w.WriteUnsigned(0);
            w.WriteUnsigned(0);
            w.WriteNibble(2);
        });
        RefusedAtEnd("Unknown allocation kind 3 at nibble {at}.", w =>
        {
            FunctionStart(w).WriteNibble(10);   // AssignAlloc
            w.WriteUnsigned(0);
            w.WriteUnsigned(0);
            w.WriteNibble(8 | 3);               // with a finalizer, kind 3
        });
        RefusedAtEnd("Unknown allocation kind 3 at nibble {at}.", w =>
        {
            FunctionStart(w).WriteNibble(14);   // AssignArray
            w.WriteUnsigned(0);
            w.WriteUnsigned(0);
            w.WriteNibble(3);
        });
        RefusedAtEnd("Unknown operand tag 3 at nibble {at}.", w =>
        {
            FunctionStart(w).WriteNibble(0);    // AssignUse
            w.WriteUnsigned(0);
            w.WriteUnsigned(0);
            w.WriteNibble(3);
        });
        RefusedAtEnd("Unknown projection tag 3 at nibble {at}.", w =>
        {
            FunctionStart(w).WriteNibble(11);   // Free
            w.WriteUnsigned(0);
            w.WriteUnsigned(1);                 // one projection
            w.WriteNibble(3);
        });
        RefusedAtEnd("Unknown terminator tag 9 at nibble {at}.", w =>
        {
            FunctionStart(w, statements: 0).WriteNibble(9);
        });
        Assert.Equal("corrupt file: Constants must have a primitive type, got &(). (Parameter 'type')", Refused(w =>
        {
            FunctionStart(w).WriteNibble(0);
            w.WriteUnsigned(0);
            w.WriteUnsigned(0);
            w.WriteNibble(2);                   // a constant …
            w.WriteNibble(13);                  // … of type &()
            w.WriteNibble(0);
            w.WriteSigned(1);
        }));
        Assert.Equal("corrupt file: 2 does not fit in bool. (Parameter 'bits')", Refused(w =>
        {
            FunctionStart(w).WriteNibble(0);
            w.WriteUnsigned(0);
            w.WriteUnsigned(0);
            w.WriteNibble(2);
            w.WriteNibble(1);                   // bool
            w.WriteSigned(2);
        }));
    }

    [Fact]
    public void Counts_and_numbers_beyond_the_stream_are_refused()
    {
        Assert.Equal("Unexpected end of the stream at nibble 0 (the file is cut short).", Refused(_ => { }));
        RefusedAtEnd("Value 1000 at nibble {at} exceeds stream size.", w =>
        {
            w.WriteUnsigned(0);
            w.WriteUnsigned(1000);              // structs
        });
        RefusedAtEnd("Value 9 at nibble {at} exceeds stream size.", w =>
        {
            w.WriteUnsigned(9);                 // the name's length: more than the two nibbles there are
        });
        Assert.Equal("Varint too long at nibble 22.", Refused(w =>
        {
            for (int i = 0; i < 24; i++)
                w.WriteNibble(0xF);
        }));
        RefusedAtEnd("array length 4294967296 at nibble {at} does not fit.", w =>
        {
            StructStart(w).WriteUnsigned(0);
            w.WriteNibble(0);
            w.WriteNibble(0);
            w.WriteUnsigned(1);                 // fields
            w.WriteNibble(15);                  // extended:
            w.WriteNibble(13);                  // a fixed array
            w.WriteNibble(6);                   // of u8
            w.WriteUnsigned(1UL << 32);
        });
        RefusedAtEnd("size constraint 2147483648 at nibble {at} does not fit.", w =>
        {
            StructStart(w).WriteUnsigned(1);
            w.WriteUnsigned(0);
            w.WriteNibble(6);                   // size <=
            w.WriteUnsigned(1UL << 31);
        });
        // A constant wider than its type: i8 holds 8 bits, the stream gives 40.
        string message = Refused(w =>
        {
            FunctionStart(w).WriteNibble(0);
            w.WriteUnsigned(0);
            w.WriteUnsigned(0);
            w.WriteNibble(2);
            w.WriteNibble(2);                   // i8
            w.WriteSigned(1L << 40);
        });
        Assert.StartsWith("Varint wider than 9 bits at nibble ", message);
        // A global's initial value wider than its type.
        message = Refused(w =>
        {
            w.WriteUnsigned(0);
            w.WriteUnsigned(0);
            w.WriteUnsigned(0);
            w.WriteUnsigned(0);                 // static data
            w.WriteUnsigned(1);                 // globals
            w.WriteUnsigned(0);
            w.WriteNibble(1);                   // bool
            w.WriteUnsigned(1);                 // has an initial value
            w.WriteSigned(1L << 20);
        });
        Assert.StartsWith("Varint wider than 2 bits at nibble ", message);
        message = Refused(w =>
        {
            w.WriteUnsigned(0);
            w.WriteUnsigned(0);
            w.WriteUnsigned(0);
            w.WriteUnsigned(1);                 // static data
            w.WriteNibble(6);                   // of u8
            w.WriteUnsigned(1);
            w.WriteSigned(1L << 20);
        });
        Assert.StartsWith("Varint wider than 9 bits at nibble ", message);
    }

    [Fact]
    public void Types_nested_deeper_than_the_stack_are_refused()
    {
        // 300 000 `&` in a row for a struct's field, and as many `!` for a constraint: no stack could read them.
        string message = Refused(w =>
        {
            StructStart(w).WriteUnsigned(0);
            w.WriteNibble(0);
            w.WriteNibble(0);
            w.WriteUnsigned(1);
            for (int i = 0; i < 300_000; i++)
                w.WriteNibble(13);
        });
        Assert.StartsWith("Nested too deeply at nibble ", message);
        message = Refused(w =>
        {
            StructStart(w).WriteUnsigned(1);
            w.WriteUnsigned(0);
            for (int i = 0; i < 300_000; i++)
                w.WriteNibble(5);
        });
        Assert.StartsWith("Nested too deeply at nibble ", message);
    }

    [Fact]
    public void A_type_nested_as_deep_as_the_reader_accepts_can_be_printed()
    {
        // The deepest `&&&…&()` struct field this thread's stack reads.
        for (int depth = 30_000; depth > 0; depth -= 20)
        {
            NibbleWriter w = new();
            StructStart(w).WriteUnsigned(0);    // generics
            w.WriteNibble(0);                   // flags
            w.WriteNibble(0);                   // linkage
            w.WriteUnsigned(1);                 // fields
            for (int i = 0; i < depth; i++)
                w.WriteNibble(13);              // &
            w.WriteNibble(0);                   // ()
            w.WriteNibble(0);                   // no base
            w.WriteUnsigned(0);                 // attributes
            w.WriteUnsigned(0);                 // field attributes
            ModuleEnd(w);
            w.WriteUnsigned(0);
            IrModule module;
            try
            {
                module = IrDecoder.Decode(w.ToArray());
            }
            catch (InvalidDataException)
            {
                continue; // nested too deeply: refused, as it should be
            }
            Assert.Equal(depth + 2, module.Structs[0].Fields[0].ToString().Length);
            Assert.Contains(new string('&', depth) + "()", module.ToString());
            return;
        }
    }

    [Fact]
    public void Indexes_of_a_decoded_module_are_checked_against_its_tables()
    {
        static IrModule Body(Statement? statement, Terminator? terminator = null, int locals = 2, IrType? local = null) =>
            new([], [new IrFunction("f", 0, [.. Enumerable.Repeat(new LocalDecl(local ?? IrType.I32), locals)], [new BasicBlock(statement is null ? [] : [statement], terminator ?? new ReturnTerminator())])]);
        static string Invalid(IrModule module)
        {
            string message = Assert.Throws<InvalidDataException>(() => IrDecoder.Validate(module)).Message;
            // The same module through a file says the same.
            Assert.Equal(message, Assert.Throws<InvalidDataException>(() => IrDecoder.Decode(IrEncoder.Encode(module))).Message);
            return message;
        }

        IrDecoder.Validate(Everything());
        Assert.Equal("struct 4 is out of range (the module has 0).", Invalid(Body(null, local: IrType.Box(IrType.Struct(4)))));
        Assert.Equal("struct 1 is out of range (the module has 1).", Invalid(new IrModule([new StructDef("S", IrType.Struct(0), IrType.ArrayOf(IrType.Struct(1)))], [])));
        Assert.Equal("struct 2 is out of range (the module has 1).", Invalid(new IrModule([new StructDef("S") { Base = new StructType(2) }], [])));
        Assert.Equal("struct 3 is out of range (the module has 1).", Invalid(new IrModule([new StructDef("S") { Generics = [new GenericParam("T", TypeConstraint.Exact(IrType.Struct(3)))] }], [])));
        Assert.Equal("struct 5 is out of range (the module has 1).", Invalid(new IrModule([new StructDef("S") { Attributes = [new IrAttribute("a", [new TypeArgument(IrType.Struct(5))])] }], [])));
        Assert.Equal("struct 6 is out of range (the module has 0).", Invalid(new IrModule([], []) { Globals = [new GlobalDef("g", IrType.Struct(6))] }));
        Assert.Equal("struct 7 is out of range (the module has 0).", Invalid(Body(new AssignStatement(0, Rvalue.SizeOf(IrType.Struct(7))))));
        Assert.Equal("struct 8 is out of range (the module has 0).", Invalid(Body(null, new ThrowTerminator(Int(1)) { Handlers = [new CatchClause(IrType.Struct(8), 0)] })));
        Assert.Equal("function 3 is out of range (the module has 1).", Invalid(Body(null, new CallTerminator(3, [], 0, 0))));
        Assert.Equal("function 1 is out of range (the module has 1).", Invalid(Body(new AssignStatement(0, Rvalue.FunctionRef(1)))));
        Assert.Equal("function 2 is out of range (the module has 1).", Invalid(Body(new AssignStatement(0, Rvalue.Instances(2)))));
        Assert.Equal("function 5 is out of range (the module has 0).", Invalid(new IrModule([], []) { Implementations = [new Implementation("add", 5)] }));
        Assert.Equal("global 0 is out of range (the module has 0).", Invalid(Body(new AssignStatement(0, Rvalue.ReadGlobal(0)))));
        Assert.Equal("global 4 is out of range (the module has 0).", Invalid(Body(new StoreGlobalStatement(4, Int(1)))));
        Assert.Equal("static data 2 is out of range (the module has 0).", Invalid(Body(new AssignStatement(0, Rvalue.Static(2)))));
        Assert.Equal("`f`: local 2 is out of range (the module has 2).", Invalid(Body(new AssignStatement(2, Int(1)))));
        Assert.Equal("`f`: local 9 is out of range (the module has 2).", Invalid(Body(new AssignStatement(0, Copy(9)))));
        Assert.Equal("`f`: local 3 is out of range (the module has 2).", Invalid(Body(new StorageLiveStatement(3))));
        Assert.Equal("`f`: local 4 is out of range (the module has 2).", Invalid(Body(new StorageDeadStatement(4))));
        Assert.Equal("`f`: local 5 is out of range (the module has 2).", Invalid(Body(null, new IfTerminator(Copy(5), 0, 0))));
        Assert.Equal("`f`: local 6 is out of range (the module has 2).", Invalid(Body(null, new CallTerminator(0, [], 6, 0))));
        Assert.Equal("`f`: block 1 is out of range (the module has 1).", Invalid(Body(null, new GotoTerminator(1))));
        Assert.Equal("`f`: block 7 is out of range (the module has 1).", Invalid(Body(null, new SwitchTerminator(Int(0), [0, 7], 0))));
        Assert.Equal("`f`: block 2 is out of range (the module has 1).", Invalid(Body(null, new ResumeTerminator { Handlers = [new CatchClause(null, 2)] })));
        Assert.Equal("`f` has 3 arguments but 2 locals.", Invalid(Body(null) with { Functions = [Body(null).Functions[0] with { ArgumentCount = 3 }] }));
    }

    // ── Object files ───────────────────────────────────────────────

    [Fact]
    public void An_object_keeps_its_gc_mode_declarations_dependencies_and_native_ids()
    {
        var obj = new LarvaObject(Everything(), GcConfig.Plugin("mine", GcCapabilities.Tracing | GcCapabilities.Regions))
        {
            Declarations = [new DeclarationFile("geom/point.lv", "struct Point { x: i32, y: i32 }\n"), new DeclarationFile("empty.lv", "")],
            Dependencies = ["System", "geom"],
            NativeIds = ["0 Point", "1 Shape"],
        };
        foreach (bool compress in new[] { false, true })
        {
            byte[] file = ObjectFile.Write(obj, compress);
            Assert.Equal("LRVO"u8.ToArray(), file[..4]);
            Assert.Equal((ObjectFile.Version, compress ? 1 : 0), (file[4], file[5]));
            var read = ObjectFile.Read(file);
            Assert.Equal(obj.Module.ToString(), read.Module.ToString());
            Assert.Equal(new GcConfig(GcMode.Plugin, GcCapabilities.Tracing | GcCapabilities.Regions, "mine"), read.Gc);
            Assert.Equal(obj.Declarations, read.Declarations);
            Assert.Equal(obj.Dependencies, read.Dependencies);
            Assert.Equal(obj.NativeIds, read.NativeIds);
        }
        Assert.True(ObjectFile.Write(obj, compress: true).Length < ObjectFile.Write(obj, compress: false).Length);

        // A plain object: no plugin name, nothing after the module, and no native ids (null, not empty).
        var plain = ObjectFile.Read(ObjectFile.Write(new LarvaObject(new IrModule([], []) { Name = "m" }, GcConfig.RefCount)));
        Assert.Equal((GcConfig.RefCount, "m"), (plain.Gc, plain.Module.Name));
        Assert.Empty(plain.Declarations);
        Assert.Empty(plain.Dependencies);
        Assert.Null(plain.NativeIds);
        var none = ObjectFile.Read(ObjectFile.Write(new LarvaObject(new IrModule([], []), GcConfig.Manual) { NativeIds = [] }));
        Assert.Empty(none.NativeIds!);
        // Too small to be worth compressing: stored as it is.
        Assert.Equal(0, ObjectFile.Write(new LarvaObject(new IrModule([], []), GcConfig.Manual), compress: true)[5]);

        string folder = TestEnvironment.TempFolder("objects");
        string path = Path.Combine(folder, "everything" + ObjectFile.Extension);
        ObjectFile.Save(obj, path);
        Assert.Equal(".lvo", Path.GetExtension(path));
        Assert.Equal(obj.Dependencies, ObjectFile.Load(path).Dependencies);
        Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public void Older_object_versions_are_still_read()
    {
        // An empty module has no attributes, so its encoding is the same in every version.
        NibbleWriter payload = new();
        payload.WriteNibble((int)GcMode.Arena);
        payload.WriteUnsigned((ulong)GcCapabilities.Regions);
        Name(payload, "");
        IrEncoder.Encode(payload, new IrModule([], []) { Name = "old" });
        int moduleEnd = payload.Length;
        payload.WriteUnsigned(1);                   // declarations
        Name(payload, "a.lv");
        Name(payload, "fn a();");
        payload.WriteUnsigned(1);                   // dependencies
        Name(payload, "System");
        byte[] bytes = payload.ToArray();

        var first = ObjectFile.Read([.. "LRVO"u8, 1, .. bytes]);
        Assert.Equal(("old", GcConfig.Arena), (first.Module.Name, first.Gc));
        Assert.Empty(first.Declarations); // version 1 has nothing after the module
        Assert.Empty(first.Dependencies);
        Assert.True(moduleEnd < bytes.Length * 2);

        var second = ObjectFile.Read([.. "LRVO"u8, 2, 0, .. bytes]);
        Assert.Equal("old", second.Module.Name);
        Assert.Equal([new DeclarationFile("a.lv", "fn a();")], second.Declarations);
        Assert.Equal(["System"], second.Dependencies);
        Assert.Null(second.NativeIds);
    }

    [Fact]
    public void Files_that_are_not_objects_are_refused_by_name()
    {
        byte[] valid = ObjectFile.Write(new LarvaObject(Everything(), GcConfig.Default), compress: false);
        byte[] packed = ObjectFile.Write(new LarvaObject(Everything(), GcConfig.Default), compress: true);
        static string Refuse(byte[] file) => Assert.Throws<InvalidDataException>(() => ObjectFile.Read(file)).Message;

        Assert.Equal("not a Larva object (missing LRVO header)", Refuse([]));
        Assert.Equal("not a Larva object (missing LRVO header)", Refuse("LRVO"u8.ToArray()));
        Assert.Equal("not a Larva object (missing LRVO header)", Refuse([.. "LRVA"u8, 3, 0, 0, 0]));
        Assert.Equal("not a Larva object (missing LRVO header)", Refuse(ModuleFile.Write(Compiler.Compile(BasicProgram.Module()).Il!)));
        Assert.Equal("unsupported object version 0 (expected 4)", Refuse([.. "LRVO"u8, 0, 0]));
        Assert.Equal("unsupported object version 5 (expected 4)", Refuse([.. "LRVO"u8, 5, .. valid[5..]]));
        Assert.Equal("corrupt Larva object (bad flags)", Refuse([.. "LRVO"u8, 3]));
        Assert.Equal("corrupt Larva object (bad flags)", Refuse([.. "LRVO"u8, 3, 2, .. valid[6..]]));
        Assert.Equal("corrupt Larva object (its compressed data does not decode)", Refuse([.. "LRVO"u8, 3, 1, .. valid[6..]]));
        Assert.Equal("Unexpected end of the stream at nibble 0 (the file is cut short).", Refuse([.. "LRVO"u8, 3, 0]));
        Assert.Equal("Unexpected end of the stream at nibble 0 (the file is cut short).", Refuse([.. "LRVO"u8, 3, 1]));
        Assert.StartsWith("Unexpected end of the stream at nibble ", Refuse(valid[..(valid.Length / 2)]));
        // Half of the compressed bytes: whatever decodes is a module cut short.
        var cut = Assert.Throws<InvalidDataException>(() => ObjectFile.Read(packed[..(packed.Length / 2)]));
        Assert.False(string.IsNullOrWhiteSpace(cut.Message));

        // The same errors from a file.
        string folder = TestEnvironment.TempFolder("objects");
        string path = Path.Combine(folder, "bad.lvo");
        File.WriteAllBytes(path, [1, 2, 3, 4, 5, 6]);
        Assert.Equal("not a Larva object (missing LRVO header)", Assert.Throws<InvalidDataException>(() => ObjectFile.Load(path)).Message);
        Assert.Throws<FileNotFoundException>(() => ObjectFile.Load(Path.Combine(folder, "missing.lvo")));
        Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public void An_object_with_an_index_out_of_range_is_refused_when_read()
    {
        var module = new IrModule([], []) { Globals = [new GlobalDef("g", IrType.Struct(2))] };
        byte[] file = ObjectFile.Write(new LarvaObject(module, GcConfig.Default));
        Assert.Equal("struct 2 is out of range (the module has 0).", Assert.Throws<InvalidDataException>(() => ObjectFile.Read(file)).Message);
    }

    [Fact]
    public void Imported_modules_are_the_owners_of_the_import_symbols()
    {
        Assert.Equal(["geom", "lib"], ObjectFile.ImportedModules(Everything()));
        Assert.Equal(["geom"], ObjectFile.ImportedModules(LinkerPrograms.App()));
        Assert.Empty(ObjectFile.ImportedModules(LinkerPrograms.Geom()));
        var nested = new IrModule([new StructDef("S") { Linkage = Linkage.Import, Symbol = "a::b::S" }], [])
        {
            Globals = [new GlobalDef("g", I32) { Linkage = Linkage.Import, Symbol = "Zeta::g" }, new GlobalDef("h", I32) { Linkage = Linkage.Import, Symbol = "a::h" }],
        };
        Assert.Equal(["Zeta", "a"], ObjectFile.ImportedModules(nested)); // ordinal order, each once
    }

    // ── Module files ───────────────────────────────────────────────

    [Fact]
    public void Files_that_are_not_modules_are_refused_by_name()
    {
        byte[] valid = ModuleFile.Write(Compiler.Compile(BasicProgram.Module()).Il!);
        static string Refuse(byte[] file) => Assert.Throws<InvalidDataException>(() => ModuleFile.Read(file)).Message;
        Assert.Equal("LRVA"u8.ToArray(), valid[..4]);
        Assert.Equal("not a Larva module (missing LRVA header)", Refuse([]));
        Assert.Equal("not a Larva module (missing LRVA header)", Refuse([.. "LRVO"u8, .. valid[4..]]));
        Assert.Equal($"unsupported module version 200 (expected {valid[4]})", Refuse([.. "LRVA"u8, 200, .. valid[5..]]));
        var read = ModuleFile.Read(valid);
        Assert.Equal(valid, ModuleFile.Write(read));
    }
}
