using Larva.Hir;
using Larva.Hir.Services;
using static Larva.Polyglot.Tests.Declare;

namespace Larva.Polyglot.Tests;

/// <summary>
/// The model's members in every language: operators (by symbol and by name), indexers, events and constants, nested
/// types, renames that a second name follows, what a language cannot express, and how each language sees a type when
/// it tells overloads apart.
/// </summary>
public sealed class MembersTests
{
    private static readonly TargetLanguage[] Languages = Enum.GetValues<TargetLanguage>();

    private static PolyglotType Type(PolyglotModel model, string name) => model.Types.Single(t => t.SourceName == name);

    private static PolyglotMember Member(PolyglotModel model, string type, string name) => Type(model, type).Members.First(m => m.Name == name);

    private static string Names(PolyglotMember member, TargetLanguage language) => string.Join("/", member.Names[language]);

    // ── Operators ──

    private static readonly string[] Binary = ["+", "-", "*", "/", "%", "==", "!=", "<", "<=", ">", ">=", "&", "|", "^", "<<", ">>"];
    private static readonly string[] Unary = ["-", "+", "!", "~", "++", "--"];

    /// <summary><c>Acme.Vec</c> with every operator the languages name, and <c>&lt;=&gt;</c>, which none does.</summary>
    private static PolyglotModel Operators()
    {
        var acme = new Library();
        acme.Struct("Vec", (t, self) =>
        {
            t.AddField(new FieldDef("X", Library.F64));
            foreach (string symbol in Binary)
                t.Operator(self, symbol);
            foreach (string symbol in Unary)
                t.Operator(self, symbol, unary: true);
            t.Operator(self, "<=>");
        });
        return acme.Model();
    }

    private static PolyglotMember Operator(PolyglotModel model, string symbol, bool unary) =>
        Type(model, "Acme.Vec").Members.Single(m => m.Kind == NameKind.Operator && m.Symbol == symbol && m.Source.Parameters.Count == (unary ? 1 : 2));

    [Theory]
    [InlineData("+", "add", "Add", "__add__")]
    [InlineData("-", "subtract", "Subtract", "__sub__")]
    [InlineData("*", "multiply", "Multiply", "__mul__")]
    [InlineData("/", "divide", "Divide", "__truediv__")]
    [InlineData("%", "remainder", "Remainder", "__mod__")]
    [InlineData("==", "equals", "Equals", "__eq__")]
    [InlineData("!=", "not_equals", "NotEquals", "__ne__")]
    [InlineData("<", "less_than", "LessThan", "__lt__")]
    [InlineData("<=", "less_or_equal", "LessOrEqual", "__le__")]
    [InlineData(">", "greater_than", "GreaterThan", "__gt__")]
    [InlineData(">=", "greater_or_equal", "GreaterOrEqual", "__ge__")]
    [InlineData("&", "and", "And", "__and__")]
    [InlineData("|", "or", "Or", "__or__")]
    [InlineData("^", "xor", "Xor", "__xor__")]
    [InlineData("<<", "shift_left", "ShiftLeft", "__lshift__")]
    [InlineData(">>", "shift_right", "ShiftRight", "__rshift__")]
    public void A_binary_operator_is_its_symbol_a_dunder_or_its_name_in_words(string symbol, string snake, string pascal, string dunder)
    {
        var plus = Operator(Operators(), symbol, unary: false);
        Assert.Equal("operator " + symbol, plus.Name);
        Assert.Equal($"Acme.Vec.operator {symbol}(Vec, Vec)", plus.Display);
        Assert.Equal("acme_vec_op_" + snake, Names(plus, TargetLanguage.C));
        Assert.Equal("operator " + symbol, Names(plus, TargetLanguage.CSharp));
        Assert.Equal(dunder, Names(plus, TargetLanguage.Python));
        string camel = char.ToLowerInvariant(pascal[0]) + pascal[1..];
        Assert.Equal(camel, Names(plus, TargetLanguage.Java));
        Assert.Equal(camel, Names(plus, TargetLanguage.TypeScript));
    }

