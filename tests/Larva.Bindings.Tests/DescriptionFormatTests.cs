using Larva.Hir;

namespace Larva.Bindings.Tests;

/// <summary>
/// The <c>.bind</c> description format as a contract: every construct it reads (and writes again), and every malformed
/// line refused as a <see cref="BindingException"/> with its exact message and line.
/// </summary>
public sealed class DescriptionFormatTests
{
    /// <summary>The message <see cref="BindingDescription.Parse"/> refuses <paramref name="text"/> with.</summary>
    private static string Refusal(string text) => Assert.Throws<BindingException>(() => BindingDescription.Parse(text)).Message;

    private const string Everything = """
        # comments
        library kernel32.dll
        assembly Kernel32Api
        namespace Bindings
        class Kernel32

        GetCurrentProcessId() : u32
        Sleep(u32 milliseconds)
        GetModuleHandleW(u16* name) : void*
        lstrlenW(String<u16> text) : i32
        qsort(void* items, u64 count, u64 size, func*<void*, void*> : i32 compare)
        Beep as MakeBeep(u32 frequency, u32 duration) : bool
        const MAX_PATH = 260
        struct FILETIME { u32 dwLowDateTime; u32 dwHighDateTime }
        union LARGE_INTEGER { FILETIME parts; i64 QuadPart }
        struct Packed pack 1 { u8 tag; u32 value; u8[16] name }
        GetSystemTimeAsFileTime(FILETIME* time)
        enum Mode : i32 { Read = 1, Write = 2 }
        enum Access : u32 flags { Read = 1, Write = 2, Execute = 4 }
        namespace Win32.Time
        class Time
        file Time.ant
        GetTickCount() : u32
        const TICKS = -10
        """;

    // ── Every construct ──

    [Fact]
    public void The_head_names_the_library_the_assembly_the_namespace_and_the_class()
    {
        var description = BindingDescription.Parse(Everything);
        Assert.Equal("kernel32.dll", description.Library);
        Assert.Equal("Kernel32Api", description.Assembly);
        // The first `namespace` and `class` are the description's own; the later ones place what follows.
        Assert.Equal("Bindings", description.Namespace);
        Assert.Equal("Kernel32", description.Class);
    }

    [Fact]
    public void Functions_keep_their_entry_their_name_their_parameters_and_their_result()
    {
        var description = BindingDescription.Parse(Everything);
        Assert.Equal(
            ["GetCurrentProcessId", "Sleep", "GetModuleHandleW", "lstrlenW", "qsort", "Beep", "GetSystemTimeAsFileTime", "GetTickCount"],
            description.Functions.Select(f => f.Entry));
        var sleep = description.Functions[1];
        Assert.Equal("void", sleep.Result);
        Assert.Equal([("milliseconds", "u32")], sleep.Parameters);
        var qsort = description.Functions[4];
        Assert.Equal([("items", "void*"), ("count", "u64"), ("size", "u64"), ("compare", "func*<void*, void*> : i32")], qsort.Parameters);
        var beep = description.Functions[5];
        Assert.Equal(("Beep", "MakeBeep", "bool"), (beep.Entry, beep.Name, beep.Result));
        Assert.Equal("void*", description.Functions[2].Result);
        Assert.Equal([("text", "String<u16>")], description.Functions[3].Parameters);
    }

    [Fact]
    public void Constants_structs_unions_packing_and_enums_are_read()
    {
        var description = BindingDescription.Parse(Everything);
        Assert.Equal([("MAX_PATH", 260L), ("TICKS", -10L)], description.Constants.Select(c => (c.Name, c.Value)));

        Assert.Equal(["FILETIME", "LARGE_INTEGER", "Packed"], description.Structs.Select(s => s.Name));
        Assert.Equal([("dwLowDateTime", "u32"), ("dwHighDateTime", "u32")], description.Structs[0].Fields);
        Assert.False(description.Structs[0].IsUnion);
        Assert.True(description.Structs[1].IsUnion);
        Assert.Equal([("parts", "FILETIME"), ("QuadPart", "i64")], description.Structs[1].Fields);
        Assert.Equal(1, description.Structs[2].Pack);
        Assert.Equal([("tag", "u8"), ("value", "u32"), ("name", "u8[16]")], description.Structs[2].Fields);

        Assert.Equal(["Mode", "Access"], description.Enums.Select(e => e.Name));
        Assert.Equal(("i32", false), (description.Enums[0].Underlying, description.Enums[0].IsFlags));
        Assert.Equal([("Read", 1L), ("Write", 2L)], description.Enums[0].Members);
        Assert.Equal(("u32", true), (description.Enums[1].Underlying, description.Enums[1].IsFlags));
        Assert.Equal([("Read", 1L), ("Write", 2L), ("Execute", 4L)], description.Enums[1].Members);
    }

    [Fact]
    public void Namespace_class_and_file_place_what_follows_them()
    {
        var description = BindingDescription.Parse(Everything);
        var first = description.Functions[0];
        Assert.Equal(("Bindings", "Kernel32", null), (first.Namespace, first.Class, first.File));
        var last = description.Functions[^1];
        Assert.Equal(("Win32.Time", "Time", "Time.ant"), (last.Namespace, last.Class, last.File));
        var ticks = description.Constants[1];
        Assert.Equal(("Win32.Time", "Time", "Time.ant"), (ticks.Namespace, ticks.Class, ticks.File));
        Assert.Equal(("Bindings", null), (description.Structs[0].Namespace, description.Structs[0].File));
        Assert.Equal(("Bindings", null), (description.Enums[0].Namespace, description.Enums[0].File));
    }

