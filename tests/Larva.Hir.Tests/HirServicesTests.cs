using Larva.Hir.Services;

namespace Larva.Hir.Tests;

/// <summary>
/// The services over HIR that every language shares: the catalog of a program and its library (types by namespace,
/// members, references resolved by name, search, extensions), the HIR view that writes them (headers, signatures,
/// decompiled types, listings), the <c>types</c>/<c>show</c>/<c>search</c> commands, and the editor features
/// (completion, hover, definition, signature help) over a language's analysis of a document.
/// </summary>
public sealed class HirServicesTests : CheckedTest
{
    private static readonly HirType I = HirType.I32;
    private static readonly HirType F64 = HirType.F64;
    private static readonly GenericParamType T0 = new(GenericOwner.Type, 0);

    /// <summary>The library and the program of the tests, and their catalog.</summary>
    private sealed class World
    {
        public readonly HirAssembly Lib = new() { Name = "Lib" };
        public readonly HirAssembly App = new() { Name = "App" };
        public readonly HirCatalog Catalog;
        public readonly CatalogAssembly LibAssembly, AppAssembly;
        public readonly TypeToken ShapeRef, ListRef, MissingRef;
        public readonly MemberToken AreaRef, ScaleLongRef, ScaleOtherRef, NameRef, MissingMemberRef, OrphanRef, ItemRef;

        private TypeDef Add(HirAssembly a, string ns, string name, TypeKind kind, TypeFlags flags = TypeFlags.None, Access access = Access.Public)
        {
            var def = new TypeDef { Namespace = ns, Name = name, Kind = kind, Flags = flags, Access = access };
            a.Add(def);
            return def;
        }

        private static HirType Type(HirAssembly a, TypeDef def, params HirType[] arguments) => HirType.Named(TypeToken.Def(a.Types.IndexOf(def)), arguments);

        public CatalogType this[string fullName] => Catalog.AllTypes.First(t => t.FullName == fullName);

        public World()
        {
            Lib.Files.Add("Lib/Shapes.ant");
            var exception = Add(Lib, "System", "Exception", TypeKind.Class);
            var attribute = Add(Lib, "System", "Attribute", TypeKind.Class);
            var notFound = Add(Lib, "Lib", "NotFound", TypeKind.Class);
            notFound.Base = Type(Lib, exception);
            var tag = Add(Lib, "Lib", "Tag", TypeKind.Class);
            tag.Base = Type(Lib, attribute);

            var shapeI = Add(Lib, "Lib", "IShape", TypeKind.Interface);
            shapeI.AddMethod(new MethodDef("Area", F64) { Flags = MethodFlags.Abstract | MethodFlags.Virtual, Access = Access.Private });
            var solidI = Add(Lib, "Lib", "ISolid", TypeKind.Interface);
            solidI.Interfaces.Add(Type(Lib, shapeI));
            solidI.AddMethod(new MethodDef("Volume", F64) { Flags = MethodFlags.Abstract | MethodFlags.Virtual });

            var shape = Add(Lib, "Lib", "Shape", TypeKind.Class, TypeFlags.Abstract);
            shape.Doc = "A shape.\nOf any kind.";
            shape.Location = new SourceLocation(0, 10, 1);
            shape.Interfaces.Add(Type(Lib, shapeI));
            var shapeType = Type(Lib, shape);
            shape.AddField(new FieldDef("sides", I) { Access = Access.Private, Location = new SourceLocation(0, 11, 5), Doc = "How many sides." });
            shape.AddField(new FieldDef("Sides", I) { Flags = FieldFlags.Static | FieldFlags.Const, Value = HirConstant.Int(4), Access = Access.Public });
            shape.AddField(new FieldDef("count", I) { Flags = FieldFlags.Static, Access = Access.Internal });
            shape.AddField(new FieldDef("origin", F64) { Flags = FieldFlags.Readonly, Access = Access.Inherited });
            shape.AddField(new FieldDef("$backing", I) { Access = Access.Private });
            shape.AddField(new FieldDef("made", I) { Flags = FieldFlags.Generated });
            shape.AddMethod(new MethodDef(".new", HirType.Void, new Parameter("sides", I)) { Kind = MethodKind.Constructor, Access = Access.Public });                          // 0
            shape.AddMethod(new MethodDef("Area", F64) { Flags = MethodFlags.Virtual, Access = Access.Public, Doc = "The area.", Location = new SourceLocation(0, 20, 5) });    // 1
            shape.AddMethod(new MethodDef("Scale", HirType.Void, new Parameter("by", I)) { Access = Access.Public });                                                           // 2
            shape.AddMethod(new MethodDef("Scale", HirType.Void, new Parameter("by", HirType.I64)) { Access = Access.Public });                                                 // 3
            shape.AddMethod(new MethodDef("get_Name", I) { Kind = MethodKind.Getter, Doc = "The name.", Location = new SourceLocation(0, 30, 9) });                            // 4
            shape.AddMethod(new MethodDef("set_Name", HirType.Void, new Parameter("value", I)) { Kind = MethodKind.Setter });                                                   // 5
            shape.AddMethod(new MethodDef("get_Item", I, new Parameter("i", I), new Parameter("j", HirType.I64)) { Kind = MethodKind.Getter });                                 // 6
            shape.AddMethod(new MethodDef("$op_Add", shapeType, new Parameter("a", shapeType), new Parameter("b", shapeType)) { Kind = MethodKind.Operator, Flags = MethodFlags.Static, Access = Access.Public }); // 7
            shape.AddMethod(new MethodDef("$to_i32", I, new Parameter("s", shapeType)) { Kind = MethodKind.Conversion, Flags = MethodFlags.Static | MethodFlags.Implicit, Access = Access.Public });           // 8
            shape.AddMethod(new MethodDef("$helper", I) { Access = Access.Public });                                                                                              // 9
            shape.AddMethod(new MethodDef("Made", I) { Flags = MethodFlags.Generated, Access = Access.Public });                                                                 // 10
            shape.AddMethod(new MethodDef("Unit", shapeType) { Flags = MethodFlags.Static, Access = Access.Public });                                                           // 11
            shape.AddMethod(new MethodDef("Secret", I) { Access = Access.Private });                                                                                              // 12
            shape.Properties.Add(new PropertyDef("Name", I) { Getter = 4, Setter = 5, Access = Access.Public });
            shape.Properties.Add(new PropertyDef("Item", I) { Getter = 6, Indices = [I, HirType.I64], Access = Access.Public });
            shape.Properties.Add(new PropertyDef("Total", I) { Flags = MemberFlags.Static, Access = Access.Public, Doc = "The total.", Location = new SourceLocation(0, 40, 5) });
            shape.Events.Add(new EventDef("Changed", new FuncType([], HirType.Void)) { Access = Access.Public });
            shape.Events.Add(new EventDef("Reset", new FuncType([], HirType.Void)) { Flags = MemberFlags.Static, Access = Access.Public });

            var circle = Add(Lib, "Lib", "Circle", TypeKind.Class, TypeFlags.Final);
            circle.Base = shapeType;
            circle.Interfaces.Add(Type(Lib, solidI));
            circle.AddMethod(new MethodDef(".new", HirType.Void) { Kind = MethodKind.Constructor, Access = Access.Public });
            circle.AddMethod(new MethodDef("Area", F64) { Flags = MethodFlags.Virtual | MethodFlags.Override, Access = Access.Public });
            circle.AddMethod(new MethodDef("Volume", F64) { Access = Access.Public });

            var list = Add(Lib, "Lib", "List", TypeKind.Class);
            list.Generics.Add(new GenericParam("T"));
            list.AddField(new FieldDef("items", new ArrayType(T0)) { Access = Access.Public });
            list.AddMethod(new MethodDef("Add", HirType.Void, new Parameter("item", T0)) { Access = Access.Public });
            var map = new MethodDef("Map", Type(Lib, list, new GenericParamType(GenericOwner.Method, 0)), new Parameter("f", new FuncType([T0], new GenericParamType(GenericOwner.Method, 0)))) { Access = Access.Public };
            map.Generics.Add(new GenericParam("U") { Types = [shapeType], OneOf = [I, shapeType] });
            list.AddMethod(map);
            list.AddMethod(new MethodDef(".new", HirType.Void) { Kind = MethodKind.Constructor, Access = Access.Public });
            Add(Lib, "Lib", "List", TypeKind.Class);
            var intList = Add(Lib, "Lib", "IntList", TypeKind.Class);
            intList.Base = Type(Lib, list, I);
            intList.AddMethod(new MethodDef(".new", HirType.Void, new Parameter("capacity", I)) { Kind = MethodKind.Constructor, Access = Access.Public });
            intList.AddMethod(new MethodDef("Sum", I) { Access = Access.Public });

            var int32 = Add(Lib, "Lib", "Int32", TypeKind.Struct, TypeFlags.Primitive);
            int32.Underlying = I;
            int32.AddMethod(new MethodDef("Abs", I) { Access = Access.Public });
            var point = Add(Lib, "Lib", "Point", TypeKind.Struct);
            point.AddField(new FieldDef("X", I) { Access = Access.Public });
            var color = Add(Lib, "Lib", "Color", TypeKind.Enum);
            color.Underlying = I;
            color.AddField(new FieldDef("Red", Type(Lib, color)) { Flags = FieldFlags.Static | FieldFlags.Const, Value = new EnumConstant(Type(Lib, color), 0), Access = Access.Public });
            var modes = Add(Lib, "Lib", "Modes", TypeKind.Bitflags);
            modes.Underlying = I;
            Add(Lib, "Lib", "Callback", TypeKind.Func, access: Access.Internal);
            var module = Add(Lib, "Lib", "$Module", TypeKind.Class, TypeFlags.Static);
            module.AddMethod(new MethodDef("Twice", I, new Parameter("n", I)) { Flags = MethodFlags.Static, Access = Access.Public, Doc = "Two times." });
            module.AddMethod(new MethodDef("Hidden", I) { Flags = MethodFlags.Static, Access = Access.Private });
            module.AddField(new FieldDef("Version", I) { Flags = FieldFlags.Static | FieldFlags.Const, Value = HirConstant.Int(3), Access = Access.Public });
            Add(Lib, "Lib", "$closure0", TypeKind.Class, TypeFlags.Generated);
            Add(Lib, "Lib", "Made", TypeKind.Class, TypeFlags.Generated);
            Add(Lib, "Lib.Inner.Deep", "Leaf", TypeKind.Class);

            // Extension blocks: ext(i32 n), static ext(i32), ext<T : bitflag enum>(T), ext(IShape), ext<T : IShape>(T), ext<T : enum>(T), ext<T : object>(T), ext<T>(T).
            TypeDef Extension(int n, HirType extended, string method, TypeFlags more = TypeFlags.None, GenericParam? generic = null)
            {
                var def = Add(Lib, "Lib", "$ext" + n, TypeKind.Class, TypeFlags.Extension | TypeFlags.Generated | more);
                def.Underlying = extended;
                if (generic is not null)
                    def.Generics.Add(generic);
                def.AddMethod(new MethodDef(method, I, new Parameter("self", extended)) { Flags = MethodFlags.Static, Access = Access.Public });
                def.AddField(new FieldDef("notAMethod", I) { Flags = FieldFlags.Static, Access = Access.Public });
                return def;
            }
            Extension(0, I, "Double");
            Extension(1, I, "Largest", TypeFlags.Static);
            Extension(2, T0, "HasAll", generic: new GenericParam("T") { Kinds = ConstraintKinds.Bitflags });
            Extension(3, Type(Lib, shapeI), "Describe");
            Extension(4, T0, "Measure", generic: new GenericParam("T") { Types = [Type(Lib, shapeI)] });
            Extension(5, T0, "Ordinal", generic: new GenericParam("T") { Kinds = ConstraintKinds.Enum });
            Extension(6, T0, "Identity", generic: new GenericParam("T") { Kinds = ConstraintKinds.Object });
            Extension(7, T0, "Anything", generic: new GenericParam("T"));
            Extension(8, T0, "Numbers", generic: new GenericParam("T") { Kinds = ConstraintKinds.Numeric });
            Extension(9, shapeType, "Outline");

            // The program: it names the library's types and members by reference.
            App.Files.Add("App/Main.ant");
            ShapeRef = App.Reference("Lib", "Lib", "Shape");
            ListRef = App.Reference("Lib", "Lib", "List", 1);
            MissingRef = App.Reference("Lib", "Lib", "Nowhere");
            AreaRef = App.Reference(new MemberRef(MemberKind.Method, ShapeRef, "Area", 0, [], F64));
            ScaleLongRef = App.Reference(new MemberRef(MemberKind.Method, ShapeRef, "Scale", 0, [HirType.I64], HirType.Void));
            ScaleOtherRef = App.Reference(new MemberRef(MemberKind.Method, ShapeRef, "Scale", 0, [F64], HirType.Void));
            NameRef = App.Reference(new MemberRef(MemberKind.Property, ShapeRef, "Name", 0, [], I));
            MissingMemberRef = App.Reference(new MemberRef(MemberKind.Method, ShapeRef, "Nope", 0, [], I));
            OrphanRef = App.Reference(new MemberRef(MemberKind.Method, MissingRef, "M", 0, [], I));
            ItemRef = App.Reference(new MemberRef(MemberKind.Property, ShapeRef, "Item", 0, [I, HirType.I64], I));
            var square = Add(App, "App", "Square", TypeKind.Class, access: Access.Internal);
            square.Base = HirType.Named(ShapeRef);
            square.Location = new SourceLocation(0, 3, 1);
            square.AddField(new FieldDef("shapes", HirType.Named(ListRef, HirType.Named(ShapeRef))) { Access = Access.Internal });
            square.AddMethod(new MethodDef("Area", F64) { Flags = MethodFlags.Virtual | MethodFlags.Override, Access = Access.Public });
            var program = Add(App, "App", "Program", TypeKind.Class, TypeFlags.Static);
            program.AddMethod(new MethodDef("Main", I) { Flags = MethodFlags.Static, Access = Access.Public });
            var appModule = Add(App, "App", "$Module", TypeKind.Class, TypeFlags.Static);
            appModule.AddMethod(new MethodDef("Helper", I) { Flags = MethodFlags.Static, Access = Access.Private });

            Catalog = HirCatalog.Create(Lib, App);
            LibAssembly = Catalog.Assemblies[0];
            AppAssembly = Catalog.Assemblies[1];
        }