    [Theory]
    [InlineData("-", "negate", "__neg__")]
    [InlineData("+", "plus", "__pos__")]
    [InlineData("~", "complement", "__invert__")]
    // Python has no method for these: `not x` asks __bool__, and there is no ++ or --.
    [InlineData("!", "not", "")]
    [InlineData("++", "increment", "")]
    [InlineData("--", "decrement", "")]
    public void A_unary_operator_has_its_own_names(string symbol, string word, string dunder)
    {
        var model = Operators();
        var op = Operator(model, symbol, unary: true);
        Assert.Equal("acme_vec_op_" + word, Names(op, TargetLanguage.C));
        Assert.Equal("operator " + symbol, Names(op, TargetLanguage.CSharp));
        Assert.Equal(dunder, Names(op, TargetLanguage.Python));
        Assert.Equal(word, Names(op, TargetLanguage.Java));
        Assert.Equal(word, Names(op, TargetLanguage.TypeScript));
        if (dunder.Length == 0)
            Assert.Contains(model.Diagnostics, d => d is { Code: "PG0104", Error: false } && d.Message == $"`Acme.Vec.operator {symbol}(Vec)` has no form in python: it is left out there");
    }

    [Fact]
    public void An_operator_no_language_names_is_left_out_of_all_of_them_with_a_warning()
    {
        var model = Operators();
        var spaceship = Operator(model, "<=>", unary: false);
        Assert.All(Languages, l => Assert.Empty(spaceship.Names[l]));
        Assert.Contains(model.Diagnostics, d => d.ToString() == "warning PG0104: `Acme.Vec.operator <=>(Vec, Vec)` has no form in c, csharp, python, java, typescript: it is left out there");
        // The unary and the binary operator of one symbol share their name where the language overloads: no collision.
        Assert.False(model.HasErrors, string.Join("\n", model.Diagnostics));
    }

    // ── Indexers, events, constants ──

    private static Library Tables() => Tables(out _);

    private static Library Tables(out NamedType table)
    {
        var acme = new Library();
        table = acme.Class("Table", (t, _) =>
        {
            t.Indexer(Library.I32);
            t.Event("RowAdded", Func(Library.Void, Library.I32));
            t.Constant("MaxRows", Library.I32, new IntegerConstant(100, Primitive.I32));
            t.Property("Area", Library.F64, writable: true);
        });
        acme.Class("Row", (t, _) => t.Indexer(acme.Str, writable: false));
        return acme;
    }

    [Fact]
    public void An_indexer_is_get_and_set_or_what_the_language_has_for_them()
    {
        var model = Tables().Model();
        var indexer = Member(model, "Acme.Table", "this[]");
        Assert.Equal(NameKind.Indexer, indexer.Kind);
        Assert.Equal("Acme.Table.this[]", indexer.SourceName);
        Assert.Equal("Acme.Table.this[](i32)", indexer.Display);
        Assert.Equal("Acme.Table.this[](i32)", indexer.ToString());
        Assert.Equal("acme_table_get_item/acme_table_set_item", Names(indexer, TargetLanguage.C));
        Assert.Equal("this[]", Names(indexer, TargetLanguage.CSharp));
        Assert.Equal("__getitem__/__setitem__", Names(indexer, TargetLanguage.Python));
        Assert.Equal("get/set", Names(indexer, TargetLanguage.Java));
        Assert.Equal("get/set", Names(indexer, TargetLanguage.TypeScript));
        Assert.All(Languages, l => Assert.Equal(["index"], indexer.Parameters[l]));

        var readOnly = Member(model, "Acme.Row", "this[]");
        Assert.Equal("acme_row_get_item", Names(readOnly, TargetLanguage.C));
        Assert.Equal("this[]", Names(readOnly, TargetLanguage.CSharp));
        Assert.Equal("__getitem__", Names(readOnly, TargetLanguage.Python));
        Assert.Equal("get", Names(readOnly, TargetLanguage.Java));
        Assert.Equal("get", Names(readOnly, TargetLanguage.TypeScript));
        Assert.False(model.HasErrors, string.Join("\n", model.Diagnostics));
    }