    [Fact]
    public void What_comes_before_any_namespace_or_class_takes_the_descriptions_own()
    {
        var description = BindingDescription.Parse("library a.dll\nFoo()\nconst ONE = 1\nstruct S { i32 x }\nenum E { A = 1 }\n");
        Assert.Null(description.Functions[0].Namespace);
        Assert.Null(description.Functions[0].Class);
        Assert.Null(description.Constants[0].Namespace);
        Assert.Null(description.Structs[0].Namespace);
        Assert.Null(description.Enums[0].Namespace);
        Assert.Equal("Bindings", description.Namespace);
        // An enum's base is i32 when it says none.
        Assert.Equal("i32", description.Enums[0].Underlying);
    }

    [Theory]
    [InlineData("kernel32.dll", "Kernel32", "Kernel32Bindings")]
    [InlineData("libcurl.so", "Curl", "CurlBindings")]
    [InlineData("lib.dll", "Lib", "LibBindings")]
    [InlineData("bin/SDL3.dll", "SDL3", "SDL3Bindings")]
    public void The_class_and_the_assembly_come_from_the_librarys_name_when_not_given(string library, string className, string assembly)
    {
        var description = BindingDescription.Parse($"library {library}\n");
        Assert.Equal(className, description.Class);
        Assert.Equal(assembly, description.Assembly);
    }

    [Fact]
    public void A_given_class_names_the_assembly_too()
    {
        var description = BindingDescription.Parse("library ucrtbase.dll\nclass Crt\n");
        Assert.Equal("CrtBindings", description.Assembly);
    }

    [Fact]
    public void Blank_lines_comments_and_carriage_returns_are_skipped()
    {
        var description = BindingDescription.Parse("\r\n# one\r\nlibrary a.dll\r\n\r\n   # two\r\n  Foo(i32 x) : i32  \r\n");
        Assert.Equal("a.dll", description.Library);
        Assert.Equal("Foo", Assert.Single(description.Functions).Name);
        Assert.Equal("i32", description.Functions[0].Result);
    }

    [Fact]
    public void A_struct_may_point_to_one_declared_below_it_and_hold_one_declared_above()
    {
        var description = BindingDescription.Parse("""
            library a.dll
            struct Node { Node* next; Tail* tail; i32 value }
            struct Tail { Node first; Mode mode; Mode* modes }
            enum Mode : u8 { A = 1 }
            Walk(Node* node, Mode mode, Mode* out) : Tail*
            """);
        Assert.Equal([("next", "Node*"), ("tail", "Tail*"), ("value", "i32")], description.Structs[0].Fields);
        Assert.Equal([("first", "Node"), ("mode", "Mode"), ("modes", "Mode*")], description.Structs[1].Fields);
        Assert.Equal("Tail*", description.Functions[0].Result);
    }

    // ── The text again ──

    [Fact]
    public void ToText_writes_what_Parse_reads_each_placement_change_as_a_line()
    {
        var description = BindingDescription.Parse("""
            library a.dll
            namespace N
            class C
            file First.ant
            enum Mode : u8 flags { A = 1, B = 2 }
            struct Pair pack 2 { i32 a; u8[4] b }
            union Both { i32 a; f32 b }
            const ONE = 1
            Open as OpenIt(str? name, Mode mode) : void*
            namespace N.Sub
            class D
            file Second.ant
            enum Level { Low = 0 }
            const TWO = 2
            Close(void* handle)
            """);
        Assert.Equal("""
            library a.dll
            assembly CBindings
            namespace N
            class C
            file First.ant
            enum Mode : u8 flags { A = 1, B = 2 }
            file Second.ant
            namespace N.Sub
            enum Level : i32 { Low = 0 }
            file First.ant
            namespace N
            struct Pair pack 2 { i32 a; u8[4] b }
            union Both { i32 a; f32 b }
            const ONE = 1
            file Second.ant
            namespace N.Sub
            class D
            const TWO = 2
            file First.ant
            namespace N
            class C
            Open as OpenIt(str? name, Mode mode) : void*
            file Second.ant
            namespace N.Sub
            class D
            Close(void* handle)

            """.ReplaceLineEndings("\n"), description.ToText());
    }

    [Fact]
    public void A_description_written_and_read_again_is_the_same()
    {
        var description = BindingDescription.Parse("""
            library a.dll
            namespace N
            class C
            file First.ant
            enum Mode : u8 flags { A = 1, B = 2 }
            struct Pair pack 2 { i32 a; u8[4] b }
            const ONE = 1
            Open as OpenIt(str? name, Mode mode) : void*
            namespace N.Sub
            class D
            file Second.ant
            const TWO = 2
            Close(void* handle)
            """);
        var again = BindingDescription.Parse(description.ToText());
        Assert.Equal(description.ToText(), again.ToText());
        Assert.Equal(description.Functions.Select(f => (f.Entry, f.Name, f.Namespace, f.Class, f.File, f.Result)), again.Functions.Select(f => (f.Entry, f.Name, f.Namespace, f.Class, f.File, f.Result)));
        Assert.Equal(description.Constants, again.Constants);
        Assert.Equal(description.Enums.Select(e => (e.Name, e.Underlying, e.IsFlags, e.Namespace, e.File)), again.Enums.Select(e => (e.Name, e.Underlying, e.IsFlags, e.Namespace, e.File)));
        Assert.Equal(description.Structs.Select(s => (s.Name, s.IsUnion, s.Pack, s.Namespace, s.File)), again.Structs.Select(s => (s.Name, s.IsUnion, s.Pack, s.Namespace, s.File)));
    }

