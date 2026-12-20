using Larva.Hir.Encoding;
using Larva.Hir.Linking;
using static Larva.Hir.Tests.E;

namespace Larva.Hir.Tests;

/// <summary>
/// The HIR linker: a program and a library it references become one assembly without references (which lowers and
/// runs), every reference resolved by name and signature; and each thing that does not resolve is its own error.
/// </summary>
public sealed class HirLinkerTests : CheckedTest
{
    private static readonly HirType Long = HirType.I64;

    /// <summary>
    /// Assembly Lib: <c>class Counter { i32 Value; new(i32 v); Twice(); static Add(i32, i32); static Add(i64, i64) : i64;
    /// Size { get; } event Changed; static Sum(Counter, Counter[]); static Pick&lt;T&gt;(T) }</c>.
    /// </summary>
    private static HirAssembly Lib()
    {
        var p = new HirProgram("Lib");
        p.Assembly.Version = [2, 5];
        p.Assembly.Files.Add("Lib/Counter.ant");
        p.Assembly.Resources.Add(new HirResource("lib.txt", [1]));
        var (counter, def) = p.Type("Counter", TypeKind.Class);
        var C = HirProgram.T(counter);
        var value = HirProgram.Field(counter, def, "Value", I);
        HirProgram.Method(counter, def, ".new", HirType.Void, MethodFlags.None, MethodKind.Constructor, HirProgram.P("v", I));
        new MethodBuilder(def.Methods[^1]).Do(S(Set(F(This(C), value, I), Arg(0)))).Done();
        HirProgram.Method(counter, def, "Twice", I, MethodFlags.None);
        new MethodBuilder(def.Methods[^1]).Do(Ret(Mul(F(This(C), value, I), Int(2)))).Done();
        HirProgram.Method(counter, def, "Add", I, MethodFlags.Static, MethodKind.Normal, HirProgram.P("a", I), HirProgram.P("b", I));
        new MethodBuilder(def.Methods[^1]).Do(Ret(Add(Arg(0), Arg(1)))).Done();
        HirProgram.Method(counter, def, "Add", Long, MethodFlags.Static, MethodKind.Normal, HirProgram.P("a", Long), HirProgram.P("b", Long));
        new MethodBuilder(def.Methods[^1]).Do(Ret(Sub(Arg(0, Long), Arg(1, Long)))).Done();
        var getter = HirProgram.Method(counter, def, "get_Size", I, MethodFlags.None, MethodKind.Getter);
        new MethodBuilder(def.Methods[^1]).Do(Ret(Add(F(This(C), value, I), Int(1)))).Done();
        def.Properties.Add(new PropertyDef("Other", I));
        def.Properties.Add(new PropertyDef("Size", I) { Getter = getter.Member, Access = Access.Public });
        def.Events.Add(new EventDef("Opened", new FuncType([], HirType.Void)));
        def.Events.Add(new EventDef("Changed", new FuncType([], HirType.Void)));
        HirProgram.Method(counter, def, "Sum", I, MethodFlags.Static, MethodKind.Normal, HirProgram.P("a", C), HirProgram.P("many", new ArrayType(C)));
        new MethodBuilder(def.Methods[^1]).Do(Ret(F(Arg(0, C), value, I))).Done();
        HirProgram.Method(counter, def, "Pick", new GenericParamType(GenericOwner.Method, 0), MethodFlags.Static, MethodKind.Normal, HirProgram.P("x", new GenericParamType(GenericOwner.Method, 0)));
        def.Methods[^1].Generics.Add(new GenericParam("T"));
        new MethodBuilder(def.Methods[^1]).Do(Ret(Arg(0, new GenericParamType(GenericOwner.Method, 0)))).Done();
        return p.Assembly;
    }

    /// <summary>The references a program has to Lib's members.</summary>
    private sealed record Refs(TypeToken Counter, HirType C, MemberToken Value, MemberToken New, MemberToken Twice, MemberToken Add, MemberToken AddLong,
        MemberToken Size, MemberToken Changed, MemberToken Sum, MemberToken Pick);