    [Fact]
    public void An_event_is_a_pair_of_functions_or_one_name()
    {
        var model = Tables().Model();
        var added = Member(model, "Acme.Table", "RowAdded");
        Assert.Equal(NameKind.Event, added.Kind);
        // Not a method: it is shown without parameters.
        Assert.Equal("Acme.Table.RowAdded", added.Display);
        Assert.Equal("acme_table_add_row_added/acme_table_remove_row_added", Names(added, TargetLanguage.C));
        Assert.Equal("RowAdded", Names(added, TargetLanguage.CSharp));
        Assert.Equal("on_row_added", Names(added, TargetLanguage.Python));
        Assert.Equal("addRowAddedListener/removeRowAddedListener", Names(added, TargetLanguage.Java));
        Assert.Equal("onRowAdded", Names(added, TargetLanguage.TypeScript));
    }

    [Fact]
    public void A_constant_is_in_capitals_but_in_csharp()
    {
        var max = Member(Tables().Model(), "Acme.Table", "MaxRows");
        Assert.Equal(NameKind.Constant, max.Kind);
        Assert.Equal("ACME_TABLE_MAX_ROWS", Names(max, TargetLanguage.C));
        Assert.Equal("MaxRows", Names(max, TargetLanguage.CSharp));
        Assert.Equal("MAX_ROWS", Names(max, TargetLanguage.Python));
        Assert.Equal("MAX_ROWS", Names(max, TargetLanguage.Java));
        Assert.Equal("MAX_ROWS", Names(max, TargetLanguage.TypeScript));
    }

    [Fact]
    public void A_conversion_is_left_out_with_a_warning()
    {
        var acme = new Library();
        acme.Struct("Vec", (t, self) =>
        {
            t.AddField(new FieldDef("X", Library.F64));
            t.AddMethod(new MethodDef("$conv0", Library.F64, P("value", self)) { Kind = MethodKind.Conversion, Flags = MethodFlags.Static | MethodFlags.Implicit });
        });
        var model = acme.Model();
        Assert.Equal(["X"], Type(model, "Acme.Vec").Members.Select(m => m.Name));
        var warning = Assert.Single(model.Diagnostics);
        Assert.Equal("warning PG0105: `Acme.Vec`: conversions are not offered to other languages yet; the conversion is left out", warning.ToString());
        Assert.False(model.HasErrors);
    }

    // ── Renames ──

    private static PolyglotOptions Renaming(TargetLanguage language, string source, string to) =>
        new() { Rename = (l, _, s, proposed) => l == language && s == source ? to : proposed };

    [Fact]
    public void In_C_a_renamed_getter_takes_its_setter_with_it()
    {
        var model = Tables().Model(Renaming(TargetLanguage.C, "Acme.Table.Area", "acme_table_get_surface"));
        var area = Member(model, "Acme.Table", "Area");
        Assert.Equal("acme_table_get_surface/acme_table_set_surface", Names(area, TargetLanguage.C));
        // The other languages keep theirs.
        Assert.Equal("getArea/setArea", Names(area, TargetLanguage.Java));
        Assert.Equal("area", Names(area, TargetLanguage.Python));
    }

    [Fact]
    public void A_second_name_that_cannot_follow_the_first_stays()
    {
        // The new name says no `_get_`: the setter has nothing to follow.
        var model = Tables().Model(Renaming(TargetLanguage.C, "Acme.Table.Area", "acme_surface_of_table"));
        Assert.Equal("acme_surface_of_table/acme_table_set_area", Names(Member(model, "Acme.Table", "Area"), TargetLanguage.C));
        model = Tables().Model(Renaming(TargetLanguage.Python, "Acme.Table.this[]", "item"));
        Assert.Equal("item/__setitem__", Names(Member(model, "Acme.Table", "this[]"), TargetLanguage.Python));
    }

