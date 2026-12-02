using System.Numerics;
using Larva.Hir.Encoding;
using Larva.Hir.Text;

namespace Larva.Hir.Tests;

/// <summary>
/// The HIR model on its own: primitives and tokens, structural equality of types and references, substitution of type
/// parameters, the walker that visits a body, and what the text form writes for the declarations the samples do not print.
/// </summary>
public sealed class HirModelTests : CheckedTest
{
    private static readonly HirType I = HirType.I32;

    [Fact]
    public void Primitives_have_their_widths_groups_and_keywords()
    {
        var bits = new Dictionary<Primitive, int>
        {
            [Primitive.Void] = 0, [Primitive.Bool] = 1, [Primitive.Char] = 32,
            [Primitive.I8] = 8, [Primitive.I16] = 16, [Primitive.I32] = 32, [Primitive.I64] = 64, [Primitive.I128] = 128, [Primitive.I256] = 256,
            [Primitive.U8] = 8, [Primitive.U16] = 16, [Primitive.U32] = 32, [Primitive.U64] = 64, [Primitive.U128] = 128, [Primitive.U256] = 256,
            [Primitive.F16] = 16, [Primitive.F32] = 32, [Primitive.F64] = 64, [Primitive.F128] = 128, [Primitive.F256] = 256,
        };
        foreach (var p in Enum.GetValues<Primitive>())
        {
            Check($"{p} is {bits[p]} bits wide", p.Bits() == bits[p], p.Bits().ToString());
            string name = p.ToString();
            Check($"{p}: integer, signed, float by its name", p.IsInteger() == (name[0] is 'I' or 'U') && p.IsSigned() == (name[0] == 'I') && p.IsFloat() == (name[0] == 'F'));
            Check($"{p}'s keyword is its name in lower case", p.Keyword() == name.ToLowerInvariant(), p.Keyword());
        }
        Check("the shared types are the ones Of gives", ReferenceEquals(HirType.Of(Primitive.Void), HirType.Void) && ReferenceEquals(HirType.Of(Primitive.Bool), HirType.Bool)
            && ReferenceEquals(HirType.Of(Primitive.I32), HirType.I32) && ReferenceEquals(HirType.Of(Primitive.I64), HirType.I64));
        Check("any other primitive is equal by its kind", HirType.Of(Primitive.U8) == HirType.U8 && HirType.Of(Primitive.F64) == HirType.F64 && HirType.Of(Primitive.Char) == HirType.Char && HirType.Of(Primitive.U8) != HirType.Of(Primitive.I8));
    }

    [Fact]
    public void Tokens_say_what_they_name()
    {
        Check("a type definition", TypeToken.Def(3) is { IsDefinition: true, Index: 3, Value: 3 } && TypeToken.Def(3).ToString() == "T3");
        Check("a type reference", TypeToken.Ref(2) is { IsDefinition: false, Index: 2, Value: -3 } && TypeToken.Ref(2).ToString() == "TR2" && TypeToken.Ref(0).Index == 0);
        Check("a member definition", MemberToken.Def(1, 4) is { IsDefinition: true, Type: 1, Member: 4 } && MemberToken.Def(1, 4).ToString() == "T1.4");
        Check("a member reference", MemberToken.Ref(5) is { IsDefinition: false, Type: -1, Member: 5 } && MemberToken.Ref(5).ToString() == "MR5");
        Check("a location is known with a file and a line", new SourceLocation(0, 1, 0).IsKnown && !new SourceLocation(-1, 1, 1).IsKnown && !new SourceLocation(0, 0, 1).IsKnown && !SourceLocation.None.IsKnown);
    }

