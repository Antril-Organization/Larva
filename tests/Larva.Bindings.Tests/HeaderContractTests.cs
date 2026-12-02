namespace Larva.Bindings.Tests;

/// <summary>
/// The C header reader as a contract, in the text it writes: C's own type names, constant expressions as C evaluates
/// them, <c>#pragma pack</c> in each of its forms, decorations dropped, and what it cannot read left out with the
/// reason (a function in <see cref="HeaderReader.Skipped"/>, a struct in <see cref="HeaderReader.Opaque"/>), never an exception.
/// </summary>
public sealed class HeaderContractTests
{
    /// <summary>The description of <paramref name="header"/> without its first line (<c>library lib.dll</c>).</summary>
    private static string Read(string header, out HeaderReader reader, bool longIs64 = false)
    {
        reader = new HeaderReader(longIs64);
        string description = reader.Read(header.ReplaceLineEndings("\n"), "lib.dll");
        Assert.StartsWith("library lib.dll\n", description);
        return description["library lib.dll\n".Length..];
    }

    private static string Read(string header, bool longIs64 = false) => Read(header, out _, longIs64);

    /// <summary>The value the reader gives <c>#define X expression</c>, or null when it makes no constant of it.</summary>
    private static long? Define(string expression, string before = "")
    {
        string description = Read($"{before}\n#define X {expression}\n");
        string? line = description.Split('\n').FirstOrDefault(l => l.StartsWith("const X = "));
        return line is null ? null : long.Parse(line["const X = ".Length..]);
    }

    // ── C's type names ──

    [Theory]
    [InlineData("int8_t", "i8")]
    [InlineData("INT8", "i8")]
    [InlineData("uint8_t", "u8")]
    [InlineData("BYTE", "u8")]
    [InlineData("UINT8", "u8")]
    [InlineData("UCHAR", "u8")]
    [InlineData("unsigned char", "u8")]
    [InlineData("char", "i8")]
    [InlineData("signed char", "i8")]
    [InlineData("short", "i16")]
    [InlineData("short int", "i16")]
    [InlineData("signed short", "i16")]
    [InlineData("int16_t", "i16")]
    [InlineData("SHORT", "i16")]
    [InlineData("INT16", "i16")]
    [InlineData("unsigned short", "u16")]
    [InlineData("uint16_t", "u16")]
    [InlineData("USHORT", "u16")]
    [InlineData("WORD", "u16")]
    [InlineData("UINT16", "u16")]
    [InlineData("WCHAR", "u16")]
    [InlineData("char16_t", "u16")]
    [InlineData("wchar_t", "u16")]
    [InlineData("int", "i32")]
    [InlineData("signed int", "i32")]
    [InlineData("int32_t", "i32")]
    [InlineData("INT", "i32")]
    [InlineData("INT32", "i32")]
    [InlineData("BOOL", "i32")]
    [InlineData("LONG32", "i32")]
    [InlineData("errno_t", "i32")]
    [InlineData("unsigned", "u32")]
    [InlineData("unsigned int", "u32")]
    [InlineData("uint32_t", "u32")]
    [InlineData("UINT", "u32")]
    [InlineData("UINT32", "u32")]
    [InlineData("DWORD", "u32")]
    [InlineData("ULONG32", "u32")]
    [InlineData("long long", "i64")]
    [InlineData("long long int", "i64")]
    [InlineData("signed long long", "i64")]
    [InlineData("int64_t", "i64")]
    [InlineData("__int64", "i64")]
    [InlineData("LONGLONG", "i64")]
    [InlineData("INT64", "i64")]
    [InlineData("ptrdiff_t", "i64")]
    [InlineData("intptr_t", "i64")]
    [InlineData("ssize_t", "i64")]
    [InlineData("LONG_PTR", "i64")]
    [InlineData("INT_PTR", "i64")]
    [InlineData("unsigned long long", "u64")]
    [InlineData("uint64_t", "u64")]
    [InlineData("unsigned __int64", "u64")]
    [InlineData("ULONGLONG", "u64")]
    [InlineData("UINT64", "u64")]
    [InlineData("size_t", "u64")]
    [InlineData("uintptr_t", "u64")]
    [InlineData("rsize_t", "u64")]
    [InlineData("ULONG_PTR", "u64")]
    [InlineData("UINT_PTR", "u64")]
    [InlineData("DWORD64", "u64")]
    [InlineData("DWORD_PTR", "u64")]
    [InlineData("SIZE_T", "u64")]
    [InlineData("float", "f32")]
    [InlineData("FLOAT", "f32")]
    [InlineData("double", "f64")]
    [InlineData("DOUBLE", "f64")]
    [InlineData("bool", "bool")]
    [InlineData("_Bool", "bool")]
    [InlineData("BOOLEAN", "bool")]
    [InlineData("HANDLE", "void*")]
    [InlineData("HMODULE", "void*")]
    [InlineData("HINSTANCE", "void*")]
    [InlineData("HWND", "void*")]
    [InlineData("FARPROC", "void*")]
    [InlineData("LPVOID", "void*")]
    [InlineData("PVOID", "void*")]
    [InlineData("HGLOBAL", "void*")]
    [InlineData("HLOCAL", "void*")]
    [InlineData("HDC", "void*")]
    public void Cs_and_Windows_type_names_are_the_descriptions_types(string c, string type)
    {
        // As a result, as a parameter, behind a pointer and as a field.
        string description = Read($"{c} Get(void);\n{c}* Set({c} value);\nstruct Holder {{ {c} field; }};\n");
        Assert.Equal($"struct Holder {{ {type} field }}\nGet() : {type}\nSet({type} value) : {type}*\n", description);
    }