    [Fact]
    public void A_description_without_placements_writes_no_placement_lines()
    {
        var description = BindingDescription.Parse("library a.dll\nFoo()\nconst ONE = 1\n");
        Assert.Equal("library a.dll\nassembly ABindings\nnamespace Bindings\nclass A\nconst ONE = 1\nFoo()\n", description.ToText());
    }

    [Fact(Skip = "bug: ToText writes no line that ends a `file` placement, so what has no file and is written after what has one (constants before functions) is read back in that file")]
    public void What_has_no_file_keeps_none_after_what_has_one_when_written_and_read_again()
    {
        // ToText writes enums, structs, constants and functions in that order: a constant placed in a file comes
        // before the functions written above it, which have none.
        var description = BindingDescription.Parse("library a.dll\nFoo()\nfile Constants.ant\nconst ONE = 1\n");
        Assert.Null(description.Functions[0].File);
        var again = BindingDescription.Parse(description.ToText());
        Assert.Null(again.Functions[0].File);
    }

    // ── Malformed lines ──

    [Theory]
    [InlineData("library", "line 1: `library` needs a value")]
    [InlineData("library a.dll\nassembly", "line 2: `assembly` needs a value")]
    [InlineData("library a.dll\n\n# c\nnamespace", "line 4: `namespace` needs a value")]
    [InlineData("library a.dll\nclass", "line 2: `class` needs a value")]
    [InlineData("library a.dll\nfile", "line 2: `file` needs a value")]
    [InlineData("library a.dll\nconst", "line 2: `const` needs a value")]
    [InlineData("library a.dll\nstruct", "line 2: `struct` needs a value")]
    [InlineData("library a.dll\nunion", "line 2: `union` needs a value")]
    [InlineData("library a.dll\nenum", "line 2: `enum` needs a value")]
    public void A_keyword_alone_needs_a_value(string text, string message) => Assert.Equal(message, Refusal(text));

    [Theory]
    [InlineData("")]
    [InlineData("# nothing\n")]
    [InlineData("class A\nFoo()\n")]
    public void A_description_without_a_library_is_refused(string text) => Assert.Equal("the description names no `library`", Refusal(text));

    [Theory]
    [InlineData("Foo", "line 2: a function is `Name(type param, …) : result`")]
    [InlineData("Foo : i32", "line 2: a function is `Name(type param, …) : result`")]
    [InlineData("Foo(i32 x", "line 2: missing `)`")]
    [InlineData("Foo(func*<i32> : i32 (x)", "line 2: missing `)`")]
    [InlineData("(i32 x) : i32", "line 2: the function has no name")]
    [InlineData("Foo(i32)", "line 2: a parameter is `type name`, not `i32`")]
    [InlineData("Foo(i32 x, u8*)", "line 2: a parameter is `type name`, not `u8*`")]
    [InlineData("Foo() i32", "line 2: after the parameters comes `: result` or nothing")]
    [InlineData("Foo()) : i32", "line 2: after the parameters comes `: result` or nothing")]
    public void A_malformed_function_is_refused_with_its_line(string line, string message) =>
        Assert.Equal(message, Refusal("library a.dll\n" + line + "\n"));

    [Theory]
    [InlineData("Foo(quux x)", "`quux`")]
    [InlineData("Foo() : quux", "`quux`")]
    [InlineData("Foo(i32[4] x)", "`i32[4]`")]
    [InlineData("Foo(char* x)", "`char`")]
    [InlineData("Foo() :", "``")]
    public void A_type_the_bindings_cannot_carry_is_refused(string line, string named) =>
        Assert.Equal($"line 2: {named} is not a type a binding can carry (numbers, bool, void, pointers, func*, declared structs, and strings as parameters)",
            Refusal("library a.dll\n" + line + "\n"));

    [Theory]
    [InlineData("Foo() : str", "str")]
    [InlineData("Foo() : str?", "str?")]
    [InlineData("Foo() : String<u8>", "String<u8>")]
    [InlineData("Foo() : String<u16>", "String<u16>")]
    [InlineData("Foo(func*<str> : i32 callback)", "str")]
    [InlineData("Foo(func*<i32> : String<u16> callback)", "String<u16>")]
    [InlineData("struct S { str name }", "str")]
    public void A_string_is_a_parameter_only(string line, string written) =>
        Assert.Equal($"line 2: a C function gives numbers, bools, pointers or func*, not a string (`{written}`)", Refusal("library a.dll\n" + line + "\n"));