        /// <summary>A library type as a global type (see <see cref="HirCatalog.Globalize"/>).</summary>
        public HirType Global(string fullName, params HirType[] arguments) => HirType.Named(TypeToken.Def(this[fullName].Id), arguments);
    }

    private static string Names(IEnumerable<CatalogType> types) => string.Join(", ", types.Select(t => t.Name + (t.Arity > 0 ? "`" + t.Arity : "")));

    [Fact]
    public void A_catalog_lists_its_assemblies_namespaces_and_visible_types()
    {
        var w = new World();
        var c = w.Catalog;
        Check("its assemblies, in order", c.Assemblies.Select(a => a.Name).SequenceEqual(["Lib", "App"]) && w.LibAssembly.ToString() == "Lib" && w.AppAssembly.Index == 1
            && c.Assembly("App") == w.AppAssembly && c.Assembly("Nope") is null && w.LibAssembly.Catalog == c && w.LibAssembly.Hir == w.Lib && w.LibAssembly.Types.Count == w.Lib.Types.Count);
        Check("the namespaces with visible types and their parents, in order", c.Namespaces.SequenceEqual(["App", "Lib", "Lib.Inner", "Lib.Inner.Deep", "System"]), string.Join(", ", c.Namespaces));
        Check("the namespaces inside a namespace", c.NamespacesIn("").SequenceEqual(["App", "Lib", "System"]) && c.NamespacesIn("Lib").SequenceEqual(["Lib.Inner"]) && c.NamespacesIn("Lib.Inner").SequenceEqual(["Lib.Inner.Deep"]) && !c.NamespacesIn("App").Any());
        Check("what is a namespace", c.IsNamespace("Lib.Inner") && c.IsNamespace("System") && !c.IsNamespace("Lib.Shape") && !c.IsNamespace("") && !c.IsNamespace("Inner"));
        Check("a namespace's visible types by name, then by arity; the module stays, generated types and extension blocks do not",
            Names(c.TypesIn("Lib")) == "$Module, Callback, Circle, Color, IShape, ISolid, Int32, IntList, List, List`1, Modes, NotFound, Point, Shape, Tag", Names(c.TypesIn("Lib")));
        Check("a namespace that only holds namespaces, or is not one, has no types", c.TypesIn("Lib.Inner").Count == 0 && c.TypesIn("Nope").Count == 0);
        Check("every type, hidden ones too", c.AllTypes.Count == w.Lib.Types.Count + w.App.Types.Count && c.AllTypes.Select((t, i) => t.Id == i).All(x => x)
            && w["Lib.$closure0"].IsHidden && w["Lib.Made"].IsHidden && !w["Lib.$Module"].IsHidden && w["Lib.$ext0"].IsHidden);
        Check("the extension blocks of a namespace", Names(c.ExtensionsIn("Lib")) == "$ext0, $ext1, $ext2`1, $ext3, $ext4`1, $ext5`1, $ext6`1, $ext7`1, $ext8`1, $ext9" && !c.ExtensionsIn("App").Any(), Names(c.ExtensionsIn("Lib")));

        Check("a type by assembly, namespace, name and arity", c.Find("Lib", "Lib", "List", 1)!.Arity == 1 && c.Find("Lib", "Lib", "List", 0)!.Arity == 0
            && c.Find("App", "Lib", "List", 1) is null && c.Find("Lib", "Lib", "List", 2) is null);
        Check("a type by namespace, name and arity (whatever its assembly)", c.Find("App", "Square", 0)!.Assembly == w.AppAssembly && c.Find("Lib", "List", 1)!.Arity == 1 && c.Find("Lib", "Square", 0) is null);
        Check("a type by full name: the fewest type parameters", c.Find("Lib.List")!.Arity == 0 && c.Find("Lib.Shape") == w["Lib.Shape"] && c.Find("Lib.Nope") is null && c.Find("System.Shape") is null);
        Check("a type by full name and arity, as `n or as <…>", c.Find("Lib.List`1")!.Arity == 1 && c.Find("Lib.List<T>")!.Arity == 1 && c.Find("Lib.List`2") is null && c.Find("Lib.List<A, B>") is null && c.Find("List`1")!.Arity == 1);
        Check("a type by its simple name", c.Find("Shape") == w["Lib.Shape"] && c.Find("Leaf")!.Namespace == "Lib.Inner.Deep" && c.Find("Square")!.Namespace == "App");
        Check("a hidden type is not found by name", c.Find("Lib.$closure0") is null && c.Find("Lib.Made") is null && c.Find("$ext0") is null);
        Check("the type that gives a primitive its members", c.PrimitiveType(Primitive.I32) == w["Lib.Int32"] && c.PrimitiveType(Primitive.U8) is null && w["Lib.Int32"].Primitive == Primitive.I32 && w["Lib.Point"].Primitive is null);
    }