    private static Refs Reference(HirAssembly a)
    {
        var counter = a.Reference("Lib", "Lib", "Counter");
        var C = HirType.Named(counter);
        var T = new GenericParamType(GenericOwner.Method, 0);
        return new Refs(counter, C,
            a.Reference(new MemberRef(MemberKind.Field, counter, "Value", 0, [], I)),
            a.Reference(new MemberRef(MemberKind.Method, counter, ".new", 0, [I], HirType.Void)),
            a.Reference(new MemberRef(MemberKind.Method, counter, "Twice", 0, [], I)),
            a.Reference(new MemberRef(MemberKind.Method, counter, "Add", 0, [I, I], I)),
            a.Reference(new MemberRef(MemberKind.Method, counter, "Add", 0, [Long, Long], Long)),
            a.Reference(new MemberRef(MemberKind.Property, counter, "Size", 0, [], I)),
            a.Reference(new MemberRef(MemberKind.Event, counter, "Changed", 0, [], new FuncType([], HirType.Void))),
            a.Reference(new MemberRef(MemberKind.Method, counter, "Sum", 0, [C, new ArrayType(C)], I)),
            a.Reference(new MemberRef(MemberKind.Method, counter, "Pick", 1, [T], T)));
    }

    /// <summary>
    /// Assembly App: <c>static class Program { Main() { c = new Counter(20); return c.Twice() + Add(1, c.Value) + c.Size +
    /// (i32)Add(100L, 58L) + Sum(c, new Counter[0]) + Pick&lt;i32&gt;(3); } }</c> (40 + 21 + 21 + 42 + 20 + 3 = 147).
    /// </summary>
    private static HirAssembly App()
    {
        var p = new HirProgram("App");
        var a = p.Assembly;
        a.Files.Add("App/Main.ant");
        a.Resources.Add(new HirResource("app.txt", [2, 3]));
        var r = Reference(a);
        var (prog, progDef) = p.Type("Program", TypeKind.Class, flags: TypeFlags.Static | TypeFlags.Abstract);
        a.EntryPoint = HirProgram.Method(prog, progDef, "Main", I, MethodFlags.Static);
        var m = new MethodBuilder(progDef.Methods[^1]);
        var c = m.Local("c", r.C);
        LiteralExpr L(long v) => new(HirConstant.Int(v, Primitive.I64), Long);
        m.Do(Let(c, New(r.C, r.New, Int(20))),
            new ReturnStmt(Add(Add(Add(Add(Add(CallOn(c, r.Twice, I), Call(r.Add, I, Int(1), F(c, r.Value, I))),
                new PropertyExpr(c, r.Size, [], I)),
                new ConvertExpr(Call(r.AddLong, Long, L(100), L(58)), ConversionKind.Numeric, I)),
                Call(r.Sum, I, c, new NewArrayExpr(r.C, [Int(0)], new ArrayType(r.C)))),
                new CallExpr(null, r.Pick, [I], [Int(3)], I))) { At = new SourceLocation(0, 7, 5) }).Done();
        return a;
    }

    private static HirLinkResult Link(params HirAssembly[] inputs) => HirLinker.Link("Linked", [.. inputs.Select(LvaFormat.Write)]);