    [Theory]
    [InlineData("Acme.Table.Area", "getSurface", "getSurface/setSurface")]
    [InlineData("Acme.Table.RowAdded", "addRowListener", "addRowListener/removeRowListener")]
    [InlineData("Acme.Table.this[]", "getAt", "getAt/setAt")]
    public void In_java_a_renamed_first_name_takes_the_second_with_it(string source, string to, string names)
    {
        var model = Tables().Model(Renaming(TargetLanguage.Java, source, to));
        Assert.Equal(names, Names(model.Types.SelectMany(t => t.Members).Single(m => m.SourceName == source), TargetLanguage.Java));
    }

    [Fact]
    public void Types_modules_interfaces_and_parameters_are_renamed_by_their_kind()
    {
        var acme = Tables();
        acme.Interface("IReader", (t, _) => t.Method("Read", Library.I32, P("count", Library.I32)));
        acme.Module().Method("Open", Library.Void, P("path", acme.Str));
        var asked = new List<(TargetLanguage, NameKind, string, string)>();
        var model = acme.Model(new PolyglotOptions
        {
            Languages = [TargetLanguage.Java],
            Rename = (language, kind, source, proposed) =>
            {
                asked.Add((language, kind, source, proposed));
                return (kind, source) switch
                {
                    (NameKind.Type, "Acme.Table") => "Grid",
                    (NameKind.Interface, "Acme.IReader") => "Source",
                    (NameKind.ModuleClass, "Acme") => "Acme",
                    (NameKind.Parameter, "Acme.IReader.Read.count") => "howMany",
                    _ => proposed,
                };
            },
        });
        Assert.Equal("Grid", Type(model, "Acme.Table").Names[TargetLanguage.Java]);
        Assert.Equal("Source", Type(model, "Acme.IReader").Names[TargetLanguage.Java]);
        Assert.Equal("Acme", Type(model, "Acme").Names[TargetLanguage.Java]);
        Assert.Equal(["howMany"], Member(model, "Acme.IReader", "Read").Parameters[TargetLanguage.Java]);
        // A constructor takes its type's name as it was renamed.
        Assert.Contains((TargetLanguage.Java, NameKind.Type, "Acme.Table", "Table"), asked);
        Assert.Contains((TargetLanguage.Java, NameKind.Interface, "Acme.IReader", "Reader"), asked);
        Assert.Contains((TargetLanguage.Java, NameKind.ModuleClass, "Acme", "AcmeFunctions"), asked);
        Assert.Contains((TargetLanguage.Java, NameKind.Method, "Acme.Open", "open"), asked);
        Assert.Contains((TargetLanguage.Java, NameKind.Parameter, "Acme.Open.path", "path"), asked);
        Assert.Contains((TargetLanguage.Java, NameKind.Indexer, "Acme.Table.this[]", "get"), asked);
        Assert.Contains((TargetLanguage.Java, NameKind.Event, "Acme.Table.RowAdded", "addRowAddedListener"), asked);
        Assert.Contains((TargetLanguage.Java, NameKind.Constant, "Acme.Table.MaxRows", "MAX_ROWS"), asked);
        Assert.All(asked, a => Assert.Equal(TargetLanguage.Java, a.Item1));
    }

    // ── Types ──