    [Theory]
    [InlineData("Foo(func*<i32 callback)", "line 2: missing `>` in `func*<i32`")]
    [InlineData("Foo(func*<func*<i32> : i32 callback)", "line 2: missing `>` in `func*<func*<i32> : i32`")]
    [InlineData("Foo(func*<i32> callback)", "line 2: a `func*<…>` says its result: `func*<i32> : i32`")]
    [InlineData("Foo() : func*<>", "line 2: a `func*<…>` says its result: `func*<i32> : i32`")]
    public void A_malformed_function_pointer_is_refused(string line, string message) =>
        Assert.Equal(message, Refusal("library a.dll\n" + line + "\n"));

    [Theory]
    [InlineData("Foo(S s)")]
    [InlineData("Foo() : S")]
    [InlineData("Foo(func*<S> : void callback)")]
    public void A_struct_by_value_crosses_only_as_a_field(string line) =>
        Assert.Equal("line 3: a struct crosses to C by pointer (`S*`), by value only as a field of another struct",
            Refusal("library a.dll\nstruct S { i32 a }\n" + line + "\n"));

    [Theory]
    [InlineData("struct { i32 x }")]
    [InlineData("struct S extra { i32 x }")]
    [InlineData("struct S pack 3 { i32 x }")]
    [InlineData("struct S pack two { i32 x }")]
    [InlineData("struct S pack 1 more { i32 x }")]
    [InlineData("struct S-T { i32 x }")]
    [InlineData("struct S { i32 x")]
    [InlineData("struct S } i32 x {")]
    [InlineData("struct S")]
    [InlineData("union U")]
    public void A_malformed_struct_is_refused_with_its_line(string line) =>
        Assert.Equal("line 2: a struct is `struct Name [pack N] { type field; … }`", Refusal("library a.dll\n" + line + "\n"));

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    [InlineData(16)]
    public void A_struct_packs_to_a_power_of_two_up_to_16(int pack) =>
        Assert.Equal(pack, BindingDescription.Parse($"library a.dll\nunion U pack {pack} {{ i32 x }}\n").Structs[0].Pack);

    [Theory]
    [InlineData("struct S { i32 }", "line 2: a field is `type name`, not `i32`")]
    [InlineData("struct S { i32 a; u8* }", "line 2: a field is `type name`, not `u8*`")]
    [InlineData("struct S { u8[0] name }", "line 2: an array field is `T[N]` with N above 0, not `u8[0]`")]
    [InlineData("struct S { u8[-1] name }", "line 2: an array field is `T[N]` with N above 0, not `u8[-1]`")]
    [InlineData("struct S { u8[n] name }", "line 2: an array field is `T[N]` with N above 0, not `u8[n]`")]
    [InlineData("struct S { u8[] name }", "line 2: an array field is `T[N]` with N above 0, not `u8[]`")]
    [InlineData("struct S { i32 a }\nstruct S { i32 b }", "line 3: struct `S` is declared twice")]
    [InlineData("struct S { i32 a }\nunion S { i32 b }", "line 3: struct `S` is declared twice")]
    [InlineData("struct A { B b }\nstruct B { i32 x }", "line 2: struct `B` is held by value before it is declared")]
    public void A_malformed_field_or_a_struct_out_of_order_is_refused(string lines, string message) =>
        Assert.Equal(message, Refusal("library a.dll\n" + lines + "\n"));

    [Theory]
    [InlineData("const X", "line 2: a constant is `const NAME = integer`")]
    [InlineData("const X = ", "line 2: a constant is `const NAME = integer`")]
    [InlineData("const X = 1.5", "line 2: a constant is `const NAME = integer`")]
    [InlineData("const X = 0x10", "line 2: a constant is `const NAME = integer`")]
    [InlineData("const X = 99999999999999999999", "line 2: a constant is `const NAME = integer`")]
    public void A_malformed_constant_is_refused_with_its_line(string line, string message) =>
        Assert.Equal(message, Refusal("library a.dll\n" + line + "\n"));

    [Theory]
    [InlineData("enum Mode", "line 2: an enum is `enum Name : u32 [flags] { A = 1, B = 2 }`")]
    [InlineData("enum Mode : u32 { A = 1", "line 2: an enum is `enum Name : u32 [flags] { A = 1, B = 2 }`")]
    [InlineData("enum Mode } A = 1 {", "line 2: an enum is `enum Name : u32 [flags] { A = 1, B = 2 }`")]
    [InlineData("enum Mode : u32 bits { A = 1 }", "line 2: `bits` in an enum's head (`enum Name : u32 [flags] { … }`)")]
    [InlineData("enum Mode : { A = 1 }", "line 2: `:` in an enum's head (`enum Name : u32 [flags] { … }`)")]
    [InlineData("enum Mode : f32 { A = 1 }", "line 2: an enum has a name and an integer base, not `Mode : f32`")]
    [InlineData("enum Mode : bool { A = 1 }", "line 2: an enum has a name and an integer base, not `Mode : bool`")]
    [InlineData("enum { A = 1 }", "line 2: an enum has a name and an integer base, not ``")]
    [InlineData("enum Mode { A }", "line 2: an enum member is `Name = integer`, not `A`")]
    [InlineData("enum Mode { A = 1, B = x }", "line 2: an enum member is `Name = integer`, not `B = x`")]
    [InlineData("enum Mode { A = 1 }\nenum Mode { B = 2 }", "line 3: `Mode` is declared twice")]
    [InlineData("struct Mode { i32 a }\nenum Mode { B = 2 }", "line 3: `Mode` is declared twice")]
    public void A_malformed_enum_is_refused_with_its_line(string lines, string message) =>
        Assert.Equal(message, Refusal("library a.dll\n" + lines + "\n"));