    [Theory]
    [InlineData("long", false, "i32")]
    [InlineData("long int", false, "i32")]
    [InlineData("signed long", false, "i32")]
    [InlineData("LONG", false, "i32")]
    [InlineData("unsigned long", false, "u32")]
    [InlineData("unsigned long int", false, "u32")]
    [InlineData("ULONG", false, "u32")]
    [InlineData("long", true, "i64")]
    [InlineData("LONG", true, "i64")]
    [InlineData("unsigned long", true, "u64")]
    [InlineData("ULONG", true, "u64")]
    [InlineData("wchar_t", true, "u32")]
    public void Long_is_as_wide_as_the_platform_says(string c, bool longIs64, string type) =>
        Assert.Equal($"Get({type} value) : {type}\n", Read($"{c} Get({c} value);", longIs64));

    [Fact]
    public void Void_is_a_result_and_a_pointee_never_a_value()
    {
        string description = Read("""
            void Nothing(void);
            void* Any(void** out);
            void Wrong(void value);
            struct Empty { void nothing; };
            void Use(struct Empty* e);
            """, out var reader);
        Assert.Equal("Nothing()\nAny(void** out) : void*\nUse(void* e)\n", description);
        Assert.Equal([("Wrong", "parameter `void value`: void")], reader.Skipped);
        Assert.Equal([("Empty", "field `nothing`: void")], reader.Opaque);
    }

    [Fact]
    public void Windows_string_pointers_are_strings_when_const_and_buffers_when_not()
    {
        string description = Read("""
            void Strings(LPCSTR a, PCSTR b, LPCWSTR c, PCWSTR d);
            void Buffers(LPSTR a, PSTR b, LPWSTR c, PWSTR d);
            LPCSTR Name(void);
            LPWSTR Wide(LPCSTR* names);
            """);
        Assert.Equal("""
            Strings(str? a, str? b, String<u16>? c, String<u16>? d)
            Buffers(u8* a, u8* b, u16* c, u16* d)
            Name() : i8*
            Wide(i8** names) : u16*

            """.ReplaceLineEndings("\n"), description);
    }

    // ── What a binding cannot carry ──