    [Fact]
    public void A_catalog_type_says_what_it_is()
    {
        var w = new World();
        var shape = w["Lib.Shape"];
        var circle = w["Lib.Circle"];
        var square = w["App.Square"];
        Check("its names, arity, documentation and place", shape is { Namespace: "Lib", Name: "Shape", FullName: "Lib.Shape", Arity: 0, Doc: "A shape.\nOf any kind." } && shape.ToString() == "Lib.Shape"
            && shape.Location == new SourceSpot("Lib/Shapes.ant", 10, 1) && shape.Location!.ToString() == "Lib/Shapes.ant(10,1)" && circle.Location is null && square.Location == new SourceSpot("App/Main.ant", 3, 1));
        Check("its place in its assembly and in the catalog", shape.Assembly == w.LibAssembly && shape.Token == TypeToken.Def(shape.Index) && w.Lib.Types[shape.Index] == shape.Definition && square.Id == w.Lib.Types.Count + square.Index && shape.Catalog == w.Catalog);
        Check("its kind", shape is { Kind: CatalogTypeKind.Class, IsClass: true, IsInterface: false, IsValue: false, IsEnum: false, IsAbstract: true, IsFinal: false, IsStatic: false, IsModule: false }
            && circle is { IsFinal: true, IsAbstract: false } && w["Lib.IShape"] is { Kind: CatalogTypeKind.Interface, IsInterface: true, IsClass: false }
            && w["Lib.Point"] is { Kind: CatalogTypeKind.Struct, IsValue: true } && w["Lib.Color"] is { Kind: CatalogTypeKind.Enum, IsEnum: true } && w["Lib.Modes"] is { Kind: CatalogTypeKind.Bitflags, IsEnum: true }
            && w["Lib.Callback"] is { Kind: CatalogTypeKind.Func, Access: Access.Internal } && w["Lib.$Module"] is { Kind: CatalogTypeKind.Module, IsModule: true, IsClass: false, IsStatic: true });
        Check("its base and interfaces, across assemblies", circle.Base == shape && square.Base == shape && shape.Base is null && circle.Interfaces.SequenceEqual([w["Lib.ISolid"]]) && w["Lib.ISolid"].Interfaces.SequenceEqual([w["Lib.IShape"]]));
        Check("its base and interfaces as written (global)", circle.BaseType == w.Global("Lib.Shape") && square.BaseType == w.Global("Lib.Shape") && shape.BaseType is null
            && w["Lib.IntList"].BaseType == HirType.Named(TypeToken.Def(w.Catalog.Find("Lib", "List", 1)!.Id), I) && circle.InterfaceTypes.SequenceEqual([w.Global("Lib.ISolid")]));
        Check("its base classes, nearest first", w["Lib.NotFound"].BaseChain().SequenceEqual([w["System.Exception"]]) && !shape.BaseChain().Any() && circle.BaseChain().SequenceEqual([shape]));
        Check("every interface it has: its own, its bases', those they extend",
            circle.AllInterfaces().ToHashSet().SetEquals([w["Lib.ISolid"], w["Lib.IShape"]]) && square.AllInterfaces().SequenceEqual([w["Lib.IShape"]]) && !w["Lib.Point"].AllInterfaces().Any());
        Check("itself as a type: its own parameters as arguments; a primitive's type is the primitive", shape.SelfType == w.Global("Lib.Shape")
            && c1(w).SelfType == HirType.Named(TypeToken.Def(c1(w).Id), T0) && w["Lib.Int32"].SelfType == I);
        Check("the classes derived from it, in every assembly", w.Catalog.DerivedFrom(shape).Select(t => t.FullName).SequenceEqual(["Lib.Circle", "App.Square"]) && !w.Catalog.DerivedFrom(circle).Any());
        Check("the types that implement an interface, directly, through a base or through an interface that extends it",
            w.Catalog.Implementers(w["Lib.IShape"]).Select(t => t.Name).SequenceEqual(["ISolid", "Shape", "Circle", "Square"]) && w.Catalog.Implementers(w["Lib.ISolid"]).Select(t => t.Name).SequenceEqual(["Circle"]),
            string.Join(", ", w.Catalog.Implementers(w["Lib.IShape"]).Select(t => t.Name)));
        Check("an extension block and what it extends", w["Lib.$ext0"] is { IsExtension: true } && w["Lib.$ext0"].Extended == I && w["Lib.$ext3"].Extended == w.Global("Lib.IShape") && w["Lib.$ext2"].Extended == T0 && shape is { IsExtension: false, Extended: null });

        static CatalogType c1(World world) => world.Catalog.Find("Lib", "List", 1)!;
    }

    [Fact]
    public void Types_of_one_assembly_are_found_from_another()
    {
        var w = new World();
        var c = w.Catalog;
        var shape = w["Lib.Shape"];
        Check("a definition token is its assembly's type; past its types, none", c.Resolve(TypeToken.Def(shape.Index), w.LibAssembly) == shape && c.Resolve(TypeToken.Def(0), w.AppAssembly) == w["App.Square"] && c.Resolve(TypeToken.Def(900), w.AppAssembly) is null);
        Check("a reference is the type it names; one the library does not have, or past the references, none",
            c.Resolve(w.ShapeRef, w.AppAssembly) == shape && c.Resolve(w.ListRef, w.AppAssembly)!.Arity == 1 && c.Resolve(w.MissingRef, w.AppAssembly) is null && c.Resolve(TypeToken.Ref(50), w.AppAssembly) is null);
        Check("the type a HIR type names: a named type, a primitive's type, a nullable's inner one; other shapes name none",
            c.Resolve(HirType.Named(w.ShapeRef), w.AppAssembly) == shape && c.Resolve(I, w.AppAssembly) == w["Lib.Int32"] && c.Resolve(new NullableType(HirType.Named(w.ShapeRef)), w.AppAssembly) == shape
            && c.Resolve(new ArrayType(I), w.AppAssembly) is null && c.Resolve(HirType.Bool, w.AppAssembly) is null);

        // A type reference to an assembly the program does not reference by that index: found by namespace and name alone.
        var loose = new HirAssembly { Name = "Loose" };
        loose.TypeRefs.Add(new TypeRef(9, "Lib", "Shape", 0));
        var both = HirCatalog.Create(w.Lib, loose);
        Check("a reference without its assembly is found by namespace and name", both.Resolve(TypeToken.Ref(0), both.Assemblies[1])?.FullName == "Lib.Shape");

        var S = HirType.Named(w.ShapeRef);
        var G = w.Global("Lib.Shape");
        (string What, HirType From, HirType To)[] global =
        [
            ("a named type and its arguments", HirType.Named(w.ListRef, S), HirType.Named(TypeToken.Def(c.Find("Lib", "List", 1)!.Id), G)),
            ("an array", new ArrayType(S, 2), new ArrayType(G, 2)),
            ("an inline array and what measures it", new InlineArrayType(S, 3, S), new InlineArrayType(G, 3, G)),
            ("an inline array", new InlineArrayType(S, 3), new InlineArrayType(G, 3)),
            ("a nullable", new NullableType(S), new NullableType(G)),
            ("a reference", new ReferenceType(S, true), new ReferenceType(G, true)),
            ("a pointer", new PointerType(S, false), new PointerType(G, false)),
            ("a function", new FuncType([S], S), new FuncType([G], G)),
            ("a C function", new NativeFuncType([S], S), new NativeFuncType([G], G)),
            ("a pack", new PackExpansionType(S), new PackExpansionType(G)),
            ("a primitive", I, I),
            ("a type no assembly has", HirType.Named(w.MissingRef), HirType.Named(HirCatalog.Unknown)),
        ];
        foreach (var (what, from, to) in global)
            Check($"global types: {what}", c.Globalize(from, w.AppAssembly) == to);
        Check("the type a global type names", c.TypeOf(G) == shape && c.TypeOf(new NullableType(G)) == shape && c.TypeOf(I) == w["Lib.Int32"] && c.TypeOf(new ArrayType(G)) is null
            && c.TypeOf(HirType.Named(HirCatalog.Unknown)) is null && c.TypeOf(HirType.Named(TypeToken.Ref(0))) is null);
        Check("a type's own types as global", w["App.Square"].Global(S) == G);

        var localShape = HirType.Named(TypeToken.Def(shape.Index));
        (string What, HirType A, HirType B, bool Same)[] same =
        [
            ("the same class by definition and by reference", localShape, S, true),
            ("two classes", localShape, HirType.Named(w.ListRef, S), false),
            ("a generic type with the same arguments", HirType.Named(TypeToken.Def(c.Find("Lib", "List", 1)!.Index), localShape), HirType.Named(w.ListRef, S), true),
            ("a generic type with other arguments", HirType.Named(TypeToken.Def(c.Find("Lib", "List", 1)!.Index), I), HirType.Named(w.ListRef, S), false),
            ("arrays of the same rank", new ArrayType(localShape, 2), new ArrayType(S, 2), true),
            ("arrays of other ranks", new ArrayType(localShape, 2), new ArrayType(S, 1), false),
            ("nullables", new NullableType(localShape), new NullableType(S), true),
            ("references, mutable both", new ReferenceType(localShape, true), new ReferenceType(S, true), true),
            ("a mutable and a shared reference", new ReferenceType(localShape, true), new ReferenceType(S, false), false),
            ("pointers", new PointerType(localShape), new PointerType(S), true),
            ("pointers to other types", new PointerType(localShape), new PointerType(I), false),
            ("functions", new FuncType([localShape, I], localShape), new FuncType([S, I], S), true),
            ("functions with other results", new FuncType([localShape], localShape), new FuncType([S], I), false),
            ("functions with other numbers of parameters", new FuncType([localShape], I), new FuncType([S, S], I), false),
            ("primitives", I, I, true),
            ("a type and its array", localShape, new ArrayType(S), false),
        ];
        foreach (var (what, a, b, expected) in same)
            Check($"same type across assemblies: {what}: {expected}", c.SameType(a, w.LibAssembly, b, w.AppAssembly) == expected);
    }

