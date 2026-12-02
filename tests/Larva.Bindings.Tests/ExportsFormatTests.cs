using System.Buffers.Binary;

namespace Larva.Bindings.Tests;

/// <summary>
/// <see cref="Exports"/> by file and by format: a file is read as what its first bytes say it is; PE32 and PE32+ images,
/// images that export nothing, and the ELF files the reader does not read (32-bit, big-endian), each refused with its
/// exact message. Then <see cref="HeaderModel"/>: headers and a library's exports read together.
/// </summary>
public sealed class ExportsFormatTests
{
    private static void U16(byte[] b, int at, int value) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(at), (ushort)value);

    private static void U32(byte[] b, int at, long value) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(at), (uint)value);

    private static void U64(byte[] b, int at, long value) => BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(at), (ulong)value);

    private static string Refusal(Func<IReadOnlyList<string>> read) => Assert.Throws<BindingException>(() => read()).Message;

    /// <summary>
    /// A PE image with one section (RVA 0x1000, at file offset 0x200) whose export directory names
    /// <paramref name="names"/>: PE32+ (<paramref name="plus"/>) or PE32.
    /// </summary>
    private static byte[] Pe(bool plus = true, params string[] names)
    {
        if (names.Length == 0)
            names = ["Alpha", "Beta"];
        var image = new byte[0x400];
        image[0] = (byte)'M';
        image[1] = (byte)'Z';
        U32(image, 0x3C, 0x80);
        int pe = 0x80;
        image[pe] = (byte)'P';
        image[pe + 1] = (byte)'E';
        U16(image, pe + 6, 1); // one section
        int fixedPart = plus ? 112 : 96;
        U16(image, pe + 20, fixedPart + 16 * 8); // optional header size: the fixed part + 16 directories
        int optional = pe + 24;
        U16(image, optional, plus ? 0x20B : 0x10B);
        U32(image, optional + fixedPart, 0x1000); // export directory RVA
        U32(image, optional + fixedPart + 4, 0x60);
        int section = optional + fixedPart + 16 * 8;
        U32(image, section + 8, 0x200); // virtual size
        U32(image, section + 12, 0x1000); // virtual address
        U32(image, section + 16, 0x200); // raw size
        U32(image, section + 20, 0x200); // raw offset
        int export = 0x200;
        U32(image, export + 24, names.Length); // name count
        U32(image, export + 32, 0x1000 + 0x30); // name table RVA
        int text = 0x80;
        for (int n = 0; n < names.Length; n++)
        {
            U32(image, export + 0x30 + 4 * n, 0x1000 + text);
            System.Text.Encoding.ASCII.GetBytes(names[n]).CopyTo(image.AsSpan(export + text));
            text += names[n].Length + 1;
        }
        return image;
    }

    private static int SectionHeader(bool plus = true) => 0x80 + 24 + (plus ? 112 : 96) + 16 * 8;

    /// <summary>
    /// An ELF64 image with three sections (null, <c>.dynsym</c>, <c>.dynstr</c>) and a symbol for each of
    /// <paramref name="symbols"/> after the null one: its name, its <c>st_info</c> (binding and type) and the section it is defined in.
    /// </summary>
    private static byte[] Elf(params (string Name, int Info, int Section)[] symbols)
    {
        if (symbols.Length == 0)
            symbols = [("gamma", 1 << 4 | 2, 1)];
        var image = new byte[0x400];
        image[0] = 0x7F;
        image[1] = (byte)'E';
        image[2] = (byte)'L';
        image[3] = (byte)'F';
        image[4] = 2; // 64-bit
        image[5] = 1; // little-endian
        int sections = 0x40;
        U64(image, 0x28, sections);
        U16(image, 0x3A, 0x40);
        U16(image, 0x3C, 3);
        int dynsym = sections + 0x40, dynstr = sections + 0x80;
        U32(image, dynsym + 4, 11); // SHT_DYNSYM
        U64(image, dynsym + 0x18, 0x100); // offset
        U64(image, dynsym + 0x20, 24 * (symbols.Length + 1)); // size: the null symbol and the others
        U32(image, dynsym + 0x28, 2); // link: .dynstr
        U64(image, dynsym + 0x38, 24); // entry size
        U32(image, dynstr + 4, 3); // SHT_STRTAB
        U64(image, dynstr + 0x18, 0x300);
        U64(image, dynstr + 0x20, 0x100);
        int name = 1;
        for (int s = 0; s < symbols.Length; s++)
        {
            int symbol = 0x100 + 24 * (s + 1);
            U32(image, symbol, name);
            image[symbol + 4] = (byte)symbols[s].Info;
            U16(image, symbol + 6, symbols[s].Section);
            System.Text.Encoding.ASCII.GetBytes(symbols[s].Name).CopyTo(image.AsSpan(0x300 + name));
            name += symbols[s].Name.Length + 1;
        }
        return image;
    }

    // ── By file ──

    [Fact]
    public void A_file_is_read_as_what_its_first_bytes_say()
    {
        string folder = TestEnvironment.TempFolder("exports");
        try
        {
            string dll = Path.Combine(folder, "crafted.dll"), so = Path.Combine(folder, "libcrafted.so");
            File.WriteAllBytes(dll, Pe());
            File.WriteAllBytes(so, Elf());
            Assert.Equal(["Alpha", "Beta"], Exports.Read(dll));
            Assert.Equal(["gamma"], Exports.Read(so));
            // The name does not matter: an ELF image called .dll is read as ELF.
            string misnamed = Path.Combine(folder, "really-elf.dll");
            File.WriteAllBytes(misnamed, Elf());
            Assert.Equal(["gamma"], Exports.Read(misnamed));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { (byte)'M' })]
    [InlineData(new byte[] { 0x7F, (byte)'E', (byte)'L' })]
    [InlineData(new byte[] { (byte)'h', (byte)'e', (byte)'l', (byte)'l', (byte)'o', (byte)'\n' })]
    public void A_file_that_is_neither_is_refused_by_its_path(byte[] bytes)
    {
        string folder = TestEnvironment.TempFolder("exports");
        try
        {
            string path = Path.Combine(folder, "notes.txt");
            File.WriteAllBytes(path, bytes);
            Assert.Equal($"{path} is neither a PE (.dll) nor an ELF (.so) file", Assert.Throws<BindingException>(() => Exports.Read(path)).Message);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Files_cut_after_their_magic_are_refused_as_their_format()
    {
        string folder = TestEnvironment.TempFolder("exports");
        try
        {
            string dll = Path.Combine(folder, "cut.dll"), so = Path.Combine(folder, "cut.so");
            File.WriteAllBytes(dll, "MZ"u8.ToArray());
            File.WriteAllBytes(so, [0x7F, (byte)'E', (byte)'L', (byte)'F']);
            Assert.Equal("not a valid PE file: the PE header offset is at byte 60, past the end of the 2-byte file", Refusal(() => Exports.Read(dll)));
            Assert.Equal("not a valid ELF file: the ELF class is at byte 4, past the end of the 4-byte file", Refusal(() => Exports.Read(so)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ── PE ──

    [Fact]
    public void PE32_and_PE32_plus_keep_their_export_directory_at_different_offsets()
    {
        Assert.Equal(["One", "Two", "Three"], Exports.ReadPe(Pe(plus: true, "One", "Two", "Three")));
        Assert.Equal(["One", "Two", "Three"], Exports.ReadPe(Pe(plus: false, "One", "Two", "Three")));
    }

    [Fact]
    public void An_image_without_an_export_directory_exports_nothing()
    {
        var noRva = Pe();
        U32(noRva, 0x80 + 24 + 112, 0);
        Assert.Empty(Exports.ReadPe(noRva));
        var noSize = Pe();
        U32(noSize, 0x80 + 24 + 112 + 4, 0);
        Assert.Empty(Exports.ReadPe(noSize));
        // Nothing else is looked at: not even a section table that would be refused.
        var noSections = Pe();
        U32(noSections, 0x80 + 24 + 112, 0);
        U32(noSections, SectionHeader() + 20, 0x7FFF_0000);
        Assert.Empty(Exports.ReadPe(noSections));
    }

    [Fact]
    public void An_export_directory_with_no_names_exports_nothing()
    {
        var image = Pe();
        U32(image, 0x200 + 24, 0);
        Assert.Empty(Exports.ReadPe(image));
    }

    [Fact]
    public void Damaged_pe_images_are_refused_naming_what_is_wrong()
    {
        var sectionPastEnd = Pe();
        U32(sectionPastEnd, SectionHeader() + 16, 0x300); // raw size: 0x200 + 0x300 > 0x400
        Assert.Equal("not a valid PE file: section 0 runs past the end of the file", Refusal(() => Exports.ReadPe(sectionPastEnd)));

        var magic = Pe();
        U16(magic, 0x80 + 24, 0x123);
        Assert.Equal("not a valid PE file: unknown optional header magic 123", Refusal(() => Exports.ReadPe(magic)));

        var signature = Pe();
        signature[0x82] = 1;
        Assert.Equal("not a valid PE file: no PE signature", Refusal(() => Exports.ReadPe(signature)));

        var shortOptional = Pe(plus: false);
        U16(shortOptional, 0x80 + 20, 96 + 7);
        Assert.Equal("not a valid PE file: the optional header holds no export directory entry", Refusal(() => Exports.ReadPe(shortOptional)));

        var lostDirectory = Pe();
        U32(lostDirectory, 0x80 + 24 + 112, 0x5000);
        Assert.Equal("not a valid PE file: the export directory: RVA 5000 is in no section", Refusal(() => Exports.ReadPe(lostDirectory)));

        var lostTable = Pe();
        U32(lostTable, 0x200 + 32, 0x9000);
        Assert.Equal("not a valid PE file: the export name table: RVA 9000 is in no section", Refusal(() => Exports.ReadPe(lostTable)));

        var lostName = Pe();
        U32(lostName, 0x200 + 0x34, 0x2000);
        Assert.Equal("not a valid PE file: export name 1: RVA 2000 is in no section", Refusal(() => Exports.ReadPe(lostName)));

        var manyNames = Pe();
        U32(manyNames, 0x200 + 24, (1 << 20) + 1);
        Assert.Equal("not a valid PE file: the export directory claims 1048577 names", Refusal(() => Exports.ReadPe(manyNames)));

        Assert.Equal("not a valid PE file: the PE header offset is at byte 60, past the end of the 0-byte file", Refusal(() => Exports.ReadPe([])));
    }

    [Fact]
    public void A_name_cut_short_by_the_files_end_is_the_bytes_that_are_there()
    {
        var image = Pe(plus: true, "Alpha", "Omega");
        // The last name runs to the last byte of the file, with no terminator.
        U32(image, 0x200 + 0x34, 0x1000 + 0x1FB);
        "Omega"u8.CopyTo(image.AsSpan(0x3FB));
        Assert.Equal(["Alpha", "Omega"], Exports.ReadPe(image));
    }

    // ── ELF ──

    [Fact]
    public void Only_defined_global_or_weak_functions_are_exports()
    {
        const int Func = 2, Object = 1, Local = 0, Global = 1 << 4, Weak = 2 << 4;
        var names = Exports.ReadElf(Elf(
            ("global_function", Global | Func, 1),
            ("weak_function", Weak | Func, 1),
            ("local_function", Local | Func, 1),
            ("undefined_function", Global | Func, 0),
            ("global_variable", Global | Object, 1),
            ("last", Global | Func, 7)));
        Assert.Equal(["global_function", "weak_function", "last"], names);
    }

    [Fact]
    public void A_file_without_a_dynsym_or_without_sections_exports_nothing()
    {
        var noDynsym = Elf();
        U32(noDynsym, 0x40 + 0x40 + 4, 2); // SHT_SYMTAB: not the dynamic one
        Assert.Empty(Exports.ReadElf(noDynsym));
        var noSections = Elf();
        U16(noSections, 0x3C, 0);
        Assert.Empty(Exports.ReadElf(noSections));
    }

    [Fact]
    public void Elf_files_of_another_class_or_byte_order_are_refused()
    {
        var elf32 = Elf();
        elf32[4] = 1;
        Assert.Equal("not a valid ELF file: only 64-bit ELF files are read", Refusal(() => Exports.ReadElf(elf32)));
        var bigEndian = Elf();
        bigEndian[5] = 2;
        Assert.Equal("not a valid ELF file: only little-endian ELF files are read", Refusal(() => Exports.ReadElf(bigEndian)));
    }

    [Fact]
    public void Damaged_elf_images_are_refused_naming_what_is_wrong()
    {
        var smallHeaders = Elf();
        U16(smallHeaders, 0x3A, 0x20);
        Assert.Equal("not a valid ELF file: section headers of 32 bytes (64 expected)", Refusal(() => Exports.ReadElf(smallHeaders)));

        var tablePastEnd = Elf();
        U64(tablePastEnd, 0x28, 0x380); // three 64-byte headers from 0x380 end past 0x400
        Assert.Equal("not a valid ELF file: the section header table runs past the end of the file", Refusal(() => Exports.ReadElf(tablePastEnd)));

        var negativeTable = Elf();
        U64(negativeTable, 0x28, -1);
        Assert.Equal("not a valid ELF file: the section header table runs past the end of the file", Refusal(() => Exports.ReadElf(negativeTable)));

        var smallEntries = Elf();
        U64(smallEntries, 0x40 + 0x40 + 0x38, 23);
        Assert.Equal("not a valid ELF file: .dynsym has entries of 23 bytes (24 expected)", Refusal(() => Exports.ReadElf(smallEntries)));

        var symbolsPastEnd = Elf();
        U64(symbolsPastEnd, 0x40 + 0x40 + 0x20, 0x301);
        Assert.Equal("not a valid ELF file: .dynsym runs past the end of the file", Refusal(() => Exports.ReadElf(symbolsPastEnd)));

        var badLink = Elf();
        U32(badLink, 0x40 + 0x40 + 0x28, 3);
        Assert.Equal("not a valid ELF file: .dynsym links to section 3 of 3", Refusal(() => Exports.ReadElf(badLink)));

        var stringsPastEnd = Elf();
        U64(stringsPastEnd, 0x40 + 0x80 + 0x20, 0x101);
        Assert.Equal("not a valid ELF file: .dynstr runs past the end of the file", Refusal(() => Exports.ReadElf(stringsPastEnd)));

        var negativeStrings = Elf();
        U64(negativeStrings, 0x40 + 0x80 + 0x18, -16);
        Assert.Equal("not a valid ELF file: .dynstr runs past the end of the file", Refusal(() => Exports.ReadElf(negativeStrings)));

        var lostName = Elf();
        U32(lostName, 0x100 + 24, 0x100);
        Assert.Equal("not a valid ELF file: a symbol's name is at 256, past .dynstr's 256 bytes", Refusal(() => Exports.ReadElf(lostName)));
    }

    [Fact]
    public void A_dynsym_that_claims_more_than_a_million_symbols_is_refused()
    {
        // The claim must fit in the file to get this far: 2^20 + 1 entries of 24 bytes.
        const int Count = (1 << 20) + 1;
        var image = new byte[0x400 + 24 * Count];
        Elf().CopyTo(image, 0);
        U64(image, 0x40 + 0x40 + 0x18, 0x400);
        U64(image, 0x40 + 0x40 + 0x20, 24L * Count);
        Assert.Equal("not a valid ELF file: .dynsym claims 1048577 symbols", Refusal(() => Exports.ReadElf(image)));
        // One fewer is read (every entry a null symbol: no names).
        U64(image, 0x40 + 0x40 + 0x20, 24L * (Count - 1));
        Assert.Empty(Exports.ReadElf(image));
    }

    // ── Headers and exports together ──

    private static HeaderModel Model(string folder, string header, string? library = null, bool enumsFromC = true, bool autoFlags = true, bool checkExports = false)
    {
        string path = Path.Combine(folder, "api.h");
        File.WriteAllText(path, header);
        return HeaderModel.Read([path], "crafted.dll", library, [], long64: false, enumsFromC, autoFlags, allHeaders: false, checkExports);
    }

    [Fact]
    public void No_header_is_refused()
    {
        var refused = Assert.Throws<BindingException>(() => HeaderModel.Read([], "a.dll", null, [], long64: false, enumsFromC: true, autoFlags: true, allHeaders: false, checkExports: false));
        Assert.Equal("no header to read (the profile's `Headers`, or a .h on the command line)", refused.Message);
    }

    [Fact]
    public void Functions_the_library_does_not_export_are_left_out_and_named()
    {
        string folder = TestEnvironment.TempFolder("header-model");
        try
        {
            string library = Path.Combine(folder, "crafted.dll");
            File.WriteAllBytes(library, Pe());
            const string Header = "int Alpha(int x);\nint Gamma(void);\nvoid Beta(void);\nvoid Delta(void);\n";
            var model = Model(folder, Header, library);
            Assert.Equal(["Alpha", "Beta"], model.Description.Functions.Select(f => f.Entry));
            Assert.Equal(["Gamma", "Delta"], model.NotExported);

            // With the check, a function the library lacks is an error naming them all.
            var refused = Assert.Throws<BindingException>(() => Model(folder, Header, library, checkExports: true));
            Assert.Equal("crafted.dll does not export: Gamma, Delta", refused.Message);

            // A library that is not there checks nothing.
            var unchecked_ = Model(folder, Header, Path.Combine(folder, "missing.dll"), checkExports: true);
            Assert.Equal(4, unchecked_.Description.Functions.Count);
            Assert.Empty(unchecked_.NotExported);
            Assert.Equal(4, Model(folder, Header).Description.Functions.Count);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Several_headers_are_read_as_one_through_the_preprocessor()
    {
        Assert.SkipWhen(HeaderReader.FindClang() is null, "no clang: several headers are read through an umbrella that includes each");
        string folder = TestEnvironment.TempFolder("header-model");
        try
        {
            string types = Path.Combine(folder, "types.h"), api = Path.Combine(folder, "api.h");
            File.WriteAllText(types, "#define LIMIT 10\ntypedef struct { int x; int y; } Point;\ntypedef struct { int unused; } Unused;\n");
            File.WriteAllText(api, "#include \"types.h\"\nint Alpha(Point* at);\nvoid Beta(void);\n");
            var model = HeaderModel.Read([types, api], "crafted.dll", null, [], long64: false, enumsFromC: true, autoFlags: true, allHeaders: false, checkExports: false);
            Assert.Equal(["Alpha", "Beta"], model.Description.Functions.Select(f => f.Entry));
            Assert.Equal(["Point", "Unused"], model.Description.Structs.Select(s => s.Name));
            Assert.Equal(["LIMIT"], model.Description.Constants.Select(c => c.Name));
            // Where each declaration comes from, whichever header named it first.
            Assert.EndsWith("/types.h", model.Origin("Point"));
            Assert.EndsWith("/types.h", model.Origin("LIMIT"));
            Assert.EndsWith("/api.h", model.Origin("Alpha"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void More_than_twenty_missing_exports_are_cut_with_an_ellipsis()
    {
        string folder = TestEnvironment.TempFolder("header-model");
        try
        {
            string library = Path.Combine(folder, "crafted.dll");
            File.WriteAllBytes(library, Pe());
            string header = string.Concat(Enumerable.Range(0, 22).Select(i => $"void Missing{i}(void);\n"));
            var refused = Assert.Throws<BindingException>(() => Model(folder, header, library, checkExports: true));
            Assert.Equal("crafted.dll does not export: " + string.Join(", ", Enumerable.Range(0, 20).Select(i => $"Missing{i}")) + ", …", refused.Message);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void C_enums_leave_the_constants_and_take_the_smallest_base_that_holds_them()
    {
        string folder = TestEnvironment.TempFolder("header-model");
        try
        {
            const string Header = """
                #define LIMIT 10
                typedef enum Color { COLOR_RED, COLOR_GREEN = 5, COLOR_BLUE } Color;
                enum Bits { BIT_NONE = 0, BIT_A = 1, BIT_B = 2, BIT_C = 4 };
                typedef enum { WIDE_A = 1, WIDE_B = 0x80000000 } Wide;
                enum Signed { SIGNED_A = -1, SIGNED_B = 0x100000000 };
                enum Huge { HUGE_A = 0x100000000 };
                typedef unsigned int Flags;
                Color Paint(Color color, Flags flags);
                """;
            var model = Model(folder, Header);
            Assert.Equal(["LIMIT"], model.Description.Constants.Select(c => c.Name));
            Assert.Equal(["Color", "Bits", "Wide", "Signed", "Huge"], model.Enums.Select(e => e.Name));
            var color = model.Enums[0];
            Assert.Equal([("COLOR_RED", 0L), ("COLOR_GREEN", 5L), ("COLOR_BLUE", 6L)], color.Members);
            Assert.Equal(("i32", false), (color.Underlying, color.IsFlags));
            // Distinct bits, three or more: a bitflag enum.
            Assert.Equal(("i32", true), (model.Enums[1].Underlying, model.Enums[1].IsFlags));
            Assert.Equal(("u32", false), (model.Enums[2].Underlying, model.Enums[2].IsFlags));
            Assert.Equal("i64", model.Enums[3].Underlying);
            Assert.Equal("u64", model.Enums[4].Underlying);

            // The typedef C wrote each parameter and result with, and what it stands for.
            Assert.Equal("Paint(i32 color, u32 flags) : i32", model.Description.ToText().Split('\n')[^2]);
            Assert.Equal("Color", model.Typedef("Paint#result"));
            Assert.Equal("Color", model.Typedef("Paint#0"));
            Assert.Equal("Flags", model.Typedef("Paint#1"));
            Assert.Null(model.Typedef("Paint#2"));
            Assert.Equal("u32", model.Reader.TypeOf("Flags"));
            Assert.Equal("i32", model.Reader.TypeOf("Color"));
            Assert.Null(model.Reader.TypeOf("Nothing"));
            Assert.Null(model.Origin("Nothing"));

            // Without flags detection, and with the enums left among the constants.
            Assert.All(Model(folder, Header, autoFlags: false).Enums, e => Assert.False(e.IsFlags));
            var plain = Model(folder, Header, enumsFromC: false);
            Assert.Empty(plain.Enums);
            Assert.Contains(plain.Description.Constants, c => c is { Name: "COLOR_BLUE", Value: 6 });
            Assert.Contains(plain.Description.Constants, c => c is { Name: "LIMIT", Value: 10 });
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData(new long[] { 0, 1, -1, int.MaxValue, int.MinValue }, "i32")]
    [InlineData(new long[] { }, "i32")]
    [InlineData(new long[] { 0, 2147483648 }, "u32")]
    [InlineData(new long[] { 1, uint.MaxValue }, "u32")]
    [InlineData(new long[] { -1, 2147483648 }, "i64")]
    [InlineData(new long[] { -2147483649 }, "i64")]
    [InlineData(new long[] { 4294967296 }, "u64")]
    [InlineData(new long[] { 0, long.MaxValue }, "u64")]
    public void An_enums_base_is_the_smallest_of_i32_u32_i64_u64_that_holds_every_value(long[] values, string underlying) =>
        Assert.Equal(underlying, HeaderModel.Underlying(values));

    [Theory]
    [InlineData(new long[] { 1, 2, 4 }, true)]
    [InlineData(new long[] { 0, 1, 2, 4, 0x4000000000000000 }, true)]
    [InlineData(new long[] { 1, 2 }, false)]
    [InlineData(new long[] { 0, 1, 2 }, false)]
    [InlineData(new long[] { 1, 2, 3 }, false)]
    [InlineData(new long[] { 1, 2, 2, 4 }, false)]
    [InlineData(new long[] { 1, 2, 4, -8 }, false)]
    [InlineData(new long[] { }, false)]
    public void Three_or_more_distinct_bits_look_like_flags(long[] values, bool flags) => Assert.Equal(flags, HeaderModel.LooksLikeFlags(values));
}