    [Fact]
    public void A_function_over_a_type_the_bindings_cannot_carry_is_skipped_with_the_reason()
    {
        string description = Read("""
            struct Known { int a; };
            struct Opaque;
            Mystery Result(void);
            void Parameter(int a, Mystery m);
            void ByValue(struct Known k);
            struct Known GivesValue(void);
            void OpaqueByValue(struct Opaque o);
            void NoType(const);
            void Callback(void (*cb)(struct Opaque o));
            void Maker(struct Opaque (*make)(void));
            void Kept(struct Known* k, struct Opaque* o, void (*cb)(struct Known* k, const char* text));
            """, out var reader);
        Assert.Equal("struct Known { i32 a }\nKept(Known* k, void* o, func*<Known*, i8*> : void cb)\n", description);
        Assert.Equal(
        [
            ("Result", "result `Mystery`: unknown type `Mystery`"),
            ("Parameter", "parameter `Mystery m`: unknown type `Mystery`"),
            ("ByValue", "parameter `struct Known k`: a struct by value (`struct Known`)"),
            ("GivesValue", "result `struct Known`: a struct by value (`struct Known`)"),
            ("OpaqueByValue", "parameter `struct Opaque o`: a struct by value (`struct Opaque`)"),
            ("NoType", "parameter `const`: no type"),
            ("Callback", "parameter `void (*cb)(struct Opaque o)`: a function pointer over types the bindings cannot carry"),
            ("Maker", "parameter `struct Opaque (*make)(void)`: a function pointer over types the bindings cannot carry"),
        ], reader.Skipped);
        Assert.Empty(reader.Unparsed);
    }

    [Fact]
    public void A_function_pointer_with_a_calling_convention_the_reader_does_not_rewrite_is_still_a_function_pointer()
    {
        // `(NTAPI *cb)` stays as written (`(__cdecl *cb)` and its kind become `(*cb)` before the reader looks).
        string description = Read("""
            struct Opaque;
            void SetNt(void (NTAPI *cb)(int code));
            void SetCdecl(int (__cdecl *cb)(void* context));
            void SetBad(void (NTAPI *cb)(struct Opaque o));
            """, out var reader);
        Assert.StartsWith("SetNt(func*<i32> : void ", description);
        Assert.Contains("SetCdecl(func*<void*> : i32 cb)\n", description);
        var skipped = Assert.Single(reader.Skipped);
        Assert.Equal("SetBad", skipped.Name);
        Assert.EndsWith(": a function pointer over types the bindings cannot carry", skipped.Why);
    }

    [Fact]
    public void A_struct_with_a_field_declared_twice_is_opaque()
    {
        string description = Read("struct Twice { int a; float a; };\nvoid Use(struct Twice* t);\n", out var reader);
        Assert.Equal("Use(void* t)\n", description);
        Assert.Equal([("Twice", "field `a` is declared twice")], reader.Opaque);
    }

    [Fact]
    public void Nested_aggregates_are_definitions_of_their_own_named_after_the_outer_one()
    {
        string description = Read("typedef struct { int a; struct { int b; }; union { int c; float d; } u, *pu; } Outer;\nvoid Use(Outer* o);\n", out var reader);
        Assert.Equal("""
            struct Outer_anon0 { i32 b }
            union Outer_u { i32 c; f32 d }
            struct Outer { i32 a; Outer_anon0 anon0; Outer_u u; Outer_u* pu }
            Use(Outer* o)

            """.ReplaceLineEndings("\n"), description);
        Assert.Empty(reader.Opaque);
    }

    // ── Declarations that declare nothing ──

    [Fact]
    public void Declarations_that_name_nothing_are_passed_over()
    {
        string description = Read("""
            struct { int x; };
            typedef struct { int x; };
            typedef int;
            enum Tag;
            (void);
            ;
            int After(int x);
            """, out var reader);
        Assert.Equal("After(i32 x) : i32\n", description);
        Assert.Empty(reader.Unparsed);
        Assert.Empty(reader.Skipped);
        Assert.Empty(reader.Enums);
    }

    [Fact]
    public void A_prototype_declared_twice_keeps_its_first_declaration()
    {
        Assert.Equal("Same(i32 x) : i32\n", Read("int Same(int x);\nlong long Same(double x, double y);\n"));
    }