    [Fact]
    public void Types_references_and_constants_are_equal_by_what_they_hold()
    {
        var T = TypeToken.Def(1);
        Check("named types: token and arguments", new NamedType(T, [I, HirType.U8]) == new NamedType(T, [HirType.Of(Primitive.I32), new PrimitiveType(Primitive.U8)])
            && new NamedType(T, [I]) != new NamedType(T, [HirType.I64]) && new NamedType(T, [I]) != new NamedType(T, [I, I]) && new NamedType(T, []) != new NamedType(TypeToken.Ref(1), []));
        Check("equal named types hash the same", new NamedType(T, [I, HirType.U8]).GetHashCode() == new NamedType(T, [I, new PrimitiveType(Primitive.U8)]).GetHashCode());
        Check("func types: parameters and result", new FuncType([I, I], HirType.Bool) == new FuncType([I, I], HirType.Bool) && new FuncType([I], HirType.Bool) != new FuncType([I], I)
            && new FuncType([I], I) != new FuncType([HirType.I64], I) && new FuncType([I], I).GetHashCode() == new FuncType([I], I).GetHashCode());
        Check("C function types: parameters and result, and never a func type", new NativeFuncType([I], I) == new NativeFuncType([I], I) && new NativeFuncType([I], I) != new NativeFuncType([], I)
            && new NativeFuncType([I], I) != new NativeFuncType([I], HirType.Void) && !new NativeFuncType([I], I).Equals(new FuncType([I], I))
            && new NativeFuncType([I], I).GetHashCode() == new NativeFuncType([I], I).GetHashCode());
        Check("the other shapes are records", new ArrayType(I, 2) == new ArrayType(I, 2) && new ArrayType(I) != new ArrayType(I, 2) && new NullableType(I) == new NullableType(I)
            && new ReferenceType(I, true) != new ReferenceType(I, false) && new PointerType(I) == new PointerType(I, true) && new InlineArrayType(I, 4) != new InlineArrayType(I, 4, I)
            && new GenericParamType(GenericOwner.Type, 0) != new GenericParamType(GenericOwner.Method, 0) && new PackExpansionType(I) == new PackExpansionType(I));

        var string_ = TypeToken.Ref(0);
        var concat = new MemberRef(MemberKind.Method, string_, "Concat", 0, [I, I], I);
        Check("member references: kind, parent, name, arity, parameters and result", concat.Equals(new MemberRef(MemberKind.Method, string_, "Concat", 0, [I, I], I))
            && concat.GetHashCode() == new MemberRef(MemberKind.Method, string_, "Concat", 0, [I, I], I).GetHashCode()
            && !concat.Equals(new MemberRef(MemberKind.Method, string_, "Concat", 0, [I], I)) && !concat.Equals(new MemberRef(MemberKind.Method, string_, "Concat", 1, [I, I], I))
            && !concat.Equals(new MemberRef(MemberKind.Property, string_, "Concat", 0, [I, I], I)) && !concat.Equals(new MemberRef(MemberKind.Method, TypeToken.Ref(1), "Concat", 0, [I, I], I))
            && !concat.Equals(new MemberRef(MemberKind.Method, string_, "Join", 0, [I, I], I)) && !concat.Equals(new MemberRef(MemberKind.Method, string_, "Concat", 0, [I, I], HirType.Void))
            && !concat.Equals(null));
        Check("assembly references: name and version", new AssemblyRef("A", [1, 2]).Equals(new AssemblyRef("A", [1, 2])) && !new AssemblyRef("A", [1, 2]).Equals(new AssemblyRef("A", [1, 3]))
            && !new AssemblyRef("A", []).Equals(new AssemblyRef("B", [])) && !new AssemblyRef("A", []).Equals(null) && new AssemblyRef("A", [1]).GetHashCode() == new AssemblyRef("A", [2]).GetHashCode());
        Check("array constants: element and items", new ArrayConstant(I, [HirConstant.Int(1), HirConstant.Int(2)]).Equals(new ArrayConstant(I, [HirConstant.Int(1), HirConstant.Int(2)]))
            && !new ArrayConstant(I, [HirConstant.Int(1)]).Equals(new ArrayConstant(I, [HirConstant.Int(2)])) && !new ArrayConstant(I, []).Equals(new ArrayConstant(HirType.I64, []))
            && !new ArrayConstant(I, []).Equals(null) && new ArrayConstant(I, [HirConstant.Int(1)]).GetHashCode() == new ArrayConstant(I, [HirConstant.Int(9)]).GetHashCode());
        Check("constants: floats by their bits, integers by value and type", FloatConstant.Of(1.5).Bits == new BigInteger(0x3FF8000000000000) && FloatConstant.Of(1.5).Type == Primitive.F64
            && FloatConstant.Of(1.5f).Bits == new BigInteger(0x3FC00000) && FloatConstant.Of(1.5f).Type == Primitive.F32 && FloatConstant.Of(-0.0).Bits == BigInteger.Pow(2, 63)
            && HirConstant.Int(5) == new IntegerConstant(5, Primitive.I32) && HirConstant.Int(5) != HirConstant.Int(5, Primitive.I64));
    }