    [Fact]
    public void A_program_and_its_library_link_into_one_assembly_that_runs()
    {
        // The program first: the linker puts each input after what it references.
        var linked = Link(App(), Lib());
        Check("they link", linked.Success, string.Join("; ", linked.Errors));
        Require();
        var a = linked.Assembly!;
        Check("the result has the name asked for and no references left", a.Name == "Linked" && a.References.Count == 0 && a.TypeRefs.Count == 0 && a.MemberRefs.Count == 0);
        Check("the library's types come before the program's", a.Types.Select(t => t.FullName).SequenceEqual(["Lib.Counter", "App.Program"]), string.Join(", ", a.Types.Select(t => t.FullName)));
        Check("the files and resources of each, in that order", a.Files.SequenceEqual(["Lib/Counter.ant", "App/Main.ant"]) && a.Resources.Select(r => r.Name).SequenceEqual(["lib.txt", "app.txt"]));
        Check("the entry point is the program's, renumbered", a.EntryPoint == MemberToken.Def(1, 0) && a.Method(a.EntryPoint.Value).Name == "Main");
        var main = a.Types[1].Methods[0];
        Check("bodies stay in the file until used", main.BodyPending && a.Types[0].Methods.All(m => m.BodyPending));
        var body = main.Body!;
        Check("a local of a referenced type is of its definition", body.Locals[0].Type == HirType.Named(TypeToken.Def(0)));
        Check("a statement's file is renumbered after the library's files", body.Block.Statements[1].At == new SourceLocation(1, 7, 5), body.Block.Statements[1].At.ToString());
        var tokens = new List<MemberToken>();
        HirGraph.Walk(body, o =>
        {
            if (o is MemberToken t)
                tokens.Add(t);
        });
        Check("every member of the body is a definition", tokens.Count >= 7 && tokens.All(t => t.IsDefinition), string.Join(", ", tokens));
        Check("each origin and its version", a.Origins.Select(o => o.Assembly).SequenceEqual(["Lib", "App"]) && a.Origins[0].Version.SequenceEqual([2, 5]) && a.OriginOf(0) == "Lib" && a.OriginOf(1) == "App" && a.OriginOf(2) is null);
        var program = new VmProgram(a);
        Check("the linked program lowers and builds", program.Problems == "", program.Problems);
        Require();
        Check("Main() = 147: a constructor, an instance method, a field, overloads told apart by their parameters, a property, a method over the library's own types, a generic method",
            Equals(program.Run("App.Program.Main"), 147L), $"{program.Run("App.Program.Main")}");
        // The other order of inputs gives the same assembly.
        var other = Link(Lib(), App());
        Check("the order of the inputs does not matter", other.Success && Text.HirPrinter.Print(other.Assembly!, types: true) == Text.HirPrinter.Print(a, types: true));
    }

    [Fact]
    public void Each_kind_of_member_reference_resolves_to_its_definition()
    {
        // Attributes name their constructor by a member token: here each names one of Lib's members, to see what it became.
        var probe = new HirAssembly { Name = "Probe" };
        var r = Reference(probe);
        foreach (var token in new[] { r.Value, r.New, r.Twice, r.Add, r.AddLong, r.Size, r.Changed, r.Sum, r.Pick })
            probe.Attributes.Add(new HirAttribute(token, []));
        probe.Add(new TypeDef { Namespace = "Probe", Name = "Own" });
        probe.Add(new TypeDef { Namespace = "Probe", Name = "Own.Inner", DeclaringType = 0 });
        probe.Attributes.Add(new HirAttribute(MemberToken.Def(0, 4), []));
        var linked = Link(probe, Lib());
        Check("they link", linked.Success, string.Join("; ", linked.Errors));
        Require();
        var lib = Lib().Types[0];
        var got = linked.Assembly!.Attributes.Select(a => a.Constructor).ToList();
        int Method(string name, HirType first) => lib.Methods.FindIndex(m => m.Name == name && (m.Parameters.Count == 0 || m.Parameters[0].Type == first));
        Check("a field, by name", got[0] == MemberToken.Def(0, 0), got[0].ToString());
        Check("a constructor", got[1] == MemberToken.Def(0, Method(".new", I)), got[1].ToString());
        Check("a method", got[2] == MemberToken.Def(0, Method("Twice", I)), got[2].ToString());
        Check("an overload, by its parameter types", got[3] == MemberToken.Def(0, Method("Add", I)) && got[4] == MemberToken.Def(0, Method("Add", Long)) && got[3] != got[4], $"{got[3]}, {got[4]}");
        Check("a property, by name (not the first one)", got[5] == MemberToken.Def(0, 1), got[5].ToString());
        Check("an event, by name (not the first one)", got[6] == MemberToken.Def(0, 1), got[6].ToString());
        Check("a method whose parameters are the library's own types (the references in the signature are mapped too)", got[7] == MemberToken.Def(0, Method("Sum", HirType.Named(TypeToken.Def(0)))), got[7].ToString());
        Check("a generic method, by its arity", got[8] == MemberToken.Def(0, lib.Methods.FindIndex(m => m.Name == "Pick")), got[8].ToString());
        Check("a definition of the program's own is moved after the library's types", got[9] == MemberToken.Def(1, 4), got[9].ToString());
        Check("the type a type is declared in is moved too", linked.Assembly.Types[1].DeclaringType == -1 && linked.Assembly.Types[2].DeclaringType == 1, $"{linked.Assembly.Types[1].DeclaringType}, {linked.Assembly.Types[2].DeclaringType}");
        Check("the origin of each run of attributes", linked.Assembly.Origins[1] is { Assembly: "Probe", FirstAttribute: 0, AttributeCount: 10 } && linked.Assembly.Origins[0].AttributeCount == 0);
    }