    [Fact]
    public void A_nested_type_is_named_in_its_owner_and_one_nested_in_what_is_not_offered_is_not_offered()
    {
        var acme = new Library();
        acme.Class("Outer");
        acme.Class("Inner", (t, _) => t.DeclaringType = 0);
        acme.Class("Deepest", (t, _) => t.DeclaringType = 1);
        acme.Class("Secret", (t, _) => t.Access = Access.Internal);
        acme.Class("Lost", (t, _) => t.DeclaringType = 3);
        var model = acme.Model();
        Assert.Equal(["Acme.Outer", "Acme.Inner", "Acme.Deepest"], model.Types.Select(t => t.SourceName));
        var inner = model.Types[1];
        Assert.Same(model.Types[0], inner.Owner);
        Assert.Same(inner, model.Types[2].Owner);
        Assert.Null(model.Types[0].Owner);
        Assert.Equal("Acme.Inner", inner.ToString());
        // C has one scope: the owner's name is in the type's.
        Assert.Equal("acme_outer_inner_t", inner.Names[TargetLanguage.C]);
        Assert.Equal("acme_outer_inner_deepest_t", model.Types[2].Names[TargetLanguage.C]);
        Assert.Equal("Inner", inner.Names[TargetLanguage.CSharp]);
        Assert.False(model.HasErrors, string.Join("\n", model.Diagnostics));
    }

    [Fact]
    public void A_nested_type_and_a_type_of_the_namespace_may_share_a_name_but_in_C()
    {
        var acme = new Library();
        acme.Class("Outer");
        acme.Class("Item", (t, _) => t.DeclaringType = 0);
        acme.Class("Item", ns: "Acme.Outer");
        var model = acme.Model();
        var errors = model.Diagnostics.Where(d => d.Error).ToList();
        // `acme_outer_item_t` twice: every other language keeps them in different scopes.
        var error = Assert.Single(errors);
        Assert.Equal("PG0101", error.Code);
        Assert.Contains("both become `acme_outer_item_t` in c:", error.Message);
    }

    [Fact]
    public void An_interface_gets_its_I_in_csharp_and_loses_it_where_the_language_drops_it()
    {
        var acme = new Library();
        acme.Interface("Reader");
        acme.Interface("IWriter");
        var model = acme.Model();
        var reader = Type(model, "Acme.Reader");
        Assert.Equal("IReader", reader.Names[TargetLanguage.CSharp]);
        Assert.Equal("Reader", reader.Names[TargetLanguage.Java]);
        Assert.Equal("acme_reader_t", reader.Names[TargetLanguage.C]);
        var writer = Type(model, "Acme.IWriter");
        Assert.Equal("IWriter", writer.Names[TargetLanguage.CSharp]);
        Assert.Equal("Writer", writer.Names[TargetLanguage.Python]);
        Assert.Equal("Writer", writer.Names[TargetLanguage.TypeScript]);
        Assert.Equal("acme_i_writer_t", writer.Names[TargetLanguage.C]);

        Assert.False(TargetRules.For(TargetLanguage.C).DropsInterfacePrefix);
        Assert.False(TargetRules.For(TargetLanguage.CSharp).DropsInterfacePrefix);
        Assert.True(TargetRules.For(TargetLanguage.Python).DropsInterfacePrefix);
        Assert.True(TargetRules.For(TargetLanguage.Java).DropsInterfacePrefix);
        Assert.True(TargetRules.For(TargetLanguage.TypeScript).DropsInterfacePrefix);
    }

    [Fact]
    public void The_functions_of_the_global_namespace_go_in_a_class_named_after_the_assembly()
    {
        var acme = new Library("Acme.Json");
        acme.Module("").Method("Load", Library.I32, P("class", Library.I32));
        var model = acme.Model(new PolyglotOptions { CSharpNamespaceRoot = "Vendor", JavaPackageRoot = "com.vendor" });
        var module = Assert.Single(model.Types);
        Assert.Equal("(global)", module.SourceName);
        Assert.Equal("AcmeJsonFunctions", module.Names[TargetLanguage.CSharp]);
        Assert.Equal("AcmeJsonFunctions", module.Names[TargetLanguage.Java]);
        Assert.Equal("", module.Names[TargetLanguage.Python]);
        // With no namespace of its own, the roots are the whole namespace.
        Assert.Equal("Vendor", module.Namespaces[TargetLanguage.CSharp]);
        Assert.Equal("com.vendor", module.Namespaces[TargetLanguage.Java]);
        Assert.Equal("", module.Namespaces[TargetLanguage.C]);
        var load = Assert.Single(module.Members);
        Assert.Equal("Load", load.SourceName);
        Assert.Equal("Load(i32)", load.Display);
        Assert.Equal("load", Names(load, TargetLanguage.C));
        // A parameter that is a reserved word, as each language escapes it.
        Assert.Equal(["class_"], load.Parameters[TargetLanguage.C]);
        Assert.Equal(["@class"], load.Parameters[TargetLanguage.CSharp]);
        Assert.Equal(["class_"], load.Parameters[TargetLanguage.Python]);
        Assert.Equal(["class_"], load.Parameters[TargetLanguage.Java]);
        Assert.Equal(["class_"], load.Parameters[TargetLanguage.TypeScript]);
    }

