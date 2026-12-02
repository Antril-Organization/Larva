using System.Collections;
using System.Numerics;
using System.Reflection;
using Larva.Hir;

namespace Larva.Hir.Tests;

/// <summary>
/// An assembly with one of everything the <c>.lva</c> format holds: <see cref="HirTests.Sample"/>, and on top of it
/// every type kind and flag, every access, every member kind and flag, every constraint, every constant, every type
/// shape, every operator and conversion, and the statements, expressions and patterns the sample leaves out.
/// </summary>
internal static class HirEverything
{
    public static HirAssembly Build()
    {
        var a = HirTests.Sample();
        var I = HirType.I32;
        a.Version = [4, 0, 0, 7];
        a.References.Add(new AssemblyRef("Extra.Lib", [3, 1, 4]));
        var str = HirType.Named(a.Reference("System.Core", "System", "String"));
        var obj = HirType.Named(a.Reference("System.Core", "System", "Any"));
        var widget = a.Reference("Extra.Lib", "Extra", "Widget", 2);
        var widgetField = a.Reference(new MemberRef(MemberKind.Field, widget, "Size", 0, [], I));
        var widgetEvent = a.Reference(new MemberRef(MemberKind.Event, widget, "Resized", 0, [], new FuncType([I], HirType.Void)));
        var widgetProperty = a.Reference(new MemberRef(MemberKind.Property, widget, "Item", 0, [I, str], str));
        var widgetMethod = a.Reference(new MemberRef(MemberKind.Method, widget, "Map", 2, [new GenericParamType(GenericOwner.Method, 1)], new GenericParamType(GenericOwner.Method, 0)));
        a.Files.Add("Sample/Other file.ant");
        a.Resources.Add(new HirResource("empty", []));
        a.Resources.Add(new HirResource("data/blob.bin", [7]));
        a.LanguageData.Add(new HirResource("antril.templates", [9, 8, 7, 0, 255]));
        a.LanguageData.Add(new HirResource("antril.empty", []));

        // An attribute with every kind of constant as an argument (the sample's Note type is type 0, its constructor method 0).
        var everyConstant = new HirAttribute(MemberToken.Def(0, 0), [
            new NullConstant(), new BoolConstant(false), new BoolConstant(true), new CharConstant(0x1F600), new StringConstant(""),
            new TypeConstant(new ArrayType(str, 2)), new IntegerConstant(long.MinValue, Primitive.I64), new IntegerConstant(ulong.MaxValue, Primitive.U64),
            new IntegerConstant(-BigInteger.Pow(2, 200), Primitive.I256), FloatConstant.Of(2.5f), new FloatConstant(BigInteger.Pow(2, 100), Primitive.F128),
            new ArrayConstant(new ArrayType(I), [new ArrayConstant(I, [HirConstant.Int(1)]), new ArrayConstant(I, [])]),
        ])
        {
            Named = [("Tag", new StringConstant("t\t\\")), ("Kind", new TypeConstant(HirType.Void))],
        };
        a.Attributes.Add(everyConstant);

        // A bitflag enum, and an enum over strings (its members keep their texts).
        var modes = new TypeDef { Namespace = "Sample", Name = "Modes", Kind = TypeKind.Bitflags, Underlying = new PrimitiveType(Primitive.U32), Access = Access.Internal, Doc = "The modes.\nSecond line." };
        var modesType = HirType.Named(a.Add(modes));
        modes.AddField(new FieldDef("Read", modesType) { Flags = FieldFlags.Static | FieldFlags.Const, Value = new EnumConstant(modesType, 1), Doc = "Reads.", Location = new SourceLocation(1, 4, 5) });
        modes.AddField(new FieldDef("Write", modesType) { Flags = FieldFlags.Static | FieldFlags.Const, Value = new EnumConstant(modesType, 2) });
        var word = new TypeDef { Namespace = "Sample", Name = "Word", Kind = TypeKind.Enum, Underlying = str };
        var wordType = HirType.Named(a.Add(word));
        word.AddField(new FieldDef("Hello", wordType) { Flags = FieldFlags.Static | FieldFlags.Const, Value = new EnumConstant(wordType, 0, "hello") });

        // A type per type flag.
        foreach (var flag in Enum.GetValues<TypeFlags>())
        {
            if (flag != TypeFlags.None)
                a.Add(new TypeDef { Namespace = "Sample.Flags", Name = "Is" + flag, Kind = TypeKind.Class, Flags = flag, Underlying = flag is TypeFlags.Primitive or TypeFlags.Extension ? I : null });
        }

        var all = new TypeDef { Namespace = "Sample", Name = "Everything", Kind = TypeKind.Class, Access = Access.Friendly, Doc = "Everything.", Location = new SourceLocation(1, 1, 1) };
        var allToken = a.Add(all);
        var allType = HirType.Named(allToken);
        a.Add(new TypeDef { Namespace = "Sample", Name = "Everything.Inner", Kind = TypeKind.Struct, DeclaringType = allToken.Index, Access = Access.Private });
        all.Attributes.Add(everyConstant);

        // Type parameters: one per constraint kind, and one with every list.
        foreach (var kind in Enum.GetValues<ConstraintKinds>())
        {
            if (kind != ConstraintKinds.None)
                all.Generics.Add(new GenericParam("K" + kind) { Kinds = kind });
        }
        all.Generics.Add(new GenericParam("Full", Variadic: true)
        {
            Types = [obj], OneOf = [I, str], ConvertsTo = [HirType.I64], ConvertsFrom = [HirType.U8, I], Constructors = [[I, str], []], FixedSize = 16, Default = str,
            Operators = [new OperatorRequirement("-", [new GenericParamType(GenericOwner.Type, 0)], HirType.Bool)],
        });

        // Fields: one per access, one per flag, one per shape of type.
        foreach (var access in Enum.GetValues<Access>())
            all.AddField(new FieldDef("f" + access, I) { Access = access });
        foreach (var flag in Enum.GetValues<FieldFlags>())
        {
            if (flag != FieldFlags.None)
                all.AddField(new FieldDef("is" + flag, flag == FieldFlags.InPlace ? new ArrayType(I) : I) { Flags = flag });
        }
        var shapes = new HirType[]
        {
            new ArrayType(I, 3), new InlineArrayType(HirType.U8, 2, new GenericParamType(GenericOwner.Type, 0)), new InlineArrayType(I, 9),
            new NullableType(new NullableType(I)), new ReferenceType(I, false), new ReferenceType(str, true), new PointerType(I, false), new PointerType(new PointerType(HirType.Void)),
            new FuncType([], HirType.Void), new FuncType([I, str], new FuncType([I], I)), new NativeFuncType([], HirType.Void), new NativeFuncType([new PointerType(HirType.U8)], I),
            new GenericParamType(GenericOwner.Method, 3), new PackExpansionType(new ArrayType(new GenericParamType(GenericOwner.Type, 1))),
            HirType.Named(widget, I, HirType.Named(widget, str, obj)),
        };
        for (int k = 0; k < shapes.Length; k++)
            all.AddField(new FieldDef("shape" + k, shapes[k]) { Attributes = k == 0 ? [everyConstant] : [], Location = new SourceLocation(1, 20 + k, 3), Doc = k == 1 ? "A shape." : null });

        // Methods: one per kind, one per flag; parameters with every flag.
        foreach (var kind in Enum.GetValues<MethodKind>())
            all.AddMethod(new MethodDef("kind" + kind, HirType.Void) { Kind = kind, Access = Access.Inherited, Body = new HirBody([], new BlockStmt([])) });
        foreach (var flag in Enum.GetValues<MethodFlags>())
        {
            if (flag != MethodFlags.None)
                all.AddMethod(new MethodDef("is" + flag, I, new Parameter("x", I)) { Flags = flag, Doc = "Is " + flag, ExternName = flag == MethodFlags.Extern ? "sys.x" : null, Library = flag == MethodFlags.Import ? "libc.so.6" : null });
        }
        var documented = new MethodDef("Documented", new ArrayType(str),
            new Parameter("first", I) { Flags = ParameterFlags.Optional, Default = HirConstant.Int(3) },
            new Parameter("rest", new ArrayType(str)) { Flags = ParameterFlags.Params | ParameterFlags.Optional, Default = new NullConstant(), Attributes = [everyConstant] })
        {
            Access = Access.File, Doc = "Does it.", Location = new SourceLocation(1, 50, 9), Flags = MethodFlags.Static | MethodFlags.Inline | MethodFlags.Unsafe,
        };
        documented.Generics.Add(new GenericParam("A") { Kinds = ConstraintKinds.Copy | ConstraintKinds.Unmanaged, Types = [allType] });
        documented.Generics.Add(new GenericParam("B", Variadic: true));
        int documentedIndex = all.AddMethod(documented);

        // Properties, events and operators with everything they have.
        all.Properties.Add(new PropertyDef("Item", str)
        {
            Indices = [I, str], Getter = 0, Setter = 1, Flags = MemberFlags.Virtual | MemberFlags.Abstract, Access = Access.Inherited,
            Attributes = [everyConstant], Location = new SourceLocation(0, 60, 2), Doc = "The item.",
        });
        all.Properties.Add(new PropertyDef("Count", I) { Flags = MemberFlags.Static | MemberFlags.Override });
        all.Events.Add(new EventDef("Changed", new FuncType([], HirType.Void)) { Adder = 2, Remover = 3, Flags = MemberFlags.Static, Access = Access.Internal, Attributes = [everyConstant] });
        all.Events.Add(new EventDef("Closed", new FuncType([I], HirType.Void)));
        all.Operators.Add(new OperatorDef("!", Fixity.Prefix, 0) { Precedence = -3, Associativity = Associativity.None });
        all.Operators.Add(new OperatorDef("++", Fixity.Postfix, 1) { Precedence = 0, Associativity = Associativity.Left });
        all.Operators.Add(new OperatorDef("<=>", Fixity.Binary, 2) { Precedence = 1000, Associativity = Associativity.Right });

        // The body: what the sample's Main leaves out.
        var locals = new List<HirLocal>();
        int Local(string name, HirType type, bool mutable = true) { locals.Add(new HirLocal(name, type, mutable)); return locals.Count - 1; }
        int i = Local("i", I), grid = Local("grid", new ArrayType(I, 3)), s = Local("s", str, mutable: false), o = Local("o", allType), rest = Local("rest", new ArrayType(I));
        int f = Local("f", new FuncType([I], I)), x = Local("x", I), n = Local("n", new NullableType(I));
        LiteralExpr Int(int v) => new(HirConstant.Int(v), I);
        LocalExpr L(int l) => new(l, locals[l].Type);
        var True = new LiteralExpr(new BoolConstant(true), HirType.Bool);
        var statements = new List<Stmt> { new LocalStmt(i, null), new LocalStmt(x, Int(1)) { At = new SourceLocation(1, 2, 3) } };
        foreach (var op in Enum.GetValues<UnaryOp>())
            statements.Add(new ExprStmt(new UnaryExpr(op, L(i), I)));
        foreach (var op in Enum.GetValues<BinaryOp>())
        {
            statements.Add(new ExprStmt(new BinaryExpr(op, L(i), Int(2), I)));
            statements.Add(new ExprStmt(new AssignExpr(L(i), Int(2), I) { Compound = op }));
            statements.Add(new ExprStmt(new IsExpr(L(i), new RelationalPattern(op, HirConstant.Int(7)), HirType.Bool)));
        }
        foreach (var kind in Enum.GetValues<ConversionKind>())
            statements.Add(new ExprStmt(new ConvertExpr(L(i), kind, HirType.I64) { Method = kind == ConversionKind.User ? widgetMethod : null }));
        foreach (var primitive in Enum.GetValues<Primitive>())
        {
            HirConstant value = primitive.IsFloat() ? new FloatConstant(0x3C00, primitive) : primitive == Primitive.Bool ? new BoolConstant(false)
                : primitive == Primitive.Char ? new CharConstant('x') : primitive == Primitive.Void ? new NullConstant() : new IntegerConstant(primitive.IsSigned() ? -5 : 5, primitive);
            statements.Add(new ExprStmt(new LiteralExpr(value, HirType.Of(primitive))));
        }
        statements.AddRange([
            new ExprStmt(new LiteralExpr(new EnumConstant(wordType, 0, "hello"), wordType)),
            new ExprStmt(new LiteralExpr(new EnumConstant(modesType, 3), modesType)),
            new ExprStmt(new ArrayLengthExpr(L(grid), HirType.I64)),
            new ExprStmt(new ArrayLengthExpr(L(grid), I) { Dimension = Int(2) }),
            new ExprStmt(new ResourceExpr("data/blob.bin", new ArrayType(HirType.U8))),
            new ExprStmt(new CheckedExpr(new BinaryExpr(BinaryOp.Add, L(i), Int(1), I), true, I)),
            new ExprStmt(new CheckedExpr(L(i), false, I)),
            new CheckedStmt(new BlockStmt([new ExprStmt(L(i))]), true),
            new CheckedStmt(new BlockStmt([]), false) { At = new SourceLocation(0, 7, 7) },
            new ExprStmt(new ThisExpr(allType)),
            new ExprStmt(new FieldExpr(null, widgetField, I, [I, str])),
            new ExprStmt(new FieldExpr(L(o), widgetField, I, [])),
            new ExprStmt(new PropertyExpr(null, widgetProperty, [Int(1), L(s)], str)),
            new ExprStmt(new LambdaExpr([x], new BlockStmt([new ReturnStmt(L(x))]), locals[f].Type) { Async = true }),
            new ExprStmt(new LambdaExpr([], new ExprStmt(Int(1)), new FuncType([], HirType.Void))),
            new ExprStmt(new MethodRefExpr(L(o), widgetMethod, [I, str], new FuncType([str], I))),
            new ExprStmt(new CallExpr(L(o), widgetMethod, [I, str], [L(s)], I) { NonVirtual = false }),
            new ExprStmt(new NewExpr(MemberToken.Def(allToken.Index, 0), [Int(1)], [new MemberInit(widgetProperty, Int(2), MemberKind.Property), new MemberInit(widgetEvent, L(f), MemberKind.Event), new MemberInit(widgetField, Int(3))], allType)),
            new ExprStmt(new WithExpr(L(o), [new MemberInit(widgetProperty, L(s), MemberKind.Property)], allType)),
            new ExprStmt(new RangeExpr(null, Int(4), false, obj)),
            new ExprStmt(new RangeExpr(null, null, true, obj)),
            new ExprStmt(new InterpolatedExpr([new InterpolationPart(L(i)), new InterpolationPart(L(s), "", 12)], str)),
            new ExprStmt(new InterpolatedExpr([], str)),
            new ExprStmt(new DerefExpr(new BorrowExpr(L(i), false, new ReferenceType(I, false)), I)),
            new ExprStmt(new CoalesceExpr(L(n), new ConvertExpr(Int(0), ConversionKind.Wrap, locals[n].Type), locals[n].Type)),
            new ExprStmt(new IsExpr(L(o), new PropertyPattern(null, [new PropertySubpattern(widgetProperty, new DiscardPattern(), MemberKind.Property), new PropertySubpattern(widgetEvent, new TypePattern(str), MemberKind.Event)]), HirType.Bool)),
            new ExprStmt(new IsExpr(L(o), new PropertyPattern(allType, []), HirType.Bool)),
            new ExprStmt(new IsExpr(L(o), new PositionalPattern(null, widgetMethod, []), HirType.Bool)),
            new ExprStmt(new IsExpr(L(rest), new ListPattern([]), HirType.Bool)),
            new ExprStmt(new IsExpr(L(rest), new ListPattern([new ConstantPattern(HirConstant.Int(1))], 1), HirType.Bool)),
            new ExprStmt(new IsExpr(L(rest), new ListPattern([new BindingPattern(x, new BindingPattern(i, null)), new DiscardPattern()], 0, rest), HirType.Bool)),
            new ExprStmt(new IsExpr(L(i), new RangePattern(new CharConstant('a'), new CharConstant('z'), false), HirType.Bool)),
            new ExprStmt(new IsExpr(L(o), new ConstantPattern(new NullConstant()), HirType.Bool)),
            new IfStmt(True, new ExprStmt(Int(1)), null),
            new DoWhileStmt(new BreakStmt(4), True, 4),
            new ForStmt([], null, [], new ContinueStmt(), -1),
            new ForeachStmt(x, L(rest), new BlockStmt([]), 5) { At = new SourceLocation(1, 9, 9) },
            new SwitchStmt(L(i), [], 6),
            new TryStmt(new BlockStmt([]), [], null),
            new TryStmt(new BlockStmt([]), [new CatchClause(null, x, null, new BlockStmt([]))], new BlockStmt([])),
            new UsingStmt(o, new DefaultExpr(allType), new ExprStmt(L(o))),
            new RegionStmt(new BlockStmt([])),
            new UnsafeStmt(new BlockStmt([new DeleteStmt(L(o))])),
            new YieldStmt(Int(1)),
            new ThrowStmt(null),
            new ReturnStmt(null),
        ]);
        all.AddMethod(new MethodDef("Body", HirType.Void) { Body = new HirBody([.. locals], new BlockStmt([.. statements])), Flags = MethodFlags.Iterator });
        _ = documentedIndex;
        return a;
    }
}

