using Larva.Hir;
using Larva.Hir.Services;

namespace Larva.Polyglot.Tests;

/// <summary>
/// A library made in HIR for the generators' tests, beside a small <c>System.Core</c> that has what the shims use of the
/// real one (the root class, text, exceptions, <c>List&lt;T&gt;</c>, native memory and the layout attributes): the tests
/// need no compiler and no installed library.
/// </summary>
internal sealed class Library
{
    public static readonly HirType Void = HirType.Void, Bool = HirType.Bool, I32 = HirType.I32, I64 = HirType.I64, U8 = HirType.U8,
        F64 = HirType.F64, U64 = HirType.Of(Primitive.U64);

    private const string Interop = "System.Runtime.InteropServices";

    /// <summary>The library's assembly (<c>Acme</c>, namespace <c>Acme</c> unless a type says another).</summary>
    public HirAssembly Assembly { get; } = new() { Name = "Acme" };

    public Library(string name = "Acme") => Assembly.Name = name;

    // ── System.Core ──

    /// <summary>What the shims use of System.Core, as a frontend would have compiled it.</summary>
    public static HirAssembly Core()
    {
        var core = new HirAssembly { Name = "System.Core" };
        var any = new NamedType(core.Add(new TypeDef { Namespace = "System", Name = "Any", Kind = TypeKind.Class }), []);

        var stringDef = new TypeDef { Namespace = "System", Name = "String", Kind = TypeKind.Class, Flags = TypeFlags.Final, Base = any };
        stringDef.Generics.Add(new GenericParam("T"));
        var str = new NamedType(core.Add(stringDef), [U8]);
        int length = stringDef.AddMethod(new MethodDef("get_Length", I32) { Kind = MethodKind.Getter });
        stringDef.Properties.Add(new PropertyDef("Length", I32) { Getter = length });

        var exceptionDef = new TypeDef { Namespace = "System", Name = "Exception", Kind = TypeKind.Class, Base = any };
        var exception = new NamedType(core.Add(exceptionDef), []);
        exceptionDef.AddMethod(new MethodDef(".new", Void, new Parameter("message", str)) { Kind = MethodKind.Constructor });
        int message = exceptionDef.AddMethod(new MethodDef("get_Message", str) { Kind = MethodKind.Getter });
        exceptionDef.Properties.Add(new PropertyDef("Message", str) { Getter = message });

        foreach (string error in new[] { "ArgumentException", "FormatException" })
        {
            var errorDef = new TypeDef { Namespace = "System", Name = error, Kind = TypeKind.Class, Base = exception };
            errorDef.AddMethod(new MethodDef(".new", Void, new Parameter("message", str)) { Kind = MethodKind.Constructor });
            core.Add(errorDef);
        }

        var listDef = new TypeDef { Namespace = "System.Collections", Name = "List", Kind = TypeKind.Class, Base = any };
        listDef.Generics.Add(new GenericParam("T"));
        var item = new GenericParamType(GenericOwner.Type, 0);
        listDef.AddMethod(new MethodDef(".new", Void) { Kind = MethodKind.Constructor });
        int count = listDef.AddMethod(new MethodDef("get_Count", I32) { Kind = MethodKind.Getter });
        listDef.Properties.Add(new PropertyDef("Count", I32) { Getter = count });
        listDef.AddMethod(new MethodDef("At", item, new Parameter("index", I32)));
        listDef.AddMethod(new MethodDef("SetAt", Void, new Parameter("index", I32), new Parameter("value", item)));
        listDef.AddMethod(new MethodDef("Add", Void, new Parameter("value", item)));
        listDef.AddMethod(new MethodDef("RemoveAt", item, new Parameter("index", I32)));
        listDef.AddMethod(new MethodDef("Clear", Void));
        core.Add(listDef);

        var bytes = new PointerType(U8);
        var block = new PointerType(Void);
        var marshal = new TypeDef { Namespace = Interop, Name = "Marshal", Kind = TypeKind.Class, Flags = TypeFlags.Static };
        marshal.AddMethod(new MethodDef("PtrToStringUTF8", str, new Parameter("text", bytes), new Parameter("length", I32)) { Flags = MethodFlags.Static });
        marshal.AddMethod(new MethodDef("StringToHGlobalUTF8", bytes, new Parameter("text", str)) { Flags = MethodFlags.Static });
        marshal.AddMethod(new MethodDef("FreeHGlobal", Void, new Parameter("block", block)) { Flags = MethodFlags.Static });
        marshal.AddMethod(new MethodDef("AllocHGlobal", block, new Parameter("bytes", I64)) { Flags = MethodFlags.Static });
        core.Add(marshal);
        var memory = new TypeDef { Namespace = Interop, Name = "Memory", Kind = TypeKind.Class, Flags = TypeFlags.Static };
        memory.AddMethod(new MethodDef("Copy", Void, new Parameter("target", bytes), new Parameter("source", bytes), new Parameter("bytes", I64)) { Flags = MethodFlags.Static });
        core.Add(memory);

        var layoutDef = new TypeDef { Namespace = Interop, Name = "Layout", Kind = TypeKind.Enum, Underlying = I32 };
        var layout = new NamedType(core.Add(layoutDef), []);
        layoutDef.AddField(new FieldDef("Sequential", layout) { Flags = FieldFlags.Const | FieldFlags.Static, Value = new EnumConstant(layout, 0) });
        layoutDef.AddField(new FieldDef("Explicit", layout) { Flags = FieldFlags.Const | FieldFlags.Static, Value = new EnumConstant(layout, 1) });
        var valueLayout = new TypeDef { Namespace = Interop, Name = "ValueLayoutAttribute", Kind = TypeKind.Class, Base = any };
        valueLayout.AddMethod(new MethodDef(".new", Void, new Parameter("layout", layout)) { Kind = MethodKind.Constructor });
        core.Add(valueLayout);
        var fieldOffset = new TypeDef { Namespace = Interop, Name = "FieldOffsetAttribute", Kind = TypeKind.Class, Base = any };
        fieldOffset.AddMethod(new MethodDef(".new", Void, new Parameter("offset", I32)) { Kind = MethodKind.Constructor });
        core.Add(fieldOffset);
        return core;
    }