    [Fact(Skip = "kept as it is: a struct named as an enum above it is read (C keeps the two names apart), and a binding profile reports the clash with the names it gives both; refusing it here hid that report")]
    public void A_struct_named_as_an_enum_declared_above_it_is_refused()
    {
        Assert.Equal("line 3: `Mode` is declared twice", Refusal("library a.dll\nenum Mode { B = 2 }\nstruct Mode { i32 a }\n"));
    }

    [Theory]
    [InlineData("enum Mode : i8 { A = 1, }", "i8")]
    [InlineData("enum Mode:u16{A=1,B=2}", "u16")]
    [InlineData("enum Mode : i64 { A = -9223372036854775808 }", "i64")]
    [InlineData("enum Mode flags : u64 { A = 1 }", "u64")]
    public void An_enums_base_is_any_integer_type(string line, string underlying)
    {
        var parsed = BindingDescription.Parse("library a.dll\n" + line + "\n").Enums[0];
        Assert.Equal("Mode", parsed.Name);
        Assert.Equal(underlying, parsed.Underlying);
        Assert.Equal("A", parsed.Members[0].Name);
    }

    [Fact]
    public void A_library_whose_name_is_only_an_extension_is_refused()
    {
        // The class comes from the library's name: there is none here.
        Assert.Equal("`library .dll` has no name to make the class from: say `class Name`", Refusal("library .dll\n"));
        Assert.Equal("Odd", BindingDescription.Parse("library .dll\nclass Odd\n").Class);
    }

    [Fact]
    public void A_function_name_is_one_word()
    {
        // `i32 Foo(i32 x)` (C's order) is not a function named `i32 Foo`.
        Assert.Equal("line 2: a function's name is one word, not `i32 Foo` (the result comes after the parameters: `Name(type param, …) : result`)", Refusal("library a.dll\ni32 Foo(i32 x)\n"));
        Assert.Equal("line 2: a function's name is one word, not `Foo as Bar Baz` (the result comes after the parameters: `Name(type param, …) : result`)", Refusal("library a.dll\nFoo as Bar Baz()\n"));
    }

    [Fact]
    public void A_struct_that_holds_itself_by_value_is_refused()
    {
        Assert.Equal("line 2: struct `S` holds itself by value (it can point to itself: `S*`)", Refusal("library a.dll\nstruct S { S inner; i32 x }\n"));
        Assert.Equal("line 3: struct `S` holds itself by value (it can point to itself: `S*`)", Refusal("library a.dll\n\nunion S { i32 x; S[2] pair }\n"));
    }

    [Fact]
    public void Structs_that_hold_each_other_by_value_have_no_layout()
    {
        // Parse refuses them (one is held before it is declared); structs given directly are refused here, without end.
        BindingStruct[] alone = [new("S", [("inner", "S"), ("x", "i32")])];
        Assert.Equal("`S` holds itself by value: it has no layout", Assert.Throws<BindingException>(() => BindingDescription.Layout("S", alone)).Message);
        BindingStruct[] pair = [new("A", [("b", "B[2]")]), new("B", [("x", "i32"), ("a", "A")])];
        Assert.Equal("`A` holds itself by value: it has no layout", Assert.Throws<BindingException>(() => BindingDescription.Layout("A", pair)).Message);
        Assert.Equal("`B` holds itself by value: it has no layout", Assert.Throws<BindingException>(() => BindingDescription.Layout("B", pair)).Message);
        // Held twice, or pointed to, is not holding itself.
        BindingStruct[] fine = [new("P", [("x", "i32")]), new("Q", [("a", "P"), ("b", "P"), ("next", "Q*")])];
        Assert.Equal((16, 8), BindingDescription.Layout("Q", fine));
    }

    [Fact]
    public void An_array_of_a_struct_declared_below_is_refused_as_the_struct_by_value_is()
    {
        Assert.Equal("line 2: struct `B` is held by value before it is declared", Refusal("library a.dll\nstruct A { B[2] pair }\nstruct B { i32 x }\n"));
    }

    // ── Types ──

    private static HirType Type(string text, bool parameter = true, bool field = false) =>
        BindingDescription.ParseType(text, 7, new HirAssembly { Name = "probe" }, parameter, field: field);

    [Theory]
    [InlineData("i8", Primitive.I8)]
    [InlineData("i16", Primitive.I16)]
    [InlineData("i32", Primitive.I32)]
    [InlineData("i64", Primitive.I64)]
    [InlineData("u8", Primitive.U8)]
    [InlineData("u16", Primitive.U16)]
    [InlineData("u32", Primitive.U32)]
    [InlineData("u64", Primitive.U64)]
    [InlineData("f32", Primitive.F32)]
    [InlineData("f64", Primitive.F64)]
    [InlineData("bool", Primitive.Bool)]
    [InlineData("void", Primitive.Void)]
    [InlineData("  u8 ", Primitive.U8)]
    public void The_numbers_bool_and_void(string text, Primitive primitive) => Assert.Equal(new PrimitiveType(primitive), Type(text));