    [Fact]
    public void The_last_input_with_an_entry_point_gives_the_programs()
    {
        HirAssembly WithMain(string name)
        {
            var p = new HirProgram(name);
            var (prog, def) = p.Type("Program", TypeKind.Class, flags: TypeFlags.Static | TypeFlags.Abstract);
            p.Assembly.EntryPoint = HirProgram.Method(prog, def, "Main", I, MethodFlags.Static);
            new MethodBuilder(def.Methods[^1]).Do(Ret(Int(1))).Done();
            return p.Assembly;
        }
        var none = Link(Lib());
        Check("no input with an entry: none", none.Success && none.Assembly!.EntryPoint is null);
        var two = Link(WithMain("First"), Lib(), WithMain("Second"));
        Check("two inputs with an entry: the last one's", two.Success && two.Assembly!.EntryPoint == MemberToken.Def(2, 0) && two.Assembly.Types[2].FullName == "Second.Program",
            string.Join("; ", two.Errors));
        var nothing = HirLinker.Link("Empty", []);
        Check("no inputs: an empty assembly", nothing.Success && nothing.Assembly!.Types.Count == 0 && nothing.Assembly.Name == "Empty");
    }

    // ── Errors ─────────────────────────────────────────────

    private void Fails(string what, HirLinkResult result, params string[] errors)
    {
        Check($"{what}: no assembly", result.Assembly is null && !result.Success);
        foreach (string error in errors)
            Check($"{what}: {error}", result.Errors.Contains(error), string.Join(" | ", result.Errors));
    }

    [Fact]
    public void A_damaged_input_is_the_formats_error_naming_the_input()
    {
        var lib = LvaFormat.Write(Lib());
        var e = Assert.Throws<HirFormatException>(() => HirLinker.Link("P", [lib, [1, 2, 3]]));
        Check("named by its index without names", e.Message == "input 1: not a Larva HIR assembly (.lva)", e.Message);
        e = Assert.Throws<HirFormatException>(() => HirLinker.Link("P", [lib, lib[..40]], ["Lib.lva", "bad/App.lva"]));
        Check("named by its file with names", e.Message.StartsWith("bad/App.lva: ", StringComparison.Ordinal) && e.Message.Length > 20, e.Message);
        e = Assert.Throws<HirFormatException>(() => HirLinker.Link("P", [lib, []], ["Lib.lva"]));
        Check("named by its index when the names are fewer than the inputs", e.Message == "input 1: not a Larva HIR assembly (.lva)", e.Message);
    }

    [Fact]
    public void Assemblies_that_do_not_fit_together_are_link_errors()
    {
        Fails("two inputs with one name", Link(Lib(), Lib()),
            "two assemblies are named `Lib` (a program and a library it uses, say): rename one (a project's PROJ name, or a library's assembly)");

        Fails("a reference to an assembly that is not an input", Link(App()), "`App` references `Lib`, which is not linked");

        var missingTwo = App();
        missingTwo.Reference("Other", "Other", "Thing");
        Fails("each missing assembly is named", Link(missingTwo), "`App` references `Lib`, which is not linked", "`App` references `Other`, which is not linked");

        var circular = Lib();
        circular.Reference("App", "App", "Program");
        var cycle = Link(App(), circular);
        Fails("two assemblies that reference each other", cycle, "`App` references itself through other assemblies");
        Check("a circle is one error", cycle.Errors.Count == 1, string.Join(" | ", cycle.Errors));

        var self = Lib();
        self.References.Add(new AssemblyRef("Lib", []));
        Fails("an assembly that references itself", Link(self), "`Lib` references itself through other assemblies");

        var three = new HirAssembly { Name = "Third" };
        three.Reference("App", "App", "Program");
        var appToThird = App();
        appToThird.Reference("Third", "Third", "X");
        Fails("a circle among three inputs, reached from one outside it", Link(Lib(), three, appToThird), "`Third` references itself through other assemblies");
    }