    [Fact]
    public void A_types_members_are_what_languages_show()
    {
        var w = new World();
        var shape = w["Lib.Shape"];
        string Kinds(CatalogType t) => string.Join(", ", t.Declared.Select(m => $"{m.Kind} {m.Name}"));
        Check("its own members, in order: fields, methods, properties, events (accessors, generated and $ members left out; operators and conversions kept)",
            Kinds(shape) == "Field sides, Constant Sides, Field count, Field origin, Constructor .new, Method Area, Method Scale, Method Scale, Operator $op_Add, Conversion $to_i32, Method Unit, Method Secret, Property Name, Indexer Item, Property Total, Event Changed, Event Reset", Kinds(shape));
        Check("an enum's constants are its values", Kinds(w["Lib.Color"]) == "EnumValue Red");
        CatalogMember Named(string name, int nth = 0) => shape.Declared.Where(m => m.Name == name).ElementAt(nth);
        var sides = Named("sides");
        var constant = Named("Sides");
        var name = Named("Name");
        var item = Named("Item");
        var area = Named("Area");
        var changed = Named("Changed");
        Check("a member by its definition's index", shape.Member(MemberKind.Field, 0) == sides && shape.Member(MemberKind.Method, 1) == area && shape.Member(MemberKind.Property, 1) == item && shape.Member(MemberKind.Event, 0) == changed);
        Check("an accessor is its property", shape.Member(MemberKind.Method, 4) == name && shape.Member(MemberKind.Method, 5) == name && shape.Member(MemberKind.Method, 6) == item);
        Check("a member that is not shown, or not there, is none", shape.Member(MemberKind.Field, 4) is null && shape.Member(MemberKind.Method, 10) is null && shape.Member(MemberKind.Method, 99) is null
            && shape.Member(MemberKind.Field, -1) is null && shape.Member(MemberKind.Event, 7) is null && shape.Member(MemberKind.Property, 9) is null);
        Check("a member's HIR kind", sides.HirKind == MemberKind.Field && constant.HirKind == MemberKind.Field && w["Lib.Color"].Declared[0].HirKind == MemberKind.Field && name.HirKind == MemberKind.Property
            && item.HirKind == MemberKind.Property && changed.HirKind == MemberKind.Event && area.HirKind == MemberKind.Method && Named(".new").HirKind == MemberKind.Method && Named("$op_Add").HirKind == MemberKind.Method);
        Check("a member's type, index and text", sides.Type == shape && sides.Index == 0 && area.Index == 1 && sides.ToString() == "Lib.Shape.sides" && area.Field is null && area.Method is not null && name.Property is not null && changed.Event is not null);
        Check("static members: static fields and constants, static methods, properties and events", !sides.IsStatic && constant.IsStatic && Named("count").IsStatic && !area.IsStatic && Named("Unit").IsStatic
            && !name.IsStatic && Named("Total").IsStatic && !changed.IsStatic && Named("Reset").IsStatic);
        Check("a member's access", sides.Access == Access.Private && Named("count").Access == Access.Internal && Named("origin").Access == Access.Inherited && area.Access == Access.Public && name.Access == Access.Public && changed.Access == Access.Public);
        Check("a member's documentation: its own, or its getter's", sides.Doc == "How many sides." && area.Doc == "The area." && name.Doc == "The name." && Named("Total").Doc == "The total." && item.Doc is null && changed.Doc is null);
        Check("a member's place: its own, or its getter's", sides.Location == new SourceSpot("Lib/Shapes.ant", 11, 5) && area.Location == new SourceSpot("Lib/Shapes.ant", 20, 5) && name.Location == new SourceSpot("Lib/Shapes.ant", 30, 9)
            && Named("Total").Location == new SourceSpot("Lib/Shapes.ant", 40, 5) && item.Location is null && changed.Location is null && constant.Location is null);
        Check("a member's value type (global)", sides.ValueType == I && area.ValueType == F64 && name.ValueType == I && changed.ValueType == new FuncType([], HirType.Void) && Named("Unit").ValueType == w.Global("Lib.Shape"));
        Check("a member's parameters: a method's, an indexer's indices (named index, index1), none for the rest",
            Named("Scale", 1).Parameters is [{ Name: "by" } by] && by.Type == HirType.I64 && item.Parameters is [{ Name: "index" } first, { Name: "index1" } second] && first.Type == I && second.Type == HirType.I64
            && sides.Parameters.Count == 0 && name.Parameters.Count == 0 && Named("$op_Add").Parameters.All(p => p.Type == w.Global("Lib.Shape")));
        Check("what can be read and written", sides is { CanRead: true, CanWrite: true } && constant is { CanRead: true, CanWrite: false } && Named("origin") is { CanWrite: false } && name is { CanRead: true, CanWrite: true }
            && item is { CanRead: true, CanWrite: false } && Named("Total") is { CanRead: false, CanWrite: false } && area is { CanRead: true, CanWrite: false });
        Check("a member's key: its name, and a method's parameter types", sides.Key == "sides" && name.Key == "Name" && area.Key == "Area()" && Named("Scale").Key != Named("Scale", 1).Key && Named("Scale").Key.StartsWith("Scale(", StringComparison.Ordinal));

        var list = w.Catalog.Find("Lib", "List", 1)!;
        var map = list.Declared.Single(m => m.Name == "Map");
        Check("a generic method's type parameters, their constraints global", map.Generics is [{ Name: "U" } u] && u.Types.SequenceEqual([w.Global("Lib.Shape")]) && u.OneOf.SequenceEqual([I, w.Global("Lib.Shape")]) && area.Generics.Count == 0 && sides.Generics.Count == 0);

        // Through a type: its own members, then its bases' not overridden, with the type arguments seen from there.
        var intList = w["Lib.IntList"];
        var members = intList.Members();
        Check("a derived type's members: its own first, then its base's; the base's constructors are not its own",
            string.Join(", ", members.Select(m => $"{m.Member.Kind} {m.Name}{(m.Inherited ? "^" : "")}")) == "Constructor .new, Method Sum, Field items^, Method Add^, Method Map^",
            string.Join(", ", members.Select(m => $"{m.Member.Kind} {m.Name}{(m.Inherited ? "^" : "")}")));
        Check("an inherited member is seen with the base's type arguments", members.Single(m => m.Name == "Add").Parameters is [{ Name: "item" } added] && added.Type == I
            && members.Single(m => m.Name == "items").ValueType == new ArrayType(I) && members.Single(m => m.Name == "Add").TypeArguments.SequenceEqual([I]));
        var ofShape = list.Members([w.Global("Lib.Shape")]);
        Check("a generic type's members with its arguments", ofShape.Single(m => m.Name == "items").ValueType == new ArrayType(w.Global("Lib.Shape")) && list.Members().Single(m => m.Name == "items").ValueType == new ArrayType(T0));
        var circle = w["Lib.Circle"];
        Check("an override hides what it overrides; another overload does not", circle.Members().Count(m => m.Name == "Area") == 1 && !circle.Members().Single(m => m.Name == "Area").Inherited && circle.Members().Count(m => m.Name == "Scale") == 2);
        Check("without inherited members: its own only", circle.Members(inherited: false).Select(m => m.Name).SequenceEqual([".new", "Area", "Volume"]));
        var solid = w["Lib.ISolid"].Members();
        Check("an interface's members include those of the interfaces it extends", solid.Select(m => m.Name).SequenceEqual(["Volume", "Area"]) && solid[1].Inherited && !solid[0].Inherited && solid[1].TypeArguments.Length == 0
            && w["Lib.ISolid"].Members(inherited: false).Select(m => m.Name).SequenceEqual(["Volume"]));
    }

    [Fact]
    public void A_member_reference_is_found_by_kind_name_and_signature()
    {
        var w = new World();
        var c = w.Catalog;
        var shape = w["Lib.Shape"];
        Check("a definition token", c.Resolve(MemberToken.Def(0, 0), MemberKind.Method, w.AppAssembly)?.ToString() == "App.Square.Area" && c.Resolve(MemberToken.Def(0, 0), MemberKind.Field, w.AppAssembly)?.Name == "shapes"
            && c.Resolve(MemberToken.Def(77, 0), MemberKind.Field, w.AppAssembly) is null);
        Check("a method reference", c.Resolve(w.AreaRef, MemberKind.Method, w.AppAssembly) == shape.Member(MemberKind.Method, 1));
        Check("an overload by its parameter types", c.Resolve(w.ScaleLongRef, MemberKind.Method, w.AppAssembly) == shape.Member(MemberKind.Method, 3));
        Check("no overload with those types: the first with as many parameters", c.Resolve(w.ScaleOtherRef, MemberKind.Method, w.AppAssembly) == shape.Member(MemberKind.Method, 2));
        Check("a property reference; an indexer by its indices", c.Resolve(w.NameRef, MemberKind.Property, w.AppAssembly)?.Name == "Name" && c.Resolve(w.ItemRef, MemberKind.Property, w.AppAssembly)?.Kind == CatalogMemberKind.Indexer);
        Check("a member the type does not have, a member of a type nobody has, a reference past the table: none",
            c.Resolve(w.MissingMemberRef, MemberKind.Method, w.AppAssembly) is null && c.Resolve(w.OrphanRef, MemberKind.Method, w.AppAssembly) is null && c.Resolve(MemberToken.Ref(99), MemberKind.Method, w.AppAssembly) is null);
    }