    [Fact]
    public void A_csharp_namespace_root_goes_before_the_librarys_own()
    {
        var acme = Tables();
        var model = acme.Model(new PolyglotOptions { CSharpNamespaceRoot = "Vendor" });
        Assert.Equal("Vendor.Acme", Type(model, "Acme.Table").Namespaces[TargetLanguage.CSharp]);
    }

    // ── How a member is shown ──

    [Fact]
    public void A_member_is_shown_with_its_parameter_types_as_the_library_writes_them()
    {
        var acme = new Library();
        acme.Class("Box", (t, self) =>
        {
            t.Generics.Add(new GenericParam("T"));
            var method = t.Method("Mix", Library.Void,
                P("a", new NullableType(Library.I32)), P("b", new ArrayType(acme.Str)), P("c", acme.ListOf(acme.Str)),
                P("d", Func(Library.Bool, Library.I32, acme.Str)), P("e", new PointerType(Library.I32)), P("f", new PointerType(Library.U8, Mutable: false)),
                P("g", new GenericParamType(GenericOwner.Type, 0)), P("h", new GenericParamType(GenericOwner.Method, 0)),
                P("i", new GenericParamType(GenericOwner.Type, 5)), P("j", new GenericParamType(GenericOwner.Method, 3)),
                P("k", new NamedType(self.Type, [Library.I64])), P("l", HirType.Char));
            method.Generics.Add(new GenericParam("M"));
            t.AddField(new FieldDef("Count", Library.I32));
        });
        var model = acme.Model();
        var mix = Member(model, "Acme.Box", "Mix");
        Assert.Equal("Acme.Box.Mix(i32?, str[], List<str>, func<i32, str> : bool, i32*, u8 const*, T, M, T5, M3, Box<i64>, char)", mix.Display);
        Assert.Equal(mix.Display, mix.ToString());
        Assert.Equal("Acme.Box.Mix", mix.SourceName);
        // A field is shown by its name alone.
        Assert.Equal("Acme.Box.Count", Member(model, "Acme.Box", "Count").Display);
    }

    [Fact]
    public void A_C_function_and_a_fixed_array_are_shown_as_the_library_writes_them()
    {
        var acme = new Library();
        acme.Class("Box", (t, _) => t.Method("Raw", Library.Void, P("call", new NativeFuncType([Library.I32], Library.Void)), P("cells", new InlineArrayType(Library.I32, 4))));
        string display = Member(acme.Model(), "Acme.Box", "Raw").Display;
        Assert.DoesNotContain("{", display);
        Assert.DoesNotContain("HirType[]", display);
    }

    // ── How a language sees a value ──

    private static (Library Acme, HirCatalog Catalog, HirType Str, HirType Table, HirType Color) Seen()
    {
        var acme = Tables(out var table);
        var color = acme.Enum("Color", Library.I32, ("Red", 0));
        var catalog = acme.Catalog();
        var library = catalog.Assemblies[1];
        return (acme, catalog, catalog.Globalize(acme.Str, library), catalog.Globalize(table, library), catalog.Globalize(color, library));
    }