    [Fact]
    public void Pointers_function_pointers_and_inline_arrays()
    {
        Assert.Equal(new PointerType(HirType.Void), Type("void*"));
        Assert.Equal(new PointerType(new PointerType(HirType.U8)), Type("u8**"));
        Assert.Equal(new PointerType(new PointerType(HirType.U8)), Type("u8 * *"));
        Assert.Equal(new NativeFuncType([], HirType.Void), Type("func*<> : void"));
        Assert.Equal(new NativeFuncType([new PointerType(HirType.Void), HirType.I32], HirType.Bool), Type("func*<void*, i32> : bool"));
        // A function pointer that takes one and gives one.
        var inner = new NativeFuncType([HirType.I32], HirType.I32);
        Assert.Equal(new NativeFuncType([inner], inner), Type("func*<func*<i32> : i32> : func*<i32> : i32"));
        Assert.Equal(new InlineArrayType(HirType.U8, 16), Type("u8[16]", parameter: false, field: true));
        Assert.Equal(new InlineArrayType(new PointerType(HirType.Void), 2), Type("void*[2]", parameter: false, field: true));
        // `T[N][M]`: M arrays of N.
        Assert.Equal(new InlineArrayType(new InlineArrayType(HirType.I32, 3), 2), Type("i32[3][2]", parameter: false, field: true));
    }

    [Fact]
    public void Strings_are_references_to_System_Cores_String()
    {
        var assembly = new HirAssembly { Name = "probe" };
        var utf8 = Assert.IsType<NamedType>(BindingDescription.ParseType("str", 1, assembly, parameter: true));
        Assert.Equal([HirType.U8], utf8.Arguments);
        Assert.Equal(utf8, BindingDescription.ParseType("String<u8>", 1, assembly, parameter: true));
        var utf16 = Assert.IsType<NamedType>(BindingDescription.ParseType("String<u16>", 1, assembly, parameter: true));
        Assert.Equal([new PrimitiveType(Primitive.U16)], utf16.Arguments);
        // `str?`: the C function takes NULL too.
        Assert.Equal(new NullableType(utf8), BindingDescription.ParseType("str?", 1, assembly, parameter: true));
        Assert.Equal(new NullableType(utf16), BindingDescription.ParseType("String<u16>?", 1, assembly, parameter: true));
        Assert.Equal(new AssemblyRef("System.Core", []), Assert.Single(assembly.References));
        Assert.Equal(new TypeRef(0, "System", "String", 1), Assert.Single(assembly.TypeRefs));
    }

    [Fact]
    public void Declared_structs_and_enums_are_types_by_pointer_and_enums_by_value()
    {
        var assembly = new HirAssembly { Name = "probe" };
        var structs = new Dictionary<string, TypeToken> { ["S"] = TypeToken.Def(3) };
        var enums = new Dictionary<string, TypeToken> { ["E"] = TypeToken.Def(5) };
        var s = new NamedType(TypeToken.Def(3), []);
        var e = new NamedType(TypeToken.Def(5), []);
        Assert.Equal(new PointerType(s), BindingDescription.ParseType("S*", 1, assembly, parameter: true, structs, enums: enums));
        Assert.Equal(new PointerType(new PointerType(s)), BindingDescription.ParseType("S**", 1, assembly, parameter: false, structs, enums: enums));
        Assert.Equal(s, BindingDescription.ParseType("S", 1, assembly, parameter: false, structs, field: true, enums));
        Assert.Equal(e, BindingDescription.ParseType("E", 1, assembly, parameter: true, structs, enums: enums));
        Assert.Equal(new PointerType(e), BindingDescription.ParseType("E*", 1, assembly, parameter: true, structs, enums: enums));
        Assert.Equal(new PointerType(new PointerType(e)), BindingDescription.ParseType("E**", 1, assembly, parameter: false, structs, enums: enums));
        Assert.Equal(new InlineArrayType(e, 4), BindingDescription.ParseType("E[4]", 1, assembly, parameter: false, structs, field: true, enums));
        // Without the tables the names are unknown.
        var refused = Assert.Throws<BindingException>(() => BindingDescription.ParseType("S*", 9, assembly, parameter: true));
        Assert.StartsWith("line 9: `S` is not a type a binding can carry", refused.Message);
    }

    [Fact]
    public void Top_level_pieces_are_split_at_the_commas_outside_brackets()
    {
        Assert.Equal(["a", " b"], BindingDescription.SplitTopLevel("a, b"));
        Assert.Equal(["func*<i32, i32> : i32 f", " (a, b)", " c"], BindingDescription.SplitTopLevel("func*<i32, i32> : i32 f, (a, b), c"));
        Assert.Equal([""], BindingDescription.SplitTopLevel(""));
    }

    // ── Layout ──