    [Fact]
    public void Substitution_replaces_type_parameters_in_every_shape()
    {
        var T0 = new GenericParamType(GenericOwner.Type, 0);
        var T1 = new GenericParamType(GenericOwner.Type, 1);
        var M0 = new GenericParamType(GenericOwner.Method, 0);
        var box = TypeToken.Def(4);
        var str = HirType.Named(TypeToken.Ref(0));
        HirType[] types = [I, str], methods = [HirType.Bool];
        var names = new HirAssembly();
        names.Reference("Core", "System", "String");
        (string What, HirType From, HirType To)[] cases =
        [
            ("a type's parameter", T1, str),
            ("a method's parameter", M0, HirType.Bool),
            ("a named type's arguments", HirType.Named(box, T0, HirType.Named(box, M0)), HirType.Named(box, I, HirType.Named(box, HirType.Bool))),
            ("an array's element", new ArrayType(T0, 2), new ArrayType(I, 2)),
            ("a nullable's inner type", new NullableType(T1), new NullableType(str)),
            ("a reference's target", new ReferenceType(T0, true), new ReferenceType(I, true)),
            ("a pointer's target", new PointerType(M0, false), new PointerType(HirType.Bool, false)),
            ("an inline array's element and the type its length is measured in", new InlineArrayType(T0, 2, T1), new InlineArrayType(I, 2, str)),
            ("an inline array of a plain length", new InlineArrayType(T0, 2), new InlineArrayType(I, 2)),
            ("a function's parameters and result", new FuncType([T0, M0], T1), new FuncType([I, HirType.Bool], str)),
            ("a primitive stays", HirType.U8, HirType.U8),
            ("a named type without arguments stays", str, str),
        ];
        foreach (var (what, from, to) in cases)
            Check(what, from.Substitute(types, methods) == to, HirPrinter.Print(from.Substitute(types, methods), names));
        var third = new GenericParamType(GenericOwner.Type, 2);
        Check("a parameter past the arguments given stays", third.Substitute(types, methods) == third && new GenericParamType(GenericOwner.Method, 1).Substitute(types, methods) == new GenericParamType(GenericOwner.Method, 1));
        Check("without method arguments the method's parameters stay", new FuncType([T0], M0).Substitute(types) == new FuncType([I], M0));
        Check("only method arguments: the type's parameters stay", new FuncType([T0], M0).Substitute([], methods) == new FuncType([T0], HirType.Bool));
        var same = new ArrayType(T0);
        Check("no arguments at all: the type itself", ReferenceEquals(same.Substitute([]), same) && ReferenceEquals(same.Substitute([], []), same));

        (HirType Type, bool Generic)[] generic =
        [
            (T0, true), (M0, true), (I, false), (str, false), (HirType.Named(box, I, new ArrayType(M0)), true), (HirType.Named(box, I), false),
            (new ArrayType(T0), true), (new ArrayType(I), false), (new NullableType(T0), true), (new NullableType(I), false),
            (new ReferenceType(T0, false), true), (new ReferenceType(I, false), false), (new PointerType(T0), true), (new PointerType(I), false),
            (new InlineArrayType(T0, 1), true), (new InlineArrayType(I, 1, T0), true), (new InlineArrayType(I, 1, I), false), (new InlineArrayType(I, 1), false),
            (new FuncType([T0], I), true), (new FuncType([I], T0), true), (new FuncType([I], I), false), (new NativeFuncType([I], I), false),
        ];
        foreach (var (type, expected) in generic)
            Check($"{HirPrinter.Print(type, names)} mentions a type parameter: {expected}", type.IsGeneric() == expected);
    }