    [Fact]
    public void Python_looks_at_values_as_its_own_types()
    {
        var (_, catalog, str, table, color) = Seen();
        var python = TargetRules.For(TargetLanguage.Python);
        string Looks(HirType type) => python.Looks(type, catalog);
        Assert.Equal("bool", Looks(Library.Bool));
        Assert.Equal("str", Looks(HirType.Char));
        Assert.All(new[] { Primitive.I8, Primitive.I16, Primitive.I32, Primitive.I64, Primitive.I128, Primitive.U8, Primitive.U16, Primitive.U32, Primitive.U64, Primitive.U256 },
            p => Assert.Equal("int", Looks(HirType.Of(p))));
        Assert.All(new[] { Primitive.F16, Primitive.F32, Primitive.F64, Primitive.F128 }, p => Assert.Equal("float", Looks(HirType.Of(p))));
        Assert.Equal("int", Looks(new NullableType(Library.I32)));
        Assert.Equal("buffer of i32", Looks(new ArrayType(Library.I32)));
        Assert.Equal("buffer of u64", Looks(new ArrayType(Library.U64)));
        Assert.Equal("sequence", Looks(new ArrayType(str)));
        Assert.Equal("sequence", Looks(new ArrayType(Library.I32, 2)));
        Assert.Equal("callable", Looks(Func(Library.Void)));
        Assert.Equal("str", Looks(str));
        Assert.Equal("str", Looks(new NullableType(str)));
        Assert.Equal("Acme.Table", Looks(table));
        // An enum is an IntEnum: its own class, checked before plain ints.
        Assert.Equal("Acme.Color", Looks(color));
        var pointer = new PointerType(Library.I32);
        Assert.Equal(pointer.ToString(), Looks(pointer));
    }

    [Fact]
    public void TypeScript_looks_at_values_as_its_own_types()
    {
        var (_, catalog, str, table, color) = Seen();
        var typescript = TargetRules.For(TargetLanguage.TypeScript);
        string Looks(HirType type) => typescript.Looks(type, catalog);
        Assert.Equal("boolean", Looks(Library.Bool));
        Assert.Equal("string", Looks(HirType.Char));
        Assert.All(new[] { Primitive.I64, Primitive.U64, Primitive.I128, Primitive.U128, Primitive.I256, Primitive.U256 }, p => Assert.Equal("bigint", Looks(HirType.Of(p))));
        Assert.All(new[] { Primitive.I8, Primitive.I16, Primitive.I32, Primitive.U8, Primitive.U16, Primitive.U32, Primitive.F32, Primitive.F64 },
            p => Assert.Equal("number", Looks(HirType.Of(p))));
        Assert.Equal("bigint", Looks(new NullableType(Library.I64)));
        Assert.Equal("typed array of f64", Looks(new ArrayType(Library.F64)));
        Assert.Equal("typed array of i64", Looks(new ArrayType(Library.I64)));
        Assert.Equal("array", Looks(new ArrayType(str)));
        Assert.Equal("array", Looks(new ArrayType(Library.F64, 2)));
        Assert.Equal("function", Looks(Func(Library.I32, Library.I32)));
        Assert.Equal("string", Looks(str));
        Assert.Equal("Acme.Table", Looks(table));
        // An enum is a number there: an overload over one and over an i32 cannot be told apart.
        Assert.Equal("number", Looks(color));
        var pointer = new PointerType(Library.I32);
        Assert.Equal(pointer.ToString(), Looks(pointer));
    }

    [Fact]
    public void A_language_that_does_not_dispatch_sees_a_type_as_it_is()
    {
        var (_, catalog, _, table, _) = Seen();
        foreach (var language in new[] { TargetLanguage.C, TargetLanguage.CSharp, TargetLanguage.Java })
        {
            var rules = TargetRules.For(language);
            Assert.False(rules.Dispatches);
            Assert.Equal(table.ToString(), rules.Looks(table, catalog));
            Assert.NotEqual(rules.Looks(Library.I32, catalog), rules.Looks(Library.I64, catalog));
        }
    }