    [Fact]
    public void Search_ranks_exact_names_then_prefixes_then_capitals_then_parts()
    {
        var w = new World();
        var c = w.Catalog;
        Check("how well a name matches", HirCatalog.Score("Shape", "Shape") == 0 && HirCatalog.Score("Shape", "shape") == 2 && HirCatalog.Score("Shape", "Sha") == 4 && HirCatalog.Score("Shape", "sha") == 6
            && HirCatalog.Score("StringBuilder", "sb") == 8 && HirCatalog.Score("StringBuilder", "SB") == 8 && HirCatalog.Score("StringBuilder", "strb") == 8 && HirCatalog.Score("read_line", "rl") == 8
            && HirCatalog.Score("Shape", "hap") == 10 && HirCatalog.Score("Shape", "xyz") is null && HirCatalog.Score("Shape", "p") == 10 && HirCatalog.Score("IShape", "s") == 10);
        Check("nothing asked, nothing found", c.Search("").Count == 0);
        var hits = c.Search("Area");
        Check("the members of public types with that exact name (an interface's private requirement and an internal type's are not listed)", hits.Count > 0 && hits.All(h => h.Member is not null && h.Name == "Area" && h.Score == 1)
            && hits.Select(h => h.FullName).SequenceEqual(["Lib.Circle.Area", "Lib.Shape.Area"]) && c.Search("Area", nonPublic: true).Select(h => h.FullName).SequenceEqual(["App.Square.Area", "Lib.Circle.Area", "Lib.IShape.Area", "Lib.Shape.Area"]), string.Join(", ", hits.Select(h => h.FullName)));
        var shapes = c.Search("shape", members: false);
        Check("without members: the types, better matches first, then shorter names",
            shapes.Select(h => h.FullName).SequenceEqual(["Lib.Shape", "Lib.IShape"]) && shapes[0] is { Score: 2, Member: null } && shapes[0].Name == "Shape" && shapes[1].Score == 10, string.Join(", ", shapes.Select(h => $"{h.FullName} {h.Score}")));
        Check("private members and internal types are left out, unless asked for", !c.Search("Secret").Any() && c.Search("Secret", nonPublic: true).Single().FullName == "Lib.Shape.Secret"
            && !c.Search("Square", members: false).Any() && c.Search("Square", members: false, nonPublic: true).Single().FullName == "App.Square" && !c.Search("sides").Any(h => h.Name == "sides"));
        Check("a module is found by its members, not by its name", !c.Search("$Module").Any() && c.Search("Twice").Single().FullName == "Lib.$Module.Twice");
        Check("hidden types and their members are not found", !c.Search("closure").Any() && !c.Search("Double").Any());
        Check("no more than the limit", c.Search("a", limit: 3).Count == 3 && c.Search("a", limit: 500).Count > 3);
    }

    [Fact]
    public void A_value_has_the_extensions_on_its_type_its_bases_its_interfaces_and_the_constraints_it_meets()
    {
        var w = new World();
        string Of(HirType type) => string.Join(" ", w.Catalog.ExtensionsOf(type).Select(e => e.Declared.First(m => m.Kind == CatalogMemberKind.Method).Name));
        Check("a number: the blocks on i32, and the generic ones without a constraint it does not meet", Of(I) == "Double Largest Anything", Of(I));
        Check("a nullable number: as the number", Of(new NullableType(I)) == "Double Largest Anything", Of(new NullableType(I)));
        Check("a bitflag enum: the bitflag block, the enum block, the unconstrained one", Of(w.Global("Lib.Modes")) == "HasAll Ordinal Anything", Of(w.Global("Lib.Modes")));
        Check("an enum: the enum block, not the bitflag one", Of(w.Global("Lib.Color")) == "Ordinal Anything", Of(w.Global("Lib.Color")));
        Check("a class that implements the interface through its base: the interface's block, the constrained generic one, the object one, its base's",
            Of(w.Global("Lib.Circle")) == "Describe Measure Identity Anything Outline", Of(w.Global("Lib.Circle")));
        Check("the class itself: its own block too", Of(w.Global("Lib.Shape")) == "Describe Measure Identity Anything Outline", Of(w.Global("Lib.Shape")));
        Check("the interface itself: its block; a constraint by the interface is for the types that implement it", Of(w.Global("Lib.IShape")) == "Describe Anything", Of(w.Global("Lib.IShape")));
        Check("a struct: only the unconstrained one", Of(w.Global("Lib.Point")) == "Anything", Of(w.Global("Lib.Point")));
        Check("a type nobody has: only the unconstrained one", Of(HirType.Named(HirCatalog.Unknown)) == "Anything", Of(HirType.Named(HirCatalog.Unknown)));
    }

    // ── The view ───────────────────────────────────────────

    [Fact]
    public void The_hir_view_writes_types_headers_signatures_and_decompiled_types()
    {
        var w = new World();
        var view = new HirView();
        var c = w.Catalog;
        var names = new GenericNames(["T", "U"], ["M"]);
        var G = w.Global("Lib.Shape");
        (HirType Type, string Text)[] types =
        [
            (I, "i32"), (HirType.Void, "void"), (G, "Lib.Shape"), (HirType.Named(TypeToken.Def(c.Find("Lib", "List", 1)!.Id), G, I), "Lib.List<Lib.Shape, i32>"),
            (HirType.Named(HirCatalog.Unknown), "?"), (new ArrayType(I), "i32[]"), (new ArrayType(G, 3), "Lib.Shape[,,]"),
            (new InlineArrayType(HirType.U8, 4), "fixed u8[4]"), (new InlineArrayType(HirType.U8, 1, G), "fixed u8[sizeof(Lib.Shape)]"), (new InlineArrayType(HirType.U8, 2, I), "fixed u8[2 * sizeof(i32)]"),
            (new NullableType(G), "Lib.Shape?"), (new ReferenceType(I, false), "&i32"), (new ReferenceType(I, true), "&mut i32"), (new PointerType(I), "i32*"), (new PointerType(I, false), "i32 const*"),
            (new FuncType([I, G], HirType.Bool), "func<i32, Lib.Shape> : bool"), (new NativeFuncType([I], HirType.Void), "func*<i32> : void"),
            (T0, "T"), (new GenericParamType(GenericOwner.Type, 1), "U"), (new GenericParamType(GenericOwner.Method, 0), "M"),
            (new GenericParamType(GenericOwner.Type, 5), "T5"), (new GenericParamType(GenericOwner.Method, 2), "M2"), (new PackExpansionType(T0), "T..."),
        ];
        foreach (var (type, text) in types)
            Check($"a type: {text}", view.Type(type, c, names) == text, view.Type(type, c, names));
        Check("without names a type parameter is written by its number", view.Type(T0, c, GenericNames.None) == "T0" && GenericNames.Of(null).Type.Count == 0
            && GenericNames.Of(c.Find("Lib", "List", 1)).Type.SequenceEqual(["T"]) && GenericNames.Of(c.Find("Lib", "List", 1), c.Find("Lib", "List", 1)!.Declared.Single(m => m.Name == "Map")).Method.SequenceEqual(["U"]));

        Check("a header: access, kind, name", view.Header(w["Lib.Shape"]) == "public class Lib.Shape : Lib.IShape", view.Header(w["Lib.Shape"]));
        Check("a header: base, then interfaces", view.Header(w["Lib.Circle"]) == "public class Lib.Circle : Lib.Shape, Lib.ISolid", view.Header(w["Lib.Circle"]));
        Check("a header: type parameters; a base with arguments", view.Header(c.Find("Lib", "List", 1)!) == "public class Lib.List<T>" && view.Header(w["Lib.IntList"]) == "public class Lib.IntList : Lib.List<i32>", view.Header(w["Lib.IntList"]));
        Check("a header: the other kinds", view.Header(w["Lib.Point"]) == "public struct Lib.Point" && view.Header(w["Lib.ISolid"]) == "public interface Lib.ISolid : Lib.IShape" && view.Header(w["Lib.Color"]) == "public enum Lib.Color"
            && view.Header(w["Lib.Modes"]) == "public bitflags Lib.Modes" && view.Header(w["Lib.Callback"]) == "internal func Lib.Callback" && view.Header(w["Lib.$Module"]) == "public module Lib.$Module" && view.Header(w["App.Square"]) == "internal class App.Square : Lib.Shape");

        var shape = w["Lib.Shape"];
        string Sig(string name, int nth = 0) => view.Signature(shape.Declared.Where(m => m.Name == name).ElementAt(nth));
        (string What, string Got, string Want)[] signatures =
        [
            ("a field", Sig("sides"), "field sides: i32"),
            ("a constant", Sig("Sides"), "static constant Sides: i32"),
            ("a static field", Sig("count"), "static field count: i32"),
            ("a constructor, by its type's name", Sig(".new"), "constructor Shape(sides: i32)"),
            ("a method", Sig("Area"), "method Area() -> f64"),
            ("a method with a parameter", Sig("Scale", 1), "method Scale(by: i64) -> void"),
            ("an operator", Sig("$op_Add"), "static operator $op_Add(a: Lib.Shape, b: Lib.Shape) -> Lib.Shape"),
            ("a conversion", Sig("$to_i32"), "static conversion $to_i32(s: Lib.Shape) -> i32"),
            ("a property", Sig("Name"), "property Name: i32"),
            ("a static property", Sig("Total"), "static property Total: i32"),
            ("an indexer", Sig("Item"), "indexer this[index: i32, index1: i64]: i32"),
            ("an event", Sig("Changed"), "event Changed: func<> : void"),
            ("an enum value", view.Signature(w["Lib.Color"].Declared[0]), "static enumvalue Red: Lib.Color"),
            ("a generic method of a generic type", view.Signature(c.Find("Lib", "List", 1)!.Declared.Single(m => m.Name == "Map")), "method Map<U>(f: func<T> : U) -> Lib.List<U>"),
        ];
        foreach (var (what, got, want) in signatures)
            Check($"a signature: {what}: {want}", got == want, got);
        var add = w["Lib.IntList"].Members().Single(m => m.Name == "Add");
        Check("a signature through a type: its arguments in place of the parameters", view.Signature(add.Member, add) == "method Add(item: i32) -> void" && view.Signature(add.Member) == "method Add(item: T) -> void", view.Signature(add.Member, add));

        string decompiled = view.Decompile(w["Lib.Circle"]);
        Check("a type decompiled: its header and its members", decompiled == "public class Lib.Circle : Lib.Shape, Lib.ISolid\n{\n    constructor Circle()\n    method Area() -> f64\n    method Volume() -> f64\n}\n", decompiled);
        string whole = view.Decompile(shape);
        Check("with documentation: the type's lines and each member's, as comments", whole.StartsWith("// A shape.\n// Of any kind.\npublic class Lib.Shape : Lib.IShape\n{\n    // How many sides.\n    field sides: i32\n", StringComparison.Ordinal)
            && whole.Contains("    // The area.\n    method Area() -> f64\n") && whole.Contains("    // The name.\n    property Name: i32\n") && whole.Contains("    method Secret() -> i32\n"), whole);
        string page = view.Decompile(shape, new DecompileOptions { NonPublic = false, Docs = false });
        Check("as a reference page: no comments, public members only", !page.Contains("//") && !page.Contains("field sides") && !page.Contains("Secret") && !page.Contains("count") && !page.Contains("origin") && page.Contains("    static constant Sides: i32\n")
            && page.StartsWith("public class Lib.Shape : Lib.IShape\n{\n", StringComparison.Ordinal), page);
        Check("the options' defaults: everything", DecompileOptions.Default is { Bodies: true, NonPublic: true, Docs: true });

        string listing = view.Listing(c, "Lib");
        Check("a namespace's listing: its name, its namespaces, the module's members as its own, its types, its extension blocks",
            listing.StartsWith("Lib\n  namespace Lib.Inner\n  static constant Version: i32\n  static method Twice(n: i32) -> i32\n  static method Hidden() -> i32\n  internal func Lib.Callback\n  public class Lib.Circle : Lib.Shape, Lib.ISolid\n", StringComparison.Ordinal)
            && listing.EndsWith("  public class Lib.$ext9\n", StringComparison.Ordinal) && listing.Contains("  public class Lib.$ext2<T>\n") && !listing.Contains("closure"), listing);
        Check("the top level's listing", view.Listing(c, "") == "(global)\n  namespace App\n  namespace Lib\n  namespace System\n", view.Listing(c, ""));
    }