    [Fact]
    public void An_assembly_gives_its_definitions_by_token_and_makes_each_reference_once()
    {
        var a = new HirAssembly { Name = "A" };
        var type = new TypeDef { Namespace = "N", Name = "T" };
        var token = a.Add(type);
        int field = type.AddField(new FieldDef("f", I));
        int method = type.AddMethod(new MethodDef("M", I));
        Check("the first type is T0", token == TypeToken.Def(0) && a.Type(token) == type && type.FullName == "N.T" && type.ToString() == "N.T" && new TypeDef { Name = "G" }.FullName == "G");
        Check("its members by their tokens", a.Field(MemberToken.Def(0, field)).Name == "f" && a.Method(MemberToken.Def(0, method)).Name == "M" && a.Method(MemberToken.Def(0, method)).ToString() == "M");
        var str = a.Reference("Core", "System", "String");
        Check("a reference is made once", a.Reference("Core", "System", "String") == str && a.References.Count == 1 && a.TypeRefs.Count == 1 && !str.IsDefinition);
        Check("another arity, name or namespace is another reference; another assembly another assembly", a.Reference("Core", "System", "String", 1) != str
            && a.Reference("Core", "System", "Text") != str && a.Reference("Core", "Sys", "String") != str && a.Reference("Other", "System", "String") != str
            && a.References.Select(r => r.Name).SequenceEqual(["Core", "Other"]) && a.TypeRefs.Count == 5);
        var length = a.Reference(new MemberRef(MemberKind.Property, str, "Length", 0, [], I));
        Check("a member reference is made once", a.Reference(new MemberRef(MemberKind.Property, str, "Length", 0, [], I)) == length && length == MemberToken.Ref(0)
            && a.Reference(new MemberRef(MemberKind.Field, str, "Length", 0, [], I)) == MemberToken.Ref(1) && a.MemberRefs.Count == 2);
        Check("a reference is not a definition: the assembly says so",
            Assert.Throws<InvalidOperationException>(() => a.Type(str)).Message == "TR0 is a reference"
            && Assert.Throws<InvalidOperationException>(() => a.Method(length)).Message == "MR0 is a reference"
            && Assert.Throws<InvalidOperationException>(() => a.Field(MemberToken.Ref(1))).Message == "MR1 is a reference");
        Check("an assembly as text is its printed form", a.ToString() == HirPrinter.Print(a) && a.ToString().StartsWith("assembly A v1.0\nreference Core\nreference Other\n", StringComparison.Ordinal), a.ToString());
        Check("an assembly not linked from inputs has no origins", a.OriginOf(0) is null);
        a.Origins.Add(new HirOrigin("First", 0, 2));
        a.Origins.Add(new HirOrigin("Second", 2, 3) { Version = [1], FirstAttribute = 4, AttributeCount = 1 });
        Check("a type's origin is the run it is in", a.OriginOf(0) == "First" && a.OriginOf(1) == "First" && a.OriginOf(2) == "Second" && a.OriginOf(4) == "Second" && a.OriginOf(5) is null && a.OriginOf(-1) is null);
        Check("an origin without a version has none", a.Origins[0].Version.Length == 0 && a.Origins[0] is { FirstAttribute: 0, AttributeCount: 0 });
        var lazy = new MethodDef("L", I) { Body = new HirBody([], new BlockStmt([])) };
        Check("a body given is not pending; none is none", !lazy.BodyPending && lazy.Body is not null && !new MethodDef("N", I).BodyPending && new MethodDef("N", I).Body is null
            && new MethodDef("S", I) { Flags = MethodFlags.Static | MethodFlags.Final }.IsStatic && !lazy.IsStatic);
    }

    // ── The walker ─────────────────────────────────────────

    private sealed class Collector : HirWalker
    {
        public readonly HashSet<object> Seen = new(ReferenceEqualityComparer.Instance);
        public Func<object, bool> GoInto = _ => true;

        public override void Visit(Stmt? s)
        {
            if (s is not null)
                Seen.Add(s);
            if (s is null || GoInto(s))
                base.Visit(s);
        }

        public override void Visit(Expr? e)
        {
            if (e is not null)
                Seen.Add(e);
            if (e is null || GoInto(e))
                base.Visit(e);
        }

        public override void Visit(Pattern? p)
        {
            if (p is not null)
                Seen.Add(p);
            if (p is null || GoInto(p))
                base.Visit(p);
        }
    }