    [Fact]
    public void Java_erases_type_arguments_and_boxes_optional_numbers()
    {
        var (acme, catalog, str, table, _) = Seen();
        string Erased(HirType type) => JavaRules.Erased(type, catalog);
        Assert.Equal("i32", Erased(Library.I32));
        Assert.Equal("boxed i32", Erased(new NullableType(Library.I32)));
        Assert.Equal("Acme.Table", Erased(new NullableType(table)));
        Assert.Equal("i32[]", Erased(new ArrayType(Library.I32)));
        Assert.Equal("System.String[]", Erased(new ArrayType(str)));
        var library = catalog.Assemblies[1];
        // List<i32> and List<str> are one type to the JVM.
        Assert.Equal("System.Collections.List", Erased(catalog.Globalize(acme.ListOf(Library.I32), library)));
        Assert.Equal(Erased(catalog.Globalize(acme.ListOf(Library.I32), library)), Erased(catalog.Globalize(acme.ListOf(acme.Str), library)));
        Assert.Equal("Object", Erased(new GenericParamType(GenericOwner.Type, 0)));
        Assert.Equal("Object", Erased(new GenericParamType(GenericOwner.Method, 1)));
        var pointer = new PointerType(Library.I32);
        Assert.Equal(pointer.ToString(), Erased(pointer));
    }

    [Fact]
    public void A_C_overload_takes_a_suffix_from_its_parameter_types()
    {
        var (acme, catalog, str, table, color) = Seen();
        string Word(HirType type) => CRules.TypeWord(type, catalog);
        Assert.Equal("i64", Word(Library.I64));
        Assert.Equal("bool", Word(Library.Bool));
        Assert.Equal("opt_i32", Word(new NullableType(Library.I32)));
        Assert.Equal("i32_array", Word(new ArrayType(Library.I32)));
        Assert.Equal("opt_str_array", Word(new ArrayType(new NullableType(str))));
        Assert.Equal("str", Word(str));
        Assert.Equal("table", Word(table));
        Assert.Equal("color", Word(color));
        Assert.Equal("fn", Word(Func(Library.Void)));
        Assert.Equal("x", Word(new PointerType(Library.I32)));
        Assert.Equal("x", Word(new GenericParamType(GenericOwner.Type, 0)));
        Assert.Equal("_0", CRules.OverloadSuffix([], catalog));
        Assert.Equal("_i64_str_table", CRules.OverloadSuffix([P("a", Library.I64), P("b", str), P("c", table)], catalog));

        // In a model: the first overload keeps the name, the others say their types.
        var overloads = new Library();
        overloads.Class("Writer", (t, self) =>
        {
            t.Method("Write", Library.Void);
            t.Method("Write", Library.Void, P("text", overloads.Str), P("times", new NullableType(Library.I32)));
            t.Method("Write", Library.Void, P("other", self));
        });
        Assert.Equal(["acme_writer_write", "acme_writer_write_str_opt_i32", "acme_writer_write_writer"],
            Type(overloads.Model(), "Acme.Writer").Members.Select(m => Names(m, TargetLanguage.C)));
    }

    [Theory]
    [InlineData("_")]
    [InlineData("__")]
    [InlineData("")]
    public void A_name_without_words_stays_as_it_is(string name)
    {
        Assert.Empty(Naming.Words(name));
        foreach (var style in Enum.GetValues<NameStyle>())
            Assert.Equal(name, Naming.Shape(name, style));
    }

    [Fact]
    public void A_diagnostic_says_whether_it_stops_the_generation()
    {
        Assert.Equal("error PG0101: two names meet", new PolyglotDiagnostic("PG0101", true, "two names meet").ToString());
        Assert.Equal("warning PG0104: no form", new PolyglotDiagnostic("PG0104", false, "no form").ToString());
        Assert.Equal("c, csharp, python, java, typescript", TargetRules.Known);
    }
}