    /// <summary>A language's view that only says how it writes types and members: the rest is what every view has.</summary>
    private sealed class PlainView : LanguageView
    {
        public override string Name => "plain";
        public override string Extension => ".pln";
        public override string Type(HirType type, HirCatalog catalog, GenericNames names) => type is PrimitiveType p ? p.Kind.Keyword() : catalog.TypeOf(type)?.Name ?? "?";
        public override string Header(CatalogType type) => $"{KindWord(type)} {type.Name}";
        public override string Signature(CatalogMember member, MemberView? view = null) =>
            $"{member.Name}({string.Join(", ", (view?.Parameters ?? [.. member.Parameters]).Select(p => Parameter(p, member.Type.Catalog, GenericNames.None)))})";
        public override string Decompile(CatalogType type, DecompileOptions? options = null)
        {
            var text = new System.Text.StringBuilder();
            Doc(text, type.Doc, "  ");
            Doc(text, null, "  ");
            return text.Append(Header(type)).ToString();
        }
    }

    private sealed class WordsView : LanguageView
    {
        public override string Name => "words";
        public override string Extension => ".w";
        public override IReadOnlyList<string> Keywords => ["shape", "while"];
        public override string Type(HirType type, HirCatalog catalog, GenericNames names) => "t";
        public override string Header(CatalogType type) => type.Name;
        public override string Signature(CatalogMember member, MemberView? view = null) => member.Name;
        public override string Decompile(CatalogType type, DecompileOptions? options = null) => type.Name;
    }

    [Fact]
    public void A_languages_view_has_defaults_for_what_it_does_not_write_itself()
    {
        var w = new World();
        var view = new PlainView();
        var c = w.Catalog;
        var shape = w["Lib.Shape"];
        Check("a local and a parameter", view.Local("n", I, c, parameter: false) == "local n: i32" && view.Local("s", w.Global("Lib.Shape"), c, parameter: true) == "parameter s: Shape");
        Check("a parameter in a signature", view.Parameter(new Parameter("by", HirType.I64), c, GenericNames.None) == "by: i64");
        Check("no keywords", view.Keywords.Count == 0);
        Check("a word for each kind of type", view.KindWord(shape) == "class" && view.KindWord(w["Lib.Point"]) == "struct" && view.KindWord(w["Lib.IShape"]) == "interface" && view.KindWord(w["Lib.Color"]) == "enum"
            && view.KindWord(w["Lib.Modes"]) == "bitflags" && view.KindWord(w["Lib.Callback"]) == "func" && view.KindWord(w["Lib.$Module"]) == "module");
        var twice = w["Lib.$ext0"].Declared.Single(m => m.Kind == CatalogMemberKind.Method);
        Check("an extension method is written as any member", view.ExtensionSignature(twice) == view.Signature(twice) && view.ExtensionSignature(twice) == "Double(self: i32)");
        Check("documentation as comment lines, each indented", view.Decompile(shape) == "  /// A shape.\n  /// Of any kind.\nclass Shape" && view.Decompile(w["Lib.Circle"]) == "class Circle", view.Decompile(shape));
        Check("a listing through it", view.Listing(c, "System") == "System\n  class Attribute\n  class Exception\n", view.Listing(c, "System"));

        Check("the views known from the start: Larva HIR's own", LanguageViews.All.Any(v => v is HirView) && LanguageViews.Get("hir") is HirView && LanguageViews.Get("HIR") is HirView && LanguageViews.Get(".hir") is HirView
            && LanguageViews.Get("nothing") is null);
        LanguageViews.Register(view);
        Check("a registered view is found by its name, its extension, and its extension without the dot", LanguageViews.Get("plain") == view && LanguageViews.Get(".PLN") == view && LanguageViews.Get("pln") == view && LanguageViews.All.Contains(view));
        var again = new PlainView();
        LanguageViews.Register(again);
        Check("registering a view of the same name replaces it", LanguageViews.Get("plain") == again && LanguageViews.All.Count(v => v.Name == "plain") == 1);
    }

    // ── The commands ───────────────────────────────────────

    [Fact]
    public void The_types_show_and_search_commands_write_the_catalog_through_a_view()
    {
        var w = new World();
        var view = new HirView();
        (int Code, string Output, string Error) Run(string command, params string[] words)
        {
            var output = new StringWriter { NewLine = "\n" };
            var error = new StringWriter { NewLine = "\n" };
            int code = CatalogCommands.Run(command, w.Catalog, view, words, DecompileOptions.Default, output, error);
            return (code, output.ToString(), error.ToString());
        }
        var types = Run("types");
        Check("types: every namespace that has types, each with its listing and a blank line", types.Code == 0 && types.Error == ""
            && types.Output.StartsWith("App\n", StringComparison.Ordinal) && types.Output.Contains("\n\nLib\n  namespace Lib.Inner\n") && types.Output.Contains("\n\nLib.Inner.Deep\n  public class Lib.Inner.Deep.Leaf\n\nSystem\n")
            && !types.Output.Contains("\nLib.Inner\n  namespace"), types.Output);
        var one = Run("types", "System");
        Check("types of one namespace", one == (0, "System\n  public class System.Attribute\n  public class System.Exception\n", ""), one.Output);
        var show = Run("show", "Lib.Circle", "Lib.Inner");
        Check("show: a type decompiled, a namespace listed", show.Code == 0 && show.Error == ""
            && show.Output == view.Decompile(w["Lib.Circle"]) + "\n" + "Lib.Inner\n  namespace Lib.Inner.Deep\n\n", show.Output);
        var none = Run("show");
        Check("show without a name: asks which, exit code 2", none == (2, "", "larva show: which type? (larva show System.Collections.List)\n"), none.Error);
        var wrong = Run("show", "Lib.Circle", "Lib.Shap", "Lib.Point");
        Check("show of a name that is not a type: what was found before it, the error with the names it may have meant, exit code 1 and nothing after",
            wrong.Code == 1 && wrong.Output == view.Decompile(w["Lib.Circle"]) + "\n" && wrong.Error == "larva show: no type `Lib.Shap`\n  did you mean: Lib.Shape, Lib.IShape\n", wrong.Error);
        var nothing = Run("show", "Zzz.Qqq");
        Check("show of a name nothing resembles: the error alone", nothing == (1, "", "larva show: no type `Zzz.Qqq`\n"), nothing.Error);
        var search = Run("search", "Twice");
        Check("search: a member with its type", search == (0, "Lib.$Module.static method Twice(n: i32) -> i32\n", ""), search.Output);
        var found = Run("search", "Circle");
        Check("search: a type with its namespace, then its constructor", found.Code == 0 && found.Output.StartsWith("Lib: public class Lib.Circle : Lib.Shape, Lib.ISolid\n", StringComparison.Ordinal), found.Output);
        Check("any other command searches for its words together", Run("find", "no", "such").Output == "" && Run("find", "Leaf").Output == "Lib.Inner.Deep: public class Lib.Inner.Deep.Leaf\n");
    }

    // ── The editor ─────────────────────────────────────────

    /// <summary>A document's analysis as a language gives it: here whatever the test says is at each offset.</summary>
    private sealed class Document(HirCatalog catalog) : IDocumentAnalysis
    {
        public HirCatalog Catalog { get; } = catalog;
        public Dictionary<int, CompletionRequest> Completions { get; } = [];
        public Dictionary<int, SymbolInfo> Symbols { get; } = [];
        public Dictionary<int, CallSite> Calls { get; } = [];
        public CompletionRequest? CompletionAt(int offset) => Completions.GetValueOrDefault(offset);
        public SymbolInfo? SymbolAt(int offset) => Symbols.GetValueOrDefault(offset);
        public CallSite? CallAt(int offset) => Calls.GetValueOrDefault(offset);
        public IReadOnlyList<DocumentSymbol> Outline => [];
        public IReadOnlyList<Problem> Problems => [];
        public IReadOnlyList<SemanticToken> Tokens => [];
    }

    private static string Labels(CompletionList list) => string.Join(" ", list.Items.Select(i => i.Label));