    [Fact]
    public void Types_that_do_not_resolve_are_link_errors()
    {
        var twice = Lib();
        twice.Add(new TypeDef { Namespace = "Lib", Name = "Counter", Kind = TypeKind.Struct });
        Fails("a type defined twice in an assembly", Link(twice), "Lib: `Lib.Counter` is defined twice");

        var arities = Lib();
        var generic = new TypeDef { Namespace = "Lib", Name = "Counter", Kind = TypeKind.Class };
        generic.Generics.Add(new GenericParam("T"));
        arities.Add(generic);
        Check("the same name with another number of type parameters is another type", Link(arities).Success, string.Join("; ", Link(arities).Errors));

        var missing = App();
        var gone = HirType.Named(missing.Reference("Lib", "Lib", "Gone"));
        missing.Types[0].AddField(new FieldDef("g", gone));
        Fails("a type the library does not have", Link(missing, Lib()), "App: `Lib.Gone` is not in `Lib`");

        var arity = App();
        arity.Types[0].AddField(new FieldDef("g", HirType.Named(arity.Reference("Lib", "Lib", "Counter", 1), I)));
        Fails("a type the library has with another arity", Link(arity, Lib()), "App: `Lib.Counter` is not in `Lib`");

        var wrongAssembly = App();
        wrongAssembly.TypeRefs.Add(new TypeRef(7, "Lib", "Counter", 0));
        wrongAssembly.Types[0].AddField(new FieldDef("g", HirType.Named(TypeToken.Ref(wrongAssembly.TypeRefs.Count - 1))));
        Fails("a type reference into an assembly reference that is not there", Link(wrongAssembly, Lib()), "App: `Lib.Counter` is not in `?`");

        var range = App();
        range.Types[0].AddField(new FieldDef("g", new ArrayType(HirType.Named(TypeToken.Ref(40)))));
        Fails("a type reference the assembly does not have", Link(range, Lib()), "App: type reference 40 is out of range");
    }

    [Fact]
    public void Members_that_do_not_resolve_are_link_errors()
    {
        HirLinkResult With(Func<TypeToken, HirType, MemberRef> member)
        {
            var app = new HirAssembly { Name = "App" };
            var counter = app.Reference("Lib", "Lib", "Counter");
            app.Reference(member(counter, HirType.Named(counter)));
            return Link(app, Lib());
        }
        const string noMethod = "App: `Lib.Counter` has no method `Add` with that signature";
        Fails("a method with other parameter types", With((c, _) => new MemberRef(MemberKind.Method, c, "Add", 0, [I, Long], I)), noMethod);
        Fails("a method with another result", With((c, _) => new MemberRef(MemberKind.Method, c, "Add", 0, [I, I], Long)), noMethod);
        Fails("a method with another number of type parameters", With((c, _) => new MemberRef(MemberKind.Method, c, "Add", 1, [I, I], I)), noMethod);
        Fails("a method with fewer parameters", With((c, _) => new MemberRef(MemberKind.Method, c, "Add", 0, [I], I)), noMethod);
        Fails("a method that is not there", With((c, _) => new MemberRef(MemberKind.Method, c, "Thrice", 0, [], I)), "App: `Lib.Counter` has no method `Thrice` with that signature");
        Fails("a method over another instance of the library's type", With((c, C) => new MemberRef(MemberKind.Method, c, "Sum", 0, [C, new ArrayType(new NullableType(C))], I)),
            "App: `Lib.Counter` has no method `Sum` with that signature");
        Fails("a field that is not there", With((c, _) => new MemberRef(MemberKind.Field, c, "Missing", 0, [], I)), "App: `Lib.Counter` has no field `Missing` with that signature");
        Fails("a property that is not there", With((c, _) => new MemberRef(MemberKind.Property, c, "Value", 0, [], I)), "App: `Lib.Counter` has no property `Value` with that signature");
        Fails("an event that is not there", With((c, _) => new MemberRef(MemberKind.Event, c, "Size", 0, [], I)), "App: `Lib.Counter` has no event `Size` with that signature");
        Check("a field or a property is found by name alone (its type is not part of the reference)",
            With((c, _) => new MemberRef(MemberKind.Field, c, "Value", 0, [], Long)).Success && With((c, _) => new MemberRef(MemberKind.Property, c, "Size", 0, [Long], Long)).Success);

        // A member reference whose parent is one of the assembly's own types: not a reference to another assembly at all.
        var own = new HirAssembly { Name = "App" };
        own.Add(new TypeDef { Namespace = "App", Name = "T" });
        own.Reference(new MemberRef(MemberKind.Field, TypeToken.Def(0), "x", 0, [], I));
        Fails("a member reference into the assembly's own types", Link(own), "App: `x` belongs to a type that is not linked yet");

        // The parent type does not resolve: the type's error, then the member's.
        var orphan = new HirAssembly { Name = "App" };
        orphan.Reference(new MemberRef(MemberKind.Method, orphan.Reference("Lib", "Lib", "Gone"), "M", 0, [], I));
        Fails("a member of a type the library does not have", Link(orphan, Lib()), "App: `Lib.Gone` is not in `Lib`", "App: `M` belongs to a type that is not linked yet");
    }