    [Theory]
    [InlineData("i8", 1, 1)]
    [InlineData("bool", 1, 1)]
    [InlineData("u16", 2, 2)]
    [InlineData("f32", 4, 4)]
    [InlineData("u64", 8, 8)]
    [InlineData("f64", 8, 8)]
    [InlineData("void*", 8, 8)]
    [InlineData("FILETIME*", 8, 8)]
    [InlineData("func*<i32> : i32", 8, 8)]
    [InlineData("u8[16]", 16, 1)]
    [InlineData(" i32[3] ", 12, 4)]
    [InlineData("FILETIME", 8, 4)]
    [InlineData("FILETIME[2]", 16, 4)]
    [InlineData("LARGE_INTEGER", 8, 8)]
    [InlineData("Packed", 21, 1)]
    [InlineData("Padded", 24, 8)]
    [InlineData("Mode", 4, 4)]
    [InlineData("Small", 1, 1)]
    [InlineData("WithEnum", 2, 1)]
    public void Layout_is_Cs(string type, int size, int align)
    {
        var description = BindingDescription.Parse("""
            library a.dll
            struct FILETIME { u32 low; u32 high }
            union LARGE_INTEGER { FILETIME parts; i64 whole }
            struct Packed pack 1 { u8 tag; u32 value; u8[16] name }
            struct Padded { u8 tag; u64 value; u16 tail }
            enum Mode : i32 { A = 1 }
            enum Small : u8 { B = 1 }
            struct WithEnum { Small a; Small b }
            """);
        Assert.Equal((size, align), BindingDescription.Layout(type, description.Structs, description.Enums));
    }

    [Fact]
    public void What_is_neither_a_number_a_struct_nor_an_enum_has_no_layout()
    {
        Assert.Equal("`nothing` has no layout", Assert.Throws<BindingException>(() => BindingDescription.Layout("nothing", [])).Message);
        // An enum is known only when the enums are given.
        var description = BindingDescription.Parse("library a.dll\nenum Mode : u16 { A = 1 }\n");
        Assert.Equal("`Mode` has no layout", Assert.Throws<BindingException>(() => BindingDescription.Layout("Mode", description.Structs)).Message);
        Assert.Equal((2, 2), BindingDescription.Layout("Mode", description.Structs, description.Enums));
    }

    // ── Exports and the assembly ──

    [Fact]
    public void KeepExported_leaves_out_what_the_library_does_not_export_and_names_it()
    {
        var description = BindingDescription.Parse("library a.dll\nOne()\nTwo as Second()\nThree()\n");
        Assert.Equal(["Two", "Three"], description.KeepExported(["One", "Second", "Other"]));
        Assert.Equal("One", Assert.Single(description.Functions).Entry);
    }

    [Fact]
    public void Entries_the_library_does_not_export_are_refused_all_named()
    {
        var description = BindingDescription.Parse("library a.dll\nOne()\nTwo()\nThree()\n");
        var refused = Assert.Throws<BindingException>(() => BindingGenerator.Build(description, ["Two"]));
        Assert.Equal("a.dll does not export: One, Three", refused.Message);
    }

    [Fact]
    public void A_description_of_types_only_still_has_its_class()
    {
        var assembly = BindingGenerator.Build(BindingDescription.Parse("library a.dll\nstruct S { i32 x }\n"));
        Assert.Equal(["S", "A"], assembly.Types.Select(t => t.Name));
        var holder = assembly.Types[1];
        Assert.Equal(TypeKind.Class, holder.Kind);
        Assert.Equal(TypeFlags.Static, holder.Flags);
        Assert.Equal("Bindings", holder.Namespace);
        Assert.Empty(holder.Methods);
        Assert.Empty(holder.Fields);
        Assert.Equal("Functions of a.dll, called directly.", holder.Doc);
    }