/// <summary>
/// Walks and compares HIR by reflection (every public property and field, lists and arrays in order), so a comparison
/// misses nothing the model has, whatever is added to it later.
/// </summary>
internal static class HirGraph
{
    private static bool IsLeaf(Type type) => type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(BigInteger);

    private static IEnumerable<(string Name, object? Value)> Members(object o)
    {
        var type = o.GetType();
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetIndexParameters().Length == 0 && property.CanRead && property.Name != nameof(MethodDef.BodyPending))
                yield return (property.Name, property.GetValue(o));
        }
        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
            yield return (field.Name, field.GetValue(o));
    }

    /// <summary>Every object and value reachable from <paramref name="root"/>.</summary>
    public static void Walk(object? root, Action<object> visit)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        void Go(object? o)
        {
            if (o is null)
                return;
            visit(o);
            var type = o.GetType();
            if (IsLeaf(type))
                return;
            if (!type.IsValueType && !seen.Add(o))
                return;
            if (o is IEnumerable list)
            {
                foreach (var item in list)
                    Go(item);
                return;
            }
            foreach (var (_, value) in Members(o))
                Go(value);
        }
        Go(root);
    }

    /// <summary>Where two graphs first differ (a path and the two values), or null when they are the same.</summary>
    public static string? Difference(object? a, object? b, string path = "assembly")
    {
        if (a is null || b is null)
            return a is null && b is null ? null : $"{path}: {a ?? "null"} vs {b ?? "null"}";
        var type = a.GetType();
        if (type != b.GetType())
            return $"{path}: a {type.Name} vs a {b.GetType().Name}";
        if (IsLeaf(type))
            return a.Equals(b) ? null : $"{path}: {a} vs {b}";
        if (a is IEnumerable listA)
        {
            var x = listA.Cast<object?>().ToList();
            var y = ((IEnumerable)b).Cast<object?>().ToList();
            if (x.Count != y.Count)
                return $"{path}: {x.Count} items vs {y.Count}";
            for (int i = 0; i < x.Count; i++)
            {
                if (Difference(x[i], y[i], $"{path}[{i}]") is { } inner)
                    return inner;
            }
            return null;
        }
        var membersB = Members(b).ToDictionary(m => m.Name, m => m.Value);
        foreach (var (name, value) in Members(a))
        {
            if (Difference(value, membersB[name], $"{path}.{name}") is { } inner)
                return inner;
        }
        return null;
    }
}