    // ── References to System.Core ──

    public NamedType CoreType(string ns, string name, params HirType[] arguments) =>
        new(Assembly.Reference("System.Core", ns, name, arguments.Length), arguments);

    /// <summary><c>str</c>: System.Core's String of UTF-8 units.</summary>
    public NamedType Str => CoreType("System", "String", U8);

    public NamedType Any => CoreType("System", "Any");

    public NamedType ListOf(HirType item) => CoreType("System.Collections", "List", item);

    /// <summary><c>[ValueLayout(Layout.Sequential or Explicit, Pack = p, Size = s)]</c>.</summary>
    public HirAttribute ValueLayout(bool isExplicit, int pack = 0, int size = 0)
    {
        var layout = CoreType(Interop, "Layout");
        var constructor = Assembly.Reference(new MemberRef(MemberKind.Method, Assembly.Reference("System.Core", Interop, "ValueLayoutAttribute"), ".new", 0, [layout], Void));
        var named = new List<(string, HirConstant)>();
        if (pack > 0)
            named.Add(("Pack", new IntegerConstant(pack, Primitive.I32)));
        if (size > 0)
            named.Add(("Size", new IntegerConstant(size, Primitive.I32)));
        return new HirAttribute(constructor, [new EnumConstant(layout, isExplicit ? 1 : 0)]) { Named = [.. named] };
    }

    /// <summary><c>[FieldOffset(n)]</c>.</summary>
    public HirAttribute FieldOffset(int offset)
    {
        var constructor = Assembly.Reference(new MemberRef(MemberKind.Method, Assembly.Reference("System.Core", Interop, "FieldOffsetAttribute"), ".new", 0, [I32], Void));
        return new HirAttribute(constructor, [new IntegerConstant(offset, Primitive.I32)]);
    }

    // ── Declarations ──

    /// <summary>Adds a type and gives it as a type of the library (declared before it is filled: it may name itself).</summary>
    public NamedType Add(string name, TypeKind kind, Action<TypeDef, NamedType>? fill = null, string ns = "Acme")
    {
        var definition = new TypeDef { Namespace = ns, Name = name, Kind = kind };
        var type = new NamedType(Assembly.Add(definition), []);
        if (kind == TypeKind.Class)
            definition.Base = Any;
        fill?.Invoke(definition, type);
        return type;
    }

    public NamedType Class(string name, Action<TypeDef, NamedType>? fill = null, string ns = "Acme") => Add(name, TypeKind.Class, fill, ns);

    public NamedType Struct(string name, Action<TypeDef, NamedType>? fill = null) => Add(name, TypeKind.Struct, fill);

    public NamedType Interface(string name, Action<TypeDef, NamedType>? fill = null) => Add(name, TypeKind.Interface, fill);

    /// <summary>An enum over <paramref name="underlying"/> with members numbered as given.</summary>
    public NamedType Enum(string name, HirType underlying, params (string Name, long Value)[] members) =>
        Add(name, TypeKind.Enum, (definition, self) =>
        {
            definition.Underlying = underlying;
            foreach (var (member, value) in members)
                definition.AddField(new FieldDef(member, self) { Flags = FieldFlags.Const | FieldFlags.Static, Value = new EnumConstant(self, value) });
        });

    /// <summary>The namespace's module: its functions and constants.</summary>
    public TypeDef Module(string ns = "Acme")
    {
        var module = new TypeDef { Namespace = ns, Name = "$Module", Kind = TypeKind.Class, Flags = TypeFlags.Static };
        Assembly.Add(module);
        return module;
    }

    // ── Generation ──

    public HirCatalog Catalog() => HirCatalog.Create(Core(), Assembly);