    [Fact]
    public void A_prototype_whose_parenthesis_is_not_closed_is_left_out()
    {
        Assert.Equal("Before()\nAfter()\n", Read("void Before(void);\nint Broken(int x;\nvoid After(void);\n"));
    }

    [Fact]
    public void A_definition_and_a_prototype_after_an_unclosed_parenthesis_are_both_read()
    {
        Assert.Equal("Inline(i32 a) : i32\nAfter()\n", Read("int Broken(int x;\nint Inline(int a) { return a; }\nvoid After(void);\n"));
    }

    // ── Decorations ──

    [Fact]
    public void Pragmas_written_as_keywords_are_dropped_wherever_they_stand()
    {
        string description = Read("""
            __pragma(warning(push)) int Quiet(int x);
            int __pragma (warning(disable: 4996)) Middle(int x);
            int Tail(int x) __pragma(warning(pop));
            int my__pragma(int x);
            """);
        Assert.Equal("Quiet(i32 x) : i32\nMiddle(i32 x) : i32\nTail(i32 x) : i32\nmy__pragma(i32 x) : i32\n", description);
    }

    [Fact]
    public void An_attribute_whose_parentheses_are_not_closed_leaves_the_prototype_before_it()
    {
        Assert.Equal("Odd(i32 x) : i32\n", Read("int Odd(int x) __attribute__((noreturn;\n"));
    }

    [Fact]
    public void Storage_words_and_calling_conventions_are_not_part_of_a_type()
    {
        string description = Read("""
            extern int A(int x);
            static inline int B(int x);
            __inline int C(int x);
            __forceinline int D(int x);
            _Noreturn void E(void);
            int F(int* restrict p, int* __restrict q);
            int __cdecl G(int x);
            int __stdcall H(const volatile int x);
            int WINAPI I(int x);
            """);
        Assert.Equal("A(i32 x) : i32\nB(i32 x) : i32\nC(i32 x) : i32\nD(i32 x) : i32\nE()\nF(i32* p, i32* q) : i32\nG(i32 x) : i32\nH(i32 x) : i32\nI(i32 x) : i32\n", description);
    }

    // ── Lines ──

    [Fact]
    public void A_backslash_at_the_end_of_a_line_continues_it()
    {
        string description = Read("#define SPLIT \\\n  7\nint Add(int a, \\\n        int b);\n");
        Assert.Equal("const SPLIT = 7\nAdd(i32 a, i32 b) : i32\n", description);
    }

    [Fact]
    public void A_backslash_before_a_carriage_return_continues_the_line_too()
    {
        // A header with Windows line endings, read as it is (without clang).
        var reader = new HeaderReader(longIs64: false);
        string description = reader.Read("#define SPLIT \\\r\n  7\r\nint Add(int a, int b);\r\n", "lib.dll");
        Assert.Equal("library lib.dll\nconst SPLIT = 7\nAdd(i32 a, i32 b) : i32\n", description);
    }

    [Fact]
    public void A_header_with_Windows_line_endings_reads_as_one_with_Unix_ones()
    {
        var reader = new HeaderReader(longIs64: false);
        string description = reader.Read("#define ONE 1\r\n// a comment\r\nstruct S { int a; };\r\nint Get(struct S* s);\r\n", "lib.dll");
        Assert.Equal("library lib.dll\nconst ONE = 1\nstruct S { i32 a }\nGet(S* s) : i32\n", description);
    }

    [Fact]
    public void A_line_marker_with_a_number_past_an_int_does_not_stop_the_reader()
    {
        var reader = new HeaderReader(longIs64: false);
        Assert.Null(Record.Exception(() => reader.Read("# 99999999999 \"a.h\"\nint Get(void);\n", "lib.dll")));
    }

    [Fact]
    public void A_pragma_pack_that_is_not_closed_does_not_stop_the_reader()
    {
        var reader = new HeaderReader(longIs64: false);
        string? description = null;
        Assert.Null(Record.Exception(() => description = reader.Read("#pragma pack(1\nint Get(void);\n", "lib.dll")));
        Assert.Equal("library lib.dll\nGet() : i32\n", description);
    }