    [Fact]
    public void A_member_token_past_the_references_is_the_formats_error()
    {
        // In the metadata (an attribute's constructor): read when the input is linked.
        var meta = new HirAssembly { Name = "App" };
        meta.Attributes.Add(new HirAttribute(MemberToken.Ref(7), []));
        var e = Assert.Throws<HirFormatException>(() => Link(meta));
        Check("in the metadata: the input and the reference", e.Message == "input 0: App: member reference 7 is out of range", e.Message);

        // In a body: read when the body is.
        var p = new HirProgram("App");
        var (prog, def) = p.Type("Program", TypeKind.Class, flags: TypeFlags.Static | TypeFlags.Abstract);
        HirProgram.Method(prog, def, "Main", I, MethodFlags.Static);
        new MethodBuilder(def.Methods[^1]).Do(Ret(Call(MemberToken.Ref(3), I))).Done();
        var linked = Link(p.Assembly);
        Check("the metadata links", linked.Success, string.Join("; ", linked.Errors));
        Require();
        e = Assert.Throws<HirFormatException>(() => linked.Assembly!.Types[0].Methods[0].Body);
        Check("in a body: the assembly and the reference", e.Message == "App: member reference 3 is out of range", e.Message);
    }

    [Fact]
    public void Mapping_the_tokens_of_a_type_reaches_every_part_of_it()
    {
        static TypeToken Plus100(TypeToken t) => new(t.Value + 100);
        var T = HirType.Named(TypeToken.Def(1));
        var U = HirType.Named(TypeToken.Def(101));
        var generic = new GenericParamType(GenericOwner.Type, 0);
        (string What, HirType From, HirType To)[] cases =
        [
            ("a named type and its arguments", HirType.Named(TypeToken.Def(2), T, I), HirType.Named(TypeToken.Def(102), U, I)),
            ("an array keeps its rank", new ArrayType(T, 3), new ArrayType(U, 3)),
            ("an inline array, and the type its length is measured in", new InlineArrayType(T, 4, T), new InlineArrayType(U, 4, U)),
            ("an inline array of a plain length", new InlineArrayType(T, 4), new InlineArrayType(U, 4)),
            ("a nullable", new NullableType(T), new NullableType(U)),
            ("a reference keeps whether it is mutable", new ReferenceType(T, true), new ReferenceType(U, true)),
            ("a pointer keeps whether it is mutable", new PointerType(T, false), new PointerType(U, false)),
            ("a function's parameters and result", new FuncType([T, I], T), new FuncType([U, I], U)),
            ("a C function's parameters and result", new NativeFuncType([T], T), new NativeFuncType([U], U)),
            ("a pack expansion", new PackExpansionType(new ArrayType(T)), new PackExpansionType(new ArrayType(U))),
            ("a primitive is itself", I, I),
            ("a type parameter is itself", generic, generic),
        ];
        foreach (var (what, from, to) in cases)
            Check(what, HirLinker.MapTypes(from, Plus100) == to, Text.HirPrinter.Print(HirLinker.MapTypes(from, Plus100), new HirAssembly()));
    }
}