    public PolyglotModel Model(PolyglotOptions? options = null)
    {
        var catalog = Catalog();
        return PolyglotModel.Build(catalog, catalog.Assemblies[1], options);
    }

    /// <summary>The model, the shims and what they export for C.</summary>
    public (PolyglotModel Model, HirAssembly Shims, CLibrary Api) Generate(PolyglotOptions? options = null)
    {
        var catalog = Catalog();
        var model = PolyglotModel.Build(catalog, catalog.Assemblies[1], options);
        var (shims, api) = ShimGenerator.Generate(model, catalog);
        return (model, shims, api);
    }

    /// <summary>The C header of the library.</summary>
    public string Header() => CHeader.Write(Generate().Api, "Acme", "1.0");

    /// <summary>The C# face of the library.</summary>
    public string CSharp()
    {
        var (model, _, api) = Generate();
        return CSharpEmitter.Write(model, api, "acme", "1.0");
    }

    /// <summary>The JavaScript face of the library (the module, its declarations, what it leaves out).</summary>
    public (string Module, string Declarations, IReadOnlyList<string> Skipped) JavaScript()
    {
        var (model, _, api) = Generate();
        return JsEmitter.Write(model, api, "acme.runtime.js", "1.0");
    }
}

/// <summary>Members as the tests write them.</summary>
internal static class Declare
{
    public static MethodDef Method(this TypeDef type, string name, HirType result, params Parameter[] parameters)
    {
        var method = new MethodDef(name, result, parameters);
        if (type.Kind == TypeKind.Interface)
            method.Flags |= MethodFlags.Abstract;
        if ((type.Flags & TypeFlags.Static) != 0)
            method.Flags |= MethodFlags.Static;
        type.AddMethod(method);
        return method;
    }

    public static MethodDef Constructor(this TypeDef type, params Parameter[] parameters)
    {
        var method = new MethodDef(".new", HirType.Void, parameters) { Kind = MethodKind.Constructor };
        type.AddMethod(method);
        return method;
    }

    /// <summary>A property with a getter, and a setter when <paramref name="writable"/>.</summary>
    public static void Property(this TypeDef type, string name, HirType valueType, bool writable = false, string? doc = null, bool isStatic = false)
    {
        var flags = isStatic ? MethodFlags.Static : MethodFlags.None;
        int getter = type.AddMethod(new MethodDef("get_" + name, valueType) { Kind = MethodKind.Getter, Flags = flags });
        int setter = writable ? type.AddMethod(new MethodDef("set_" + name, HirType.Void, new Parameter("value", valueType)) { Kind = MethodKind.Setter, Flags = flags }) : -1;
        type.Properties.Add(new PropertyDef(name, valueType) { Getter = getter, Setter = setter, Doc = doc, Flags = isStatic ? MemberFlags.Static : MemberFlags.None });
    }

    /// <summary>An indexer over an <c>i32</c> index.</summary>
    public static void Indexer(this TypeDef type, HirType valueType, bool writable = true)
    {
        int getter = type.AddMethod(new MethodDef("get_Item", valueType, new Parameter("index", HirType.I32)) { Kind = MethodKind.Getter });
        int setter = writable
            ? type.AddMethod(new MethodDef("set_Item", HirType.Void, new Parameter("index", HirType.I32), new Parameter("value", valueType)) { Kind = MethodKind.Setter })
            : -1;
        type.Properties.Add(new PropertyDef("Item", valueType) { Indices = [HirType.I32], Getter = getter, Setter = setter });
    }

    public static void Event(this TypeDef type, string name, HirType handler)
    {
        int adder = type.AddMethod(new MethodDef("add_" + name, HirType.Void, new Parameter("handler", handler)) { Kind = MethodKind.Adder });
        int remover = type.AddMethod(new MethodDef("remove_" + name, HirType.Void, new Parameter("handler", handler)) { Kind = MethodKind.Remover });
        type.Events.Add(new EventDef(name, handler) { Adder = adder, Remover = remover });
    }

    /// <summary>An operator of the type over itself: binary, or unary when <paramref name="unary"/>.</summary>
    public static void Operator(this TypeDef type, HirType self, string symbol, bool unary = false)
    {
        Parameter[] parameters = unary ? [new Parameter("a", self)] : [new Parameter("a", self), new Parameter("b", self)];
        int method = type.AddMethod(new MethodDef("$op" + type.Operators.Count, self, parameters) { Kind = MethodKind.Operator, Flags = MethodFlags.Static });
        type.Operators.Add(new OperatorDef(symbol, unary ? Fixity.Prefix : Fixity.Binary, method));
    }

    public static FieldDef Constant(this TypeDef type, string name, HirType valueType, HirConstant value, string? doc = null)
    {
        var field = new FieldDef(name, valueType) { Flags = FieldFlags.Const, Value = value, Doc = doc };
        type.AddField(field);
        return field;
    }

    public static Parameter P(string name, HirType type) => new(name, type);

    public static FuncType Func(HirType result, params HirType[] parameters) => new(parameters, result);
}