    [Fact]
    public void The_walker_visits_every_statement_expression_and_pattern_of_a_body()
    {
        var everything = HirEverything.Build();
        int bodies = 0;
        foreach (var method in everything.Types.SelectMany(t => t.Methods).Where(m => m.Body is not null))
        {
            bodies++;
            var expected = new HashSet<object>(ReferenceEqualityComparer.Instance);
            HirGraph.Walk(method.Body, o =>
            {
                if (o is Stmt or Expr or Pattern)
                    expected.Add(o);
            });
            var walker = new Collector();
            walker.Visit(method.Body!.Block);
            var missed = expected.Where(n => !walker.Seen.Contains(n)).Select(n => n.GetType().Name).Distinct().ToList();
            Check($"{method.Name}: all {expected.Count} nodes are visited", missed.Count == 0 && walker.Seen.Count == expected.Count, "missed " + string.Join(", ", missed));
        }
        Check("the bodies of the fixture were walked", bodies > 10);
        walker_stops();

        void walker_stops()
        {
            // A walker that does not go on into a node sees none of its children.
            var inner = new LiteralExpr(HirConstant.Int(1), I);
            var lambda = new LambdaExpr([], new ReturnStmt(inner), new FuncType([], I));
            var body = new BlockStmt([new ExprStmt(lambda), new UsingStmt(0, inner, new BlockStmt([]))]);
            var stopping = new Collector { GoInto = n => n is not LambdaExpr };
            stopping.Visit(body);
            Check("stopping at a lambda leaves its body unvisited, and goes on with what follows", stopping.Seen.Contains(lambda) && !stopping.Seen.Any(n => n is ReturnStmt) && stopping.Seen.Any(n => n is UsingStmt) && stopping.Seen.Contains(inner));
            var nothing = new Collector();
            nothing.Visit((Stmt?)null);
            nothing.Visit((Expr?)null);
            nothing.Visit((Pattern?)null);
            Check("nothing to visit is nothing visited", nothing.Seen.Count == 0);
        }
    }

    // ── The text form ──────────────────────────────────────

    [Fact]
    public void The_text_form_writes_nested_types_member_attributes_constraints_and_escapes()
    {
        var a = new HirAssembly { Name = "P" };
        var tag = new TypeDef { Namespace = "P", Name = "Tag", Kind = TypeKind.Class };
        var tagToken = a.Add(tag);
        int tagNew = tag.AddMethod(new MethodDef(".new", HirType.Void) { Kind = MethodKind.Constructor });
        var marked = new HirAttribute(MemberToken.Def(tagToken.Index, tagNew), [new StringConstant("q\"b\\n\nr\rt\tz\u0001")]);
        var outer = new TypeDef { Namespace = "P", Name = "Outer", Kind = TypeKind.Class };
        var outerToken = a.Add(outer);
        outer.Generics.Add(new GenericParam("T") { FixedSize = 12, Constructors = [[I, HirType.Bool], []] });
        int getter = outer.AddMethod(new MethodDef("get_Item", I) { Kind = MethodKind.Getter });
        outer.Properties.Add(new PropertyDef("Item", I) { Indices = [I, HirType.Bool], Getter = getter, Attributes = [marked], Flags = MemberFlags.Static });
        outer.Events.Add(new EventDef("Changed", new FuncType([], HirType.Void)) { Attributes = [marked], Access = Access.Private, Adder = 3 });
        a.Add(new TypeDef { Namespace = "P", Name = "Outer.Inner", Kind = TypeKind.Struct, DeclaringType = outerToken.Index, Access = Access.Private });
        var outerType = HirType.Named(outerToken, I);
        outer.AddMethod(new MethodDef("Body", HirType.Void)
        {
            Body = new HirBody([new HirLocal("o", outerType)], new BlockStmt([
                new ExprStmt(new NewExpr(null, [], [new MemberInit(MemberToken.Def(outerToken.Index, 0), new LiteralExpr(HirConstant.Int(1), I), MemberKind.Property), new MemberInit(MemberToken.Def(outerToken.Index, 0), new DefaultExpr(I), MemberKind.Event)], outerType)),
                new ExprStmt(new IsExpr(new LocalExpr(0, outerType), new PropertyPattern(null, [new PropertySubpattern(MemberToken.Def(outerToken.Index, 7), new DiscardPattern(), MemberKind.Property)]), HirType.Bool)),
                new ExprStmt(new CallExpr(null, MemberToken.Def(9, 2), [], [], I)),
                new ExprStmt(new CallExpr(null, MemberToken.Ref(4), [], [], I)),
                new ExprStmt(new InterpolatedExpr([new InterpolationPart(new LocalExpr(0, outerType), "x\"y", 0)], I)),
            ])),
        });
        string text = HirPrinter.Print(a);
        var lines = text.Split('\n').Select(l => l.Trim()).ToList();
        void Has(string what, string line) => Check($"{what}: {line}", lines.Contains(line), text);
        Has("a nested type names the type it is in", "private struct P.Outer.Inner in P.Outer");
        Has("a size and constructors asked of a type parameter", "public class P.Outer<T : new(i32, bool) + new() + fixed(12)>");
        const string attribute = "[P.Tag::.new#0(\"q\\\"b\\\\n\\nr\\rt\\tz\\u0001\")]";
        Has("an attribute's string argument, quoted with its escapes", attribute);
        int property = lines.IndexOf("property public static i32 Item[i32, bool] get #0 set #-1"), e = lines.IndexOf("event private func<> : void Changed add #3 remove #-1");
        Check("a property's attributes come before it, an event's before it", property > 0 && lines[property - 1] == attribute && e > 0 && lines[e - 1] == attribute, text);
        Has("initializers name a property and an event by name", "new P.Outer<i32>() { P.Outer::Item = 1i32, P.Outer::Changed = default }");
        Has("a member the type does not have is written by its number", "($0 is { P.Outer::?7: _ })");
        Has("a member of a type the assembly does not have is written by both numbers", "T9?::?2()");
        Has("a member reference the assembly does not have is written by its number", "MR4?()");
        Has("an interpolation's format is quoted", "$($0:\"x\\\"y\")");
        Check("a type alone is written against its assembly", HirPrinter.Print(new ArrayType(new NullableType(outerType), 2), a) == "P.Outer<i32>?[,]" && HirPrinter.Print(new InlineArrayType(HirType.U8, 1, I), a) == "fixed u8[sizeof(i32)]"
            && HirPrinter.Print(new InlineArrayType(HirType.U8, 3, I), a) == "fixed u8[3 * sizeof(i32)]" && HirPrinter.Print(new PointerType(I, false), a) == "i32 const*" && HirPrinter.Print(HirType.Named(TypeToken.Def(40)), a) == "T40?");
    }