    [Fact]
    public void Completion_lists_members_namespaces_and_scopes()
    {
        var w = new World();
        var service = new LanguageService(new HirView());
        var document = new Document(w.Catalog);
        var square = w["App.Square"];
        CompletionList At(CompletionContext context, string prefix = "", CatalogType? from = null, params CompletionItem[] extra)
        {
            document.Completions[1] = new CompletionRequest(context, prefix, 7, prefix.Length) { From = from, Extra = extra };
            return service.Complete(document, 1);
        }
        Check("the service keeps its view", service.View is HirView);
        var nowhere = service.Complete(document, 400);
        Check("nothing to complete: an empty list at the position", nowhere is { Items.Count: 0, ReplaceStart: 400, ReplaceLength: 0 });
        Check("a comment or a string: nothing", At(new CompletionContext.Nothing()).Items.Count == 0);

        var instance = At(new CompletionContext.Members(w.Global("Lib.Circle"), Static: false));
        Check("after a value: its instance members and its bases', fields and properties first, then methods; no constructors, operators or indexers; then its extensions",
            Labels(instance) == "Changed Name Anything Area Describe Identity Measure Outline Scale Volume", Labels(instance));
        Check("the list replaces the word being written", instance is { ReplaceStart: 7, ReplaceLength: 0 });
        var scale = instance.Items.Single(i => i.Label == "Scale");
        Check("overloads are one item that says how many", scale is { Overloads: 2, Kind: CompletionKind.Method, Detail: "method Scale(by: i32) -> void" } && instance.Items.Single(i => i.Label == "Area") is { Overloads: 1, Doc: null, InsertText: "Area" });
        Check("each item has its kind, signature and documentation", instance.Items.Single(i => i.Label == "Name") is { Kind: CompletionKind.Property, Detail: "property Name: i32", Doc: "The name." }
            && instance.Items.Single(i => i.Label == "Changed").Kind == CompletionKind.Event && instance.Items.Single(i => i.Label == "Describe") is { Kind: CompletionKind.Method, Detail: "static method Describe(self: Lib.IShape) -> i32" });
        var inside = At(new CompletionContext.Members(w.Global("Lib.Shape"), Static: false), from: w["Lib.Shape"]);
        Check("from inside the type: its private and inherited-access members too", Labels(inside).Contains("sides") && Labels(inside).Contains("origin") && Labels(inside).Contains("Secret") && !Labels(instance).Contains("origin"), Labels(inside));
        var derived = At(new CompletionContext.Members(w.Global("Lib.Shape"), Static: false), from: w["Lib.Circle"]);
        Check("from a derived type: inherited-access members, not private ones", Labels(derived).Contains("origin") && !Labels(derived).Contains("sides") && !Labels(derived).Contains("Secret"), Labels(derived));
        var statics = At(new CompletionContext.Members(w.Global("Lib.Shape"), Static: true));
        Check("after a type: its static members (seen from no type in particular, internal ones too)", Labels(statics) == "count Reset Total Unit Sides", Labels(statics));
        var fromApp = At(new CompletionContext.Members(w.Global("Lib.Shape"), Static: true), from: square);
        var fromLib = At(new CompletionContext.Members(w.Global("Lib.Shape"), Static: true), from: w["Lib.Circle"]);
        Check("an internal member is seen from its own assembly only", !Labels(fromApp).Contains("count") && Labels(fromLib).Contains("count"), $"{Labels(fromApp)} / {Labels(fromLib)}");
        var number = At(new CompletionContext.Members(I, Static: false));
        Check("after a number: the members of the type that gives it its members, and the extensions on it", Labels(number) == "Abs Anything Double", Labels(number));
        var numberType = At(new CompletionContext.Members(I, Static: true));
        Check("after the number's type: the static extensions on it", Labels(numberType) == "Largest", Labels(numberType));
        var nullable = At(new CompletionContext.Members(new NullableType(HirType.Named(TypeToken.Def(w.Catalog.Find("Lib", "List", 1)!.Id), I)), Static: false));
        Check("after a nullable value: its type's members, with its type arguments", nullable.Items.Single(i => i.Label == "Add").Detail == "method Add(item: i32) -> void" && Labels(nullable).StartsWith("items ", StringComparison.Ordinal), Labels(nullable));
        Check("after a value of a type nobody has: nothing", At(new CompletionContext.Members(new ArrayType(I), Static: false)).Items.Count == 0);

        var filtered = At(new CompletionContext.Members(w.Global("Lib.Circle"), Static: false), prefix: "a");
        Check("with a prefix: what matches it, better matches first within a kind", Labels(filtered) == "Changed Name Anything Area Measure Scale", Labels(filtered));
        Check("an exact match of the prefix comes before a longer name of its kind", Labels(At(new CompletionContext.Members(w.Global("Lib.Circle"), Static: false), prefix: "Area")) == "Area");

        var ns = At(new CompletionContext.Namespace("Lib"));
        Check("after a namespace: the module's functions and constants, its types, its namespaces last",
            Labels(ns).StartsWith("Twice Version ", StringComparison.Ordinal) && Labels(ns).EndsWith(" Inner", StringComparison.Ordinal)
            && !Labels(ns).Contains("Hidden"), Labels(ns));
        Check("a module's function is a function, its constant a constant; a namespace says its full name", ns.Items.Single(i => i.Label == "Twice") is { Kind: CompletionKind.Function, Doc: "Two times." }
            && ns.Items.Single(i => i.Label == "Version").Kind == CompletionKind.Constant && ns.Items.Single(i => i.Label == "Inner") is { Kind: CompletionKind.Namespace, Detail: "namespace Lib.Inner" }
            && ns.Items.Single(i => i.Label == "Point").Kind == CompletionKind.Struct && ns.Items.Single(i => i.Label == "IShape").Kind == CompletionKind.Interface && ns.Items.Single(i => i.Label == "Modes").Kind == CompletionKind.Enum
            && ns.Items.Single(i => i.Label == "Shape") is { Kind: CompletionKind.Class, Detail: "public class Lib.Shape : Lib.IShape", Doc: "A shape.\nOf any kind." });
        Check("an internal type is seen from its own assembly", !Labels(At(new CompletionContext.Namespace("Lib"), from: square)).Contains("Callback") && Labels(At(new CompletionContext.Namespace("Lib"), from: w["Lib.Shape"])).Contains("Callback"));
        Check("a module's private function is seen from the module's namespace in its assembly", Labels(At(new CompletionContext.Namespace("Lib"), from: w["Lib.Shape"])).Contains("Hidden") && !Labels(At(new CompletionContext.Namespace("Lib"), from: w["Lib.Inner.Deep.Leaf"])).Contains("Hidden"));

        var locals = new[] { new ScopeSymbol("total", CompletionKind.Local, I), new ScopeSymbol("shape", CompletionKind.Parameter, w.Global("Lib.Shape")), new ScopeSymbol("T", CompletionKind.TypeParameter, T0) };
        var words = new LanguageService(new WordsView());
        document.Completions[2] = new CompletionRequest(new CompletionContext.Scope(locals, ["App"]), "", 0, 0) { From = square, Extra = [new CompletionItem("snip", CompletionKind.Snippet) { InsertText = "snip()" }] };
        var scope = words.Complete(document, 2);
        Check("a name on its own: locals and parameters, the enclosing type's members, functions, type parameters, the types in scope, types to import, namespaces, snippets, keywords",
            Labels(scope).StartsWith("shape total ", StringComparison.Ordinal) && Labels(scope).EndsWith(" App Lib System snip while", StringComparison.Ordinal), Labels(scope));
        Check("a local is written as the view writes locals; a keyword that is also a local's name is listed once, as the local",
            scope.Items.Single(i => i.Label == "total") is { Kind: CompletionKind.Local, Detail: "local total: t" } && scope.Items.Single(i => i.Label == "shape") is { Kind: CompletionKind.Parameter, Detail: "parameter shape: t" }
            && scope.Items.Single(i => i.Label == "while").Kind == CompletionKind.Keyword && scope.Items.Single(i => i.Label == "snip").InsertText == "snip()");
        Check("a type of a namespace not imported names the namespace to import, after the types in scope", scope.Items.Single(i => i.Label == "Circle") is { Import: "Lib", Detail: "Circle   (import Lib)" }
            && scope.Items.Single(i => i.Label == "Square").Import is null && Labels(scope).IndexOf(" Square ", StringComparison.Ordinal) < Labels(scope).IndexOf(" Circle ", StringComparison.Ordinal)
            && scope.Items.Single(i => i.Label == "Leaf").Import == "Lib.Inner.Deep");
        Check("the items are in the order of their ranks", scope.Items.Select(i => i.Sort).SequenceEqual(scope.Items.Select(i => i.Sort).OrderBy(x => x)) && scope.Items[0].Sort == 0 && scope.Items[^1].Sort == 14000);
        document.Completions[3] = new CompletionRequest(new CompletionContext.Scope(locals, ["Lib"], TypesOnly: true), "", 0, 0) { From = square };
        var typesOnly = words.Complete(document, 3);
        Check("where only a type can go: no members of the enclosing type, no functions", !Labels(typesOnly).Contains("Area") && !Labels(typesOnly).Contains("Twice") && Labels(typesOnly).Contains("Circle") && typesOnly.Items.Single(i => i.Label == "Circle").Import is null, Labels(typesOnly));
        document.Completions[4] = new CompletionRequest(new CompletionContext.Scope([], [], StaticOnly: true), "", 0, 0) { From = w["App.$Module"] };
        var inModule = words.Complete(document, 4);
        Check("in a module: its namespaces' contents, not the module's members as a type's", !Labels(inModule).Contains("Helper") && Labels(inModule).Contains("App"), Labels(inModule));

        Check("what a member of another type can see", LanguageService.Visible(w["Lib.IShape"].Declared[0], null) && !LanguageService.Visible(w["Lib.Shape"].Declared.Single(m => m.Name == "Secret"), null)
            && !LanguageService.Visible(w["Lib.Shape"].Declared.Single(m => m.Name == "origin"), null) && LanguageService.Visible(w["Lib.Shape"].Declared.Single(m => m.Name == "count"), null)
            && LanguageService.Visible(w["Lib.Callback"], null) && !LanguageService.Visible(w["Lib.Callback"], square) && LanguageService.Visible(w["Lib.Shape"], square));
        Check("the completion kind of each kind of type and member", LanguageService.Kind(w["Lib.Callback"]) == CompletionKind.Class && LanguageService.Kind(w["Lib.Modes"]) == CompletionKind.Enum
            && string.Join(" ", w["Lib.Shape"].Declared.Select(LanguageService.Kind).Distinct()) == "Field Constant Constructor Method Property Event"
            && LanguageService.Kind(w["Lib.Color"].Declared[0]) == CompletionKind.EnumValue && LanguageService.Kind(w["Lib.$Module"].Declared.Single(m => m.Name == "Twice")) == CompletionKind.Function);
    }