    [Fact]
    public void ReadFile_without_the_preprocessor_reads_the_text_as_it_is_and_counts_the_headers_folder_as_the_users()
    {
        string folder = TestEnvironment.TempFolder("header-contract");
        try
        {
            string path = Path.Combine(folder, "plain.h");
            File.WriteAllText(path, "#define ONE 1\n#ifdef NEVER\nint Guarded(void);\n#endif\nint Plain(void);\n");
            var reader = new HeaderReader(longIs64: false);
            string description = reader.ReadFile(path, "plain.dll", "Plain", preprocess: false, includeDirectories: ["C:/other/include"]);
            // No conditional compilation is evaluated: the guarded prototype is read too.
            Assert.Equal("library plain.dll\nclass Plain\nconst ONE = 1\nGuarded() : i32\nPlain() : i32\n", description);
            Assert.Equal([folder, "C:/other/include"], reader.DefineRoots);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ── #pragma pack ──

    [Fact]
    public void Pragma_pack_in_each_of_its_forms()
    {
        string description = Read("""
            #pragma pack(push, 1)
            struct A { char c; int i; };
            #pragma pack(2)
            struct B { char c; int i; };
            #pragma pack()
            struct C { char c; int i; };
            #pragma pack(pop)
            struct D { char c; int i; };
            #pragma pack(push)
            #pragma pack(4)
            struct E { char c; long long i; };
            #pragma pack(pop)
            #pragma pack(pop)
            struct F { char c; int i; };
            #  pragma   pack ( push , 2 )
            struct G { char c; int i; };
            #pragma pack(8)
            struct H { char c; long long i; };
            #pragma pack(16)
            struct I { char c; long long i; };
            #pragma pack(show)
            struct J { char c; int i; };
            """);
        Assert.Equal("""
            struct A pack 1 { i8 c; i32 i }
            struct B pack 2 { i8 c; i32 i }
            struct C { i8 c; i32 i }
            struct D { i8 c; i32 i }
            struct E pack 4 { i8 c; i64 i }
            struct F { i8 c; i32 i }
            struct G pack 2 { i8 c; i32 i }
            struct H { i8 c; i64 i }
            struct I { i8 c; i64 i }
            struct J { i8 c; i32 i }

            """.ReplaceLineEndings("\n"), description);
    }

    // ── Constant expressions ──

    [Theory]
    [InlineData("42", 42L)]
    [InlineData("-42", -42L)]
    [InlineData("(42)", 42L)]
    [InlineData("((7))", 7L)]
    [InlineData("10UL", 10L)]
    [InlineData("10ull", 10L)]
    [InlineData("0x10u", 16L)]
    [InlineData("0X1f", 31L)]
    [InlineData("-0x10", -16L)]
    [InlineData("0b101", 5L)]
    [InlineData("0B11", 3L)]
    [InlineData("0755", 493L)]
    [InlineData("0", 0L)]
    [InlineData("00", 0L)]
    [InlineData("0x7FFFFFFFFFFFFFFF", long.MaxValue)]
    [InlineData("UINT64_C(0x20)", 32L)]
    [InlineData("SDL_UINT64_C( 5 )", 5L)]
    [InlineData("INT32_C(-3)", -3L)]
    public void Integer_literals(string literal, long value) => Assert.Equal(value, Define(literal));

    [Theory]
    [InlineData("'A'", 65L)]
    [InlineData("'0'", 48L)]
    [InlineData("'\\n'", 10L)]
    [InlineData("'\\t'", 9L)]
    [InlineData("'\\r'", 13L)]
    [InlineData("'\\0'", 0L)]
    [InlineData("'\\\\'", 92L)]
    [InlineData("('a' + 1)", 98L)]
    public void Character_literals(string literal, long value) => Assert.Equal(value, Define(literal));

    [Theory]
    [InlineData("(1 || 0)", 1L)]
    [InlineData("(0 || 0)", 0L)]
    [InlineData("(1 && 0)", 0L)]
    [InlineData("(2 && 3)", 1L)]
    [InlineData("(5 | 2)", 7L)]
    [InlineData("(6 ^ 3)", 5L)]
    [InlineData("(6 & 3)", 2L)]
    [InlineData("(2 == 2)", 1L)]
    [InlineData("(2 == 3)", 0L)]
    [InlineData("(2 != 3)", 1L)]
    [InlineData("(2 != 2)", 0L)]
    [InlineData("(1 <= 1)", 1L)]
    [InlineData("(2 <= 1)", 0L)]
    [InlineData("(1 >= 2)", 0L)]
    [InlineData("(2 >= 2)", 1L)]
    [InlineData("(1 < 2)", 1L)]
    [InlineData("(2 < 2)", 0L)]
    [InlineData("(2 > 1)", 1L)]
    [InlineData("(1 > 1)", 0L)]
    [InlineData("(1 << 4)", 16L)]
    [InlineData("(1 << 63)", long.MinValue)]
    [InlineData("(256 >> 4)", 16L)]
    [InlineData("(-16 >> 2)", -4L)]
    [InlineData("(7 + 2)", 9L)]
    [InlineData("(7 - 9)", -2L)]
    [InlineData("(3 * 4)", 12L)]
    [InlineData("(9 / 2)", 4L)]
    [InlineData("(-9 / 2)", -4L)]
    [InlineData("(9 % 4)", 1L)]
    [InlineData("(-9 % 4)", -1L)]
    public void Binary_operators(string expression, long value) => Assert.Equal(value, Define(expression));

    [Theory]
    [InlineData("(-(3))", -3L)]
    [InlineData("(- -3)", 3L)]
    [InlineData("(+ONE)", 1L)]
    [InlineData("(-ONE)", -1L)]
    [InlineData("(~0)", -1L)]
    [InlineData("(~ONE)", -2L)]
    [InlineData("(!0)", 1L)]
    [InlineData("(!5)", 0L)]
    [InlineData("(!!5)", 1L)]
    [InlineData("(ONE ? 2 : 3)", 2L)]
    [InlineData("(0 ? 2 : 3)", 3L)]
    [InlineData("(0 ? 1 : 0 ? 2 : 3)", 3L)]
    [InlineData("(ONE ? ONE ? 4 : 5 : 6)", 4L)]
    [InlineData("((unsigned long)4)", 4L)]
    [InlineData("((DWORD)8)", 8L)]
    [InlineData("((int32_t)-ONE)", -1L)]
    [InlineData("(ONE)", 1L)]
    [InlineData("(ONE + TWO * 3)", 7L)]
    [InlineData("ONE|TWO", 3L)]
    [InlineData("(1 | UINT64_C(2))", 3L)]
    public void Unary_operators_conditionals_casts_and_names(string expression, long value) =>
        Assert.Equal(value, Define(expression, "#define ONE 1\n#define TWO 2"));

    [Theory]
    [InlineData("(1 + 2 * 3)", 7L)]
    [InlineData("((1 + 2) * 3)", 9L)]
    [InlineData("(10 - 2 - 3)", 5L)]
    [InlineData("(100 / 10 / 5)", 2L)]
    [InlineData("(1 << 2 + 1)", 8L)]
    [InlineData("(1 + 2 << 1)", 6L)]
    [InlineData("(1 << 3 > 4)", 1L)]
    [InlineData("(2 > 1 == 1)", 1L)]
    [InlineData("(1 | 2 & 3)", 3L)]
    [InlineData("(1 ^ 3 & 2)", 3L)]
    [InlineData("(4 | 1 ^ 1)", 4L)]
    [InlineData("(0 && 1 || 1)", 1L)]
    [InlineData("(1 || 1 && 0)", 1L)]
    [InlineData("(1 | 0 && 0)", 0L)]
    [InlineData("(-2 * 3)", -6L)]
    [InlineData("(~1 + 2)", 0L)]
    [InlineData("(!0 + 1)", 2L)]
    [InlineData("(0 ? 1 : 2 + 3)", 5L)]
    [InlineData("(1 + 1 ? 2 : 3)", 2L)]
    public void Cs_precedence_and_associativity(string expression, long value) => Assert.Equal(value, Define(expression));

    [Theory]
    [InlineData("(1 / 0)")]
    [InlineData("(1 % 0)")]
    [InlineData("(1 << 64)")]
    [InlineData("(1 << -1)")]
    [InlineData("(1 >> 64)")]
    [InlineData("(1 ? 2)")]
    [InlineData("(1")]
    [InlineData("(1 +)")]
    [InlineData("(1 2)")]
    [InlineData("1.5")]
    [InlineData("1e3")]
    [InlineData("0xZZ")]
    [InlineData("0x")]
    [InlineData("0b102")]
    [InlineData("0b")]
    [InlineData("089")]
    [InlineData("''")]
    [InlineData("'ab'")]
    [InlineData("'a")]
    [InlineData("\"text\"")]
    [InlineData("sizeof(int)")]
    [InlineData("(sizeof(int) * 2)")]
    [InlineData("UNKNOWN")]
    [InlineData("(UNKNOWN + 1)")]
    [InlineData("(int)")]
    [InlineData("UINT64_C(1")]
    [InlineData("(1 | UINT64_C(2)")]
    [InlineData("99999999999999999999")]
    public void What_is_not_an_integer_constant_expression_makes_no_constant(string expression) => Assert.Null(Define(expression));

    [Fact]
    public void Only_object_like_defines_with_a_value_are_constants_and_the_first_definition_stays()
    {
        string description = Read("""
            #define EMPTY
            #define CALL(x) 1
            #  define SPACED 4
            #	define	TABBED	5
            #define FIRST 1
            #define FIRST 2
            #undef FIRST
            #include <stdint.h>
            #define 9LIVES 9
            #define AFTER (FIRST + SPACED)
            """);
        Assert.Equal("const SPACED = 4\nconst TABBED = 5\nconst FIRST = 1\nconst AFTER = 5\n", description);
    }

    [Fact]
    public void An_enum_members_value_is_a_constant_expression_over_the_members_before_it()
    {
        string description = Read("""
            #define BASE 0x10
            enum Mixed { A = BASE, B, C = A | 1, D = (B << 2) + 'a' - 'a', E = sizeof(int), F, G = 3, H };
            """, out var reader);
        Assert.Equal("const BASE = 16\nconst A = 16\nconst B = 17\nconst C = 17\nconst D = 68\nconst G = 3\nconst H = 4\n", description);
        Assert.Equal(
        [
            ("E", "enum member: its value `sizeof(int)` could not be evaluated"),
            ("F", "enum member: numbered after `E`, whose value could not be evaluated"),
        ], reader.Skipped);
        var mixed = Assert.Single(reader.Enums);
        Assert.Equal(["Mixed"], mixed.Names);
        Assert.Equal([("A", 16L), ("B", 17L), ("C", 17L), ("D", 68L), ("G", 3L), ("H", 4L)], mixed.Members);
    }

    [Fact]
    public void TypeOf_gives_what_a_typedef_stands_for()
    {
        Read("""
            typedef unsigned int Flags;
            typedef Flags MoreFlags;
            typedef const char* Text;
            typedef struct { int a; } Body;
            typedef struct Hidden* Handle;
            typedef int (*Compare)(const void*, const void*);
            typedef enum { ONE } Number;
            """, out var reader);
        Assert.Equal("u32", reader.TypeOf("Flags"));
        Assert.Equal("u32", reader.TypeOf("MoreFlags"));
        Assert.Equal("i8*", reader.TypeOf("Text"));
        Assert.Equal("void*", reader.TypeOf("Handle"));
        Assert.Equal("func*<void*, void*> : i32", reader.TypeOf("Compare"));
        Assert.Equal("i32", reader.TypeOf("Number"));
        Assert.Equal("f64", reader.TypeOf("double"));
        // A struct is a type only behind a pointer.
        Assert.Null(reader.TypeOf("Body"));
        Assert.Equal("Body*", reader.TypeOf("Body*"));
        Assert.Null(reader.TypeOf("Unknown"));
    }
}