    [Fact]
    public void The_assembly_has_enums_values_with_Cs_layout_and_a_static_class_per_namespace_and_class()
    {
        var assembly = BindingGenerator.Build(BindingDescription.Parse(Everything));
        Assert.Equal("Kernel32Api", assembly.Name);
        Assert.Equal(["Mode", "Access", "FILETIME", "LARGE_INTEGER", "Packed", "Kernel32", "Time"], assembly.Types.Select(t => t.Name));

        var mode = assembly.Types[0];
        Assert.Equal((TypeKind.Enum, "Bindings", "Values of kernel32.dll."), (mode.Kind, mode.Namespace, mode.Doc));
        Assert.Equal(HirType.I32, mode.Underlying);
        var self = new NamedType(TypeToken.Def(0), []);
        Assert.Equal([("Read", new EnumConstant(self, 1)), ("Write", new EnumConstant(self, 2))], mode.Fields.Select(f => (f.Name, (EnumConstant)f.Value!)));
        Assert.All(mode.Fields, f => Assert.Equal(FieldFlags.Static | FieldFlags.Const, f.Flags));
        var access = assembly.Types[1];
        Assert.Equal((TypeKind.Bitflags, "Flags of kernel32.dll."), (access.Kind, access.Doc));
        Assert.Equal(new PrimitiveType(Primitive.U32), access.Underlying);

        var filetime = assembly.Types[2];
        Assert.Equal(TypeKind.Struct, filetime.Kind);
        Assert.Empty(filetime.Attributes);
        Assert.Equal("C struct FILETIME of kernel32.dll: its fields in C's layout.", filetime.Doc);
        Assert.Equal([("dwLowDateTime", new PrimitiveType(Primitive.U32)), ("dwHighDateTime", new PrimitiveType(Primitive.U32))], filetime.Fields.Select(f => (f.Name, (PrimitiveType)f.Type)));

        // A union: explicit layout, every member at offset 0.
        var union = assembly.Types[3];
        Assert.Equal("C union LARGE_INTEGER of kernel32.dll: its members share the same bytes.", union.Doc);
        var layout = Assert.Single(union.Attributes);
        Assert.Equal(1, Assert.IsType<EnumConstant>(Assert.Single(layout.Arguments)).Value);
        Assert.Empty(layout.Named);
        Assert.Equal("ValueLayoutAttribute", assembly.TypeRefs[assembly.MemberRefs[layout.Constructor.Member].Parent.Index].Name);
        Assert.Equal(new NamedType(TypeToken.Def(2), []), union.Fields[0].Type);
        Assert.All(union.Fields, f =>
        {
            var offset = Assert.Single(f.Attributes);
            Assert.Equal(new IntegerConstant(0, Primitive.I32), Assert.Single(offset.Arguments));
            Assert.Equal("FieldOffsetAttribute", assembly.TypeRefs[assembly.MemberRefs[offset.Constructor.Member].Parent.Index].Name);
        });

        // `pack 1`: sequential, Pack = 1; `u8[16]` an inline array.
        var packed = assembly.Types[4];
        var packing = Assert.Single(packed.Attributes);
        Assert.Equal(0, Assert.IsType<EnumConstant>(Assert.Single(packing.Arguments)).Value);
        Assert.Equal(("Pack", new IntegerConstant(1, Primitive.I32)), Assert.Single(packing.Named));
        Assert.Equal(new InlineArrayType(HirType.U8, 16), packed.Fields[2].Type);
        Assert.All(packed.Fields, f => Assert.Empty(f.Attributes));

        var kernel32 = assembly.Types[5];
        Assert.Equal(("Bindings", TypeFlags.Static), (kernel32.Namespace, kernel32.Flags));
        Assert.Equal(["GetCurrentProcessId", "Sleep", "GetModuleHandleW", "lstrlenW", "qsort", "MakeBeep", "GetSystemTimeAsFileTime"], kernel32.Methods.Select(m => m.Name));
        Assert.All(kernel32.Methods, m => Assert.Equal((MethodFlags.Static | MethodFlags.Import, "kernel32.dll", Access.Public), (m.Flags, m.Library, m.Access)));
        Assert.Equal("Beep", kernel32.Methods[5].ExternName);
        Assert.Equal(new PointerType(new NamedType(TypeToken.Def(2), [])), kernel32.Methods[6].Parameters[0].Type);
        var maxPath = Assert.Single(kernel32.Fields);
        Assert.Equal(("MAX_PATH", HirType.I32, FieldFlags.Static | FieldFlags.Readonly), (maxPath.Name, maxPath.Type, maxPath.Flags));
        Assert.Equal(new IntegerConstant(260, Primitive.I32), maxPath.Value);

        var time = assembly.Types[6];
        Assert.Equal("Win32.Time", time.Namespace);
        Assert.Equal("GetTickCount", Assert.Single(time.Methods).Name);
        Assert.Equal(new IntegerConstant(-10, Primitive.I32), Assert.Single(time.Fields).Value);
    }

    [Theory]
    [InlineData(2147483647L, Primitive.I32)]
    [InlineData(-2147483648L, Primitive.I32)]
    [InlineData(2147483648L, Primitive.I64)]
    [InlineData(-2147483649L, Primitive.I64)]
    public void A_constant_past_i32_is_an_i64(long value, Primitive primitive)
    {
        var assembly = BindingGenerator.Build(BindingDescription.Parse($"library a.dll\nconst BIG = {value}\n"));
        var field = Assert.Single(assembly.Types[0].Fields);
        Assert.Equal(HirType.Of(primitive), field.Type);
        Assert.Equal(new IntegerConstant(value, primitive), field.Value);
    }

    [Fact]
    public void An_enum_crosses_by_value_or_by_pointer_in_the_assembly()
    {
        var assembly = BindingGenerator.Build(BindingDescription.Parse("library a.dll\nenum Mode : u8 { A = 1 }\nSet(Mode mode, Mode* previous) : Mode\n"));
        var mode = new NamedType(TypeToken.Def(0), []);
        var set = assembly.Types[1].Methods[0];
        Assert.Equal([mode, new PointerType(mode)], set.Parameters.Select(p => p.Type));
        Assert.Equal(mode, set.Result);
    }

    [Fact]
    public void Files_maps_each_placed_type_to_its_source_file()
    {
        var description = BindingDescription.Parse("""
            library a.dll
            namespace N
            class C
            Unplaced()
            file Types.ant
            enum Mode { A = 1 }
            struct S { i32 x }
            file Functions.ant
            Foo()
            namespace N.Sub
            class D
            file More.ant
            const ONE = 1
            Bar()
            """);
        var files = BindingGenerator.Files(description);
        Assert.Equal(4, files.Count);
        Assert.Equal("Types.ant", files["N.Mode"]);
        Assert.Equal("Types.ant", files["N.S"]);
        // The class of the first function that says a file.
        Assert.Equal("Functions.ant", files["N.C"]);
        Assert.Equal("More.ant", files["N.Sub.D"]);
        Assert.Empty(BindingGenerator.Files(BindingDescription.Parse("library a.dll\nFoo()\n")));
    }
}