    private sealed record OddType : HirType;

    private sealed record OddConstant : HirConstant;

    private sealed record OddStmt : Stmt;

    private sealed record OddExpr(HirType Type) : Expr(Type);

    private sealed record OddPattern : Pattern;

    /// <summary>
    /// A node that is not one of the model's (a tool's own record over the model's bases): the text form writes it as
    /// the record prints itself; the <c>.lva</c> writer refuses it by name, since no reader could read it back.
    /// </summary>
    [Fact]
    public void A_node_the_model_does_not_have_is_printed_as_itself_and_not_written()
    {
        HirAssembly With(HirType? fieldType = null, HirConstant? value = null, Stmt? statement = null, Expr? expression = null, Pattern? pattern = null)
        {
            var a = new HirAssembly { Name = "Odd" };
            var type = new TypeDef { Name = "T" };
            a.Add(type);
            type.AddField(new FieldDef("f", fieldType ?? I) { Value = value, Flags = FieldFlags.Static });
            var body = new List<Stmt>();
            if (statement is not null)
                body.Add(statement);
            if (expression is not null)
                body.Add(new ExprStmt(expression));
            if (pattern is not null)
                body.Add(new ExprStmt(new IsExpr(new DefaultExpr(I), pattern, HirType.Bool)));
            type.AddMethod(new MethodDef("M", HirType.Void) { Body = new HirBody([], new BlockStmt([.. body])) });
            return a;
        }
        (string What, HirAssembly Assembly, string Printed, string Refusal)[] cases =
        [
            ("a type", With(fieldType: new ArrayType(new OddType())), "field public static OddType { }[] f", "cannot write type OddType { }"),
            ("a constant", With(value: new OddConstant()), "field public static i32 f = OddConstant { }", "cannot write constant OddConstant { }"),
            ("a statement", With(statement: new OddStmt()), "OddStmt { At = SourceLocation { File = -1, Line = 0, Column = 0, IsKnown = False } }", "cannot write statement OddStmt"),
            ("an expression", With(expression: new OddExpr(I)), "OddExpr { Type = PrimitiveType { Kind = I32 } }", "cannot write expression OddExpr"),
            ("a pattern", With(pattern: new OddPattern()), "(default is OddPattern { })", "cannot write pattern OddPattern"),
        ];
        foreach (var (what, assembly, printed, refusal) in cases)
        {
            string text = HirPrinter.Print(assembly);
            Check($"{what} is printed as itself: {printed}", text.Split('\n').Any(l => l.Trim() == printed), text);
            var e = Assert.Throws<InvalidOperationException>(() => LvaFormat.Write(assembly));
            Check($"{what} is not written: {refusal}", e.Message == refusal, e.Message);
        }
    }
}