    [Fact]
    public void Hover_definition_and_signature_help_come_from_the_symbol_at_the_position()
    {
        var w = new World();
        var service = new LanguageService(new HirView());
        var document = new Document(w.Catalog);
        var shape = w["Lib.Shape"];
        var area = shape.Declared.Single(m => m.Name == "Area");
        var spot = new SourceSpot("App/Main.ant", 5, 9);
        var add = w["Lib.IntList"].Members().Single(m => m.Name == "Add");
        document.Symbols[1] = new SymbolInfo(SymbolKind.Local, "n") { Type = I, Declared = spot };
        document.Symbols[2] = new SymbolInfo(SymbolKind.Parameter, "s") { Type = w.Global("Lib.Shape") };
        document.Symbols[3] = new SymbolInfo(SymbolKind.TypeParameter, "T") { Declared = spot };
        document.Symbols[4] = new SymbolInfo(SymbolKind.Type, "Shape") { CatalogType = shape };
        document.Symbols[5] = new SymbolInfo(SymbolKind.Member, "Area") { Member = area };
        document.Symbols[6] = new SymbolInfo(SymbolKind.Namespace, "Lib.Inner");
        document.Symbols[7] = new SymbolInfo(SymbolKind.Type, "Broken");
        document.Symbols[8] = new SymbolInfo(SymbolKind.Member, "Broken");
        document.Symbols[9] = new SymbolInfo(SymbolKind.Member, "Add") { Member = add.Member, View = add };
        document.Symbols[10] = new SymbolInfo(SymbolKind.Local, "untyped");
        Check("nothing at the position: no hover, no definition, no signatures", service.Hover(document, 0) is null && service.Definition(document, 0) is null && service.Signatures(document, 0) is null);
        Check("a local: as the view writes it, where it is declared", service.Hover(document, 1) == new HoverInfo("local n: i32", null, spot));
        Check("a parameter", service.Hover(document, 2) == new HoverInfo("parameter s: Lib.Shape", null, null));
        Check("a local the language gave no type: void", service.Hover(document, 10)?.Signature == "local untyped: void");
        Check("a type parameter: its name", service.Hover(document, 3) == new HoverInfo("T", null, spot));
        Check("a type: its header, documentation and place", service.Hover(document, 4) == new HoverInfo("public class Lib.Shape : Lib.IShape", "A shape.\nOf any kind.", new SourceSpot("Lib/Shapes.ant", 10, 1)));
        Check("a member: its signature, the type it is in, documentation and place", service.Hover(document, 5) == new HoverInfo("method Area() -> f64", "In class `Shape`.\n\nThe area.", new SourceSpot("Lib/Shapes.ant", 20, 5)), service.Hover(document, 5)?.ToString());
        Check("a member through its receiver's type arguments", service.Hover(document, 9)?.Signature == "method Add(item: i32) -> void");
        Check("a namespace", service.Hover(document, 6) == new HoverInfo("namespace Lib.Inner", null, null));
        Check("a type or a member the language could not name: no hover", service.Hover(document, 7) is null && service.Hover(document, 8) is null);
        Check("the definition: where a local is declared, else the member's place, else the type's; none when no source says",
            service.Definition(document, 1) == spot && service.Definition(document, 5) == new SourceSpot("Lib/Shapes.ant", 20, 5) && service.Definition(document, 4) == new SourceSpot("Lib/Shapes.ant", 10, 1)
            && service.Definition(document, 2) is null && service.Definition(document, 6) is null && service.Definition(document, 9) is null);

        var overloads = shape.Members().Where(m => m.Name == "Scale").ToList();
        var constructor = shape.Members().Single(m => m.Member.Kind == CatalogMemberKind.Constructor);
        document.Calls[1] = new CallSite([.. overloads, add], ActiveParameter: 0, ArgumentCount: 1);
        document.Calls[2] = new CallSite([], 0, 0);
        document.Calls[3] = new CallSite([area.Type.Members().Single(m => m.Name == "Area"), constructor], ActiveParameter: 1, ArgumentCount: 1);
        document.Calls[4] = new CallSite([constructor], ActiveParameter: 3, ArgumentCount: 4);
        var help = service.Signatures(document, 1)!;
        Check("a call: one signature per candidate, with its documentation", help.Signatures.Select(s => s.Label).SequenceEqual(["method Scale(by: i32) -> void", "method Scale(by: i64) -> void", "method Add(item: i32) -> void"]) && help.Signatures.All(s => s.Doc is null));
        Check("each parameter's place in its signature", help.Signatures[0].Parameters.SequenceEqual([(13, 7)]) && help.Signatures[0].Label.Substring(13, 7) == "by: i32" && help.Signatures[2].Label.Substring(help.Signatures[2].Parameters[0].Start, help.Signatures[2].Parameters[0].Length) == "item: i32");
        Check("the first candidate with as many parameters as arguments is the active one", help is { ActiveSignature: 0, ActiveParameter: 0 });
        Check("no candidates: no help", service.Signatures(document, 2) is null);
        var second = service.Signatures(document, 3)!;
        Check("a candidate with too few parameters is passed over for the one the arguments fit", second is { ActiveSignature: 1, ActiveParameter: 1 } && second.Signatures[0].Parameters.Count == 0 && second.Signatures[1].Label == "constructor Shape(sides: i32)");
        Check("more arguments than any candidate takes: the first", service.Signatures(document, 4) is { ActiveSignature: 0, ActiveParameter: 3 });
    }

    [Fact]
    public void Semantic_kinds_and_modifiers_of_types_and_members()
    {
        var w = new World();
        (string Type, SemanticKind Kind)[] types =
        [
            ("Lib.Shape", SemanticKind.Class), ("Lib.Point", SemanticKind.Struct), ("Lib.Int32", SemanticKind.Type), ("Lib.IShape", SemanticKind.Interface), ("Lib.Color", SemanticKind.Enum),
            ("Lib.Modes", SemanticKind.Bitflags), ("Lib.$Module", SemanticKind.Namespace), ("Lib.Callback", SemanticKind.Class), ("System.Exception", SemanticKind.Exception),
            ("Lib.NotFound", SemanticKind.Exception), ("System.Attribute", SemanticKind.Attribute), ("Lib.Tag", SemanticKind.Attribute),
        ];
        foreach (var (type, kind) in types)
            Check($"{type} is a {kind}", Semantic.Of(w[type]) == kind, Semantic.Of(w[type]).ToString());
        var shape = w["Lib.Shape"];
        CatalogMember Named(string name) => shape.Declared.First(m => m.Name == name);
        Check("the kinds of members", Semantic.Of(Named("sides")) == SemanticKind.Field && Semantic.Of(Named("Sides")) == SemanticKind.Variable && Semantic.Of(w["Lib.Color"].Declared[0]) == SemanticKind.EnumMember
            && Semantic.Of(Named("Changed")) == SemanticKind.Event && Semantic.Of(Named("Name")) == SemanticKind.Property && Semantic.Of(Named("Item")) == SemanticKind.Property && Semantic.Of(Named("Area")) == SemanticKind.Method
            && Semantic.Of(Named("$op_Add")) == SemanticKind.Method && Semantic.Of(w["Lib.$Module"].Declared.Single(m => m.Name == "Twice")) == SemanticKind.Function);
        Check("a constructor is what its type is", Semantic.Of(Named(".new")) == SemanticKind.Class && Semantic.Of(w["Lib.IntList"].Declared[0]) == SemanticKind.Class);
        const SemanticModifiers library = SemanticModifiers.DefaultLibrary;
        Check("modifiers: static, readonly, from a library", Semantic.Modifiers(Named("sides"), w.LibAssembly) == SemanticModifiers.None && Semantic.Modifiers(Named("sides"), w.AppAssembly) == library
            && Semantic.Modifiers(Named("Sides"), w.LibAssembly) == (SemanticModifiers.Static | SemanticModifiers.Readonly) && Semantic.Modifiers(Named("count"), w.LibAssembly) == SemanticModifiers.Static
            && Semantic.Modifiers(Named("origin"), w.LibAssembly) == SemanticModifiers.Readonly && Semantic.Modifiers(Named("Item"), w.AppAssembly) == (SemanticModifiers.Readonly | library)
            && Semantic.Modifiers(Named("Name"), w.LibAssembly) == SemanticModifiers.None && Semantic.Modifiers(Named("Unit"), w.AppAssembly) == (SemanticModifiers.Static | library));
        Check("an enum value is readonly, not static; a module's function is not static; its constant is", Semantic.Modifiers(w["Lib.Color"].Declared[0], w.LibAssembly) == SemanticModifiers.Readonly
            && Semantic.Modifiers(w["Lib.$Module"].Declared.Single(m => m.Name == "Twice"), w.LibAssembly) == SemanticModifiers.None && Semantic.Modifiers(w["Lib.$Module"].Declared.Single(m => m.Name == "Version"), w.LibAssembly) == (SemanticModifiers.Static | SemanticModifiers.Readonly));
    }
}
