using System.Reflection;
using Larva.Hir.Encoding;
using Larva.Hir.Text;

namespace Larva.Hir.Tests;

/// <summary>
/// The <c>.lva</c> format as a contract: an assembly with one of everything reads back the same (every property of the
/// model, the text and the bytes), as a file and as a library DLL; and every malformed, cut or damaged file is refused
/// with the format's own error (<see cref="HirFormatException"/>) and a message that says what is wrong.
/// </summary>
public sealed class LvaContractTests : CheckedTest
{
    private static readonly Lazy<byte[]> Everything = new(() => LvaFormat.Write(HirEverything.Build()));

    // ── Round trips ────────────────────────────────────────

    [Fact]
    public void The_fixture_has_one_of_every_node_kind_enum_value_and_flag()
    {
        var seenTypes = new HashSet<Type>();
        var seenValues = new Dictionary<Type, HashSet<long>>();
        HirGraph.Walk(HirEverything.Build(), o =>
        {
            var type = o.GetType();
            seenTypes.Add(type);
            if (!type.IsEnum)
                return;
            if (!seenValues.TryGetValue(type, out var values))
                seenValues[type] = values = [];
            long value = Convert.ToInt64(o);
            if (type.GetCustomAttribute<FlagsAttribute>() is null)
                values.Add(value);
            else
                for (int bit = 0; bit < 32; bit++)
                    if ((value & (1L << bit)) != 0)
                        values.Add(1L << bit);
        });
        var model = typeof(HirAssembly).Assembly;
        Type[] roots = [typeof(Stmt), typeof(Expr), typeof(Pattern), typeof(HirType), typeof(HirConstant)];
        var missing = model.GetTypes().Where(t => t.IsPublic && !t.IsAbstract && roots.Any(r => t.IsSubclassOf(r)) && !seenTypes.Contains(t)).Select(t => t.Name).ToList();
        Check("every statement, expression, pattern, type and constant of the model is in the fixture", missing.Count == 0, string.Join(", ", missing));
        Type[] enums = [typeof(TypeKind), typeof(TypeFlags), typeof(Access), typeof(ConstraintKinds), typeof(FieldFlags), typeof(MethodKind), typeof(MethodFlags),
            typeof(ParameterFlags), typeof(MemberFlags), typeof(MemberKind), typeof(Fixity), typeof(Associativity), typeof(Primitive), typeof(GenericOwner),
            typeof(UnaryOp), typeof(BinaryOp), typeof(ConversionKind)];
        foreach (var e in enums)
        {
            var wanted = Enum.GetValues(e).Cast<object>().Select(Convert.ToInt64).Where(v => v != 0 || e.GetCustomAttribute<FlagsAttribute>() is null).ToHashSet();
            var have = seenValues.GetValueOrDefault(e) ?? [];
            var absent = wanted.Where(v => !have.Contains(v)).Select(v => Enum.ToObject(e, v).ToString()).ToList();
            Check($"every {e.Name} is in the fixture", absent.Count == 0, string.Join(", ", absent));
        }
    }

    [Fact]
    public void An_assembly_with_one_of_everything_reads_back_the_same()
    {
        var original = HirEverything.Build();
        var bytes = LvaFormat.Write(original);
        var read = LvaFormat.Read(bytes);
        int withBody = original.Types.SelectMany(t => t.Methods).Count(m => m.Body is not null);
        Check("every body waits in the file", read.Types.SelectMany(t => t.Methods).Count(m => m.BodyPending) == withBody, $"{withBody} bodies");
        Check("every property of the model is the same after .lva", HirGraph.Difference(original, read) is null, HirGraph.Difference(original, read));
        Check("no body is left unread once compared", read.Types.SelectMany(t => t.Methods).All(m => !m.BodyPending));
        Check("the text is the same", HirPrinter.Print(original, types: true) == HirPrinter.Print(read, types: true));
        Check("writing what was read gives the same bytes", LvaFormat.Write(read).AsSpan().SequenceEqual(bytes));
        Check("writing twice gives the same bytes", LvaFormat.Write(HirEverything.Build()).AsSpan().SequenceEqual(bytes));
        Check("the language's data comes back, in order", read.LanguageData.Select(d => d.Name).SequenceEqual(["antril.templates", "antril.empty"])
            && read.LanguageData[0].Data.SequenceEqual(new byte[] { 9, 8, 7, 0, 255 }) && read.LanguageData[1].Data.Length == 0);
        Check("resources keep their order, names (twice the same too) and bytes", read.Resources.Select(r => r.Name).SequenceEqual(["data/blob.bin", "empty", "data/blob.bin"])
            && read.Resources[1].Data.Length == 0 && read.Resources[2].Data.SequenceEqual(new byte[] { 7 }));
        Check("a field's type arguments: none written is not an empty list",
            Bodies(read).OfType<FieldExpr>().Any(f => f.TypeArguments is null) && Bodies(read).OfType<FieldExpr>().Any(f => f.TypeArguments is { Length: 0 }));
        Check("a reference keeps the version it was compiled against", read.References.Single(r => r.Name == "Extra.Lib").Version.SequenceEqual([3, 1, 4]));
    }

    /// <summary>Every expression of every body.</summary>
    private static List<Expr> Bodies(HirAssembly assembly)
    {
        var found = new List<Expr>();
        foreach (var method in assembly.Types.SelectMany(t => t.Methods))
            HirGraph.Walk(method.Body, o => { if (o is Expr e) found.Add(e); });
        return found;
    }

    [Fact]
    public void An_empty_assembly_and_an_assembly_without_bodies_read_back_the_same()
    {
        var empty = new HirAssembly();
        var read = LvaFormat.Read(LvaFormat.Write(empty));
        Check("an assembly with nothing reads back", HirGraph.Difference(empty, read) is null, HirGraph.Difference(empty, read));
        Check("its default version is 1.0", read.Version.SequenceEqual([1, 0]) && read.Name == "" && read.EntryPoint is null);
        var noVersion = new HirAssembly { Name = "N", Version = [] };
        noVersion.Add(new TypeDef { Name = "Global" }).ToString();
        noVersion.Types[0].AddMethod(new MethodDef("Abstract", HirType.Void) { Flags = MethodFlags.Abstract });
        read = LvaFormat.Read(LvaFormat.Write(noVersion));
        Check("no version, a type without a namespace, a method without a body", HirGraph.Difference(noVersion, read) is null, HirGraph.Difference(noVersion, read));
        Check("a method without a body has none to wait for", !read.Types[0].Methods[0].BodyPending && read.Types[0].Methods[0].Body is null);
    }

    /// <summary>A location that says no line (or no file) is no location: the format keeps none, declarations and statements alike.</summary>
    [Fact]
    public void A_location_without_a_file_or_a_line_is_written_as_none()
    {
        var a = new HirAssembly { Name = "L" };
        a.Files.Add("a.ant");
        var type = new TypeDef { Name = "T", Location = new SourceLocation(0, 0, 5) };
        a.Add(type);
        type.AddMethod(new MethodDef("M", HirType.Void) { Location = new SourceLocation(-1, 3, 3), Body = new HirBody([], new BlockStmt([new ReturnStmt(null) { At = new SourceLocation(0, 0, 1) }, new ReturnStmt(null) { At = new SourceLocation(0, 2, 1) }])) });
        var read = LvaFormat.Read(LvaFormat.Write(a));
        Check("a type's location without a line reads as none", read.Types[0].Location == SourceLocation.None);
        Check("a method's location without a file reads as none", read.Types[0].Methods[0].Location == SourceLocation.None);
        var body = read.Types[0].Methods[0].Body!.Block.Statements;
        Check("a statement's location without a line reads as none; a known one stays", body[0].At == SourceLocation.None && body[1].At == new SourceLocation(0, 2, 1));
    }

    [Fact]
    public void A_library_dll_holds_the_same_assembly()
    {
        var bytes = Everything.Value;
        var dll = LvaContainer.ToDll(bytes);
        Check("the DLL is a PE image: MZ, PE at 0x80, one section named .lva", dll[0] == 'M' && dll[1] == 'Z' && dll[0x80] == 'P' && dll[0x81] == 'E'
            && System.Text.Encoding.ASCII.GetString(dll, 0x80 + 24 + 240, 4) == ".lva" && dll.Length % 0x200 == 0);
        Check("unwrapping gives the assembly's exact bytes (not the padded section)", LvaContainer.Unwrap(dll).AsSpan().SequenceEqual(bytes));
        Check("a .lva unwraps as itself", ReferenceEquals(LvaContainer.Unwrap(bytes), bytes));
        var read = LvaFormat.Read(dll);
        Check("the reader takes the DLL", HirGraph.Difference(HirEverything.Build(), read) is null, HirGraph.Difference(HirEverything.Build(), read));
        var none = LvaContainer.ToDll([]);
        Check("an empty assembly's DLL unwraps to no bytes, which is not an assembly", LvaContainer.Unwrap(none).Length == 0 && Refusal(none).Contains("not a Larva HIR assembly"), Refusal(none));

        string folder = TestEnvironment.TempFolder("lva-contract");
        try
        {
            string lva = Path.Combine(folder, "everything.lva"), library = Path.Combine(folder, "Everything.DLL"), text = Path.Combine(folder, "notes.txt");
            LvaFormat.Save(HirEverything.Build(), lva);
            LvaFormat.Save(HirEverything.Build(), library);
            File.WriteAllText(text, "not an assembly at all");
            Check("saved as .lva: the bytes themselves", File.ReadAllBytes(lva).AsSpan().SequenceEqual(bytes));
            Check("saved as .dll (whatever the case of the extension): the DLL", File.ReadAllBytes(library).AsSpan().SequenceEqual(dll));
            Check("both load the same", HirGraph.Difference(LvaFormat.Load(lva), LvaFormat.Load(library)) is null);
            Check("both are assemblies; a text file and a missing file are not",
                LvaContainer.IsAssembly(lva) && LvaContainer.IsAssembly(library) && !LvaContainer.IsAssembly(text) && !LvaContainer.IsAssembly(Path.Combine(folder, "missing.lva")));
            // A program's DLL: MZ and PE, sections of other names.
            var other = (byte[])dll.Clone();
            other[0x80 + 24 + 240] = (byte)'x';
            string foreign = Path.Combine(folder, "foreign.dll");
            File.WriteAllBytes(foreign, other);
            Check("a DLL without a .lva section is not an assembly, and reads as not one", !LvaContainer.IsAssembly(foreign) && Refusal(other).Contains("not a Larva HIR assembly"), Refusal(other));
            // MZ without a PE header where it says; a section table that runs past the end.
            var noPe = (byte[])dll.Clone();
            noPe[0x80] = 0;
            var pastEnd = dll[..(0x80 + 24 + 240 + 20)];
            var negative = (byte[])dll.Clone();
            negative[0x3F] = 0x80;
            File.WriteAllBytes(foreign, noPe);
            Check("MZ without PE is not an assembly", !LvaContainer.IsAssembly(foreign) && Refusal(noPe).Contains("not a Larva HIR assembly"));
            File.WriteAllBytes(foreign, pastEnd);
            Check("a section table cut short is not an assembly", !LvaContainer.IsAssembly(foreign) && Refusal(pastEnd).Contains("not a Larva HIR assembly"));
            File.WriteAllBytes(foreign, negative);
            Check("a negative PE offset is not an assembly", !LvaContainer.IsAssembly(foreign) && Refusal(negative).Contains("not a Larva HIR assembly"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void A_library_dll_cut_or_with_a_damaged_header_is_refused_as_the_format_says()
    {
        var dll = LvaContainer.ToDll(Everything.Value);
        int section = 0x80 + 24 + 240;
        var shortSection = dll[..(dll.Length - 0x200)];
        Check("a DLL whose section is cut names it", Refusal(shortSection) == "a Larva library whose .lva section is cut short", Refusal(shortSection));
        var negativeLength = (byte[])dll.Clone();
        negativeLength[section + 11] = 0xFF;
        Check("a negative section length is refused the same way", Refusal(negativeLength) == "a Larva library whose .lva section is cut short", Refusal(negativeLength));
        var negativeOffset = (byte[])dll.Clone();
        negativeOffset[section + 23] = 0xFF;
        Check("a negative section offset is refused the same way", Refusal(negativeOffset) == "a Larva library whose .lva section is cut short", Refusal(negativeOffset));
        // Every cut of the headers and a spread of cuts of the section; every byte of the headers damaged.
        var wrong = new List<string>();
        int refused = 0, accepted = 0;
        int whole = 0x200 + Everything.Value.Length, padded = 0;
        for (int cut = 0; cut < dll.Length; cut += cut < 0x200 ? 1 : 97)
        {
            Try($"cut at {cut}", dll[..cut], wrong, ref accepted, ref refused);
            if (cut >= whole)
                padded++;
        }
        Check("a DLL cut before the end of its assembly never reads; cut in the padding after it, it does", accepted == padded, $"{accepted} read, {padded} cuts in the padding");
        for (int at = 0; at < 0x200; at++)
        {
            foreach (byte value in Damage(dll[at]))
            {
                var damaged = (byte[])dll.Clone();
                damaged[at] = value;
                Try($"byte {at} = {value:x2}", damaged, wrong, ref accepted, ref refused);
            }
        }
        Check("every damaged DLL reads or is a HirFormatException with a message", wrong.Count == 0, $"{wrong.Count} wrong: " + string.Join("; ", wrong.Take(6)));
    }

    /// <summary>
    /// A file that starts as a program does (MZ) and says its PE header is at the very end of what an int holds: the
    /// reader refuses it as a damaged assembly, and asking whether it is an assembly answers no.
    /// </summary>
    [Fact]
    public void A_pe_offset_at_the_end_of_the_integers_is_refused()
    {
        var data = new byte[0x80];
        data[0] = (byte)'M';
        data[1] = (byte)'Z';
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x3C), int.MaxValue - 8);
        string refusal = Refusal(data);
        Check("reading it is the format's error", refusal.Length > 0 && !refusal.StartsWith("!", StringComparison.Ordinal), refusal);
    }

    [Fact]
    public void Asking_whether_a_file_with_a_huge_pe_offset_is_an_assembly_answers_no()
    {
        var data = new byte[0x80];
        data[0] = (byte)'M';
        data[1] = (byte)'Z';
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(0x3C), int.MaxValue - 8);
        string folder = TestEnvironment.TempFolder("lva-contract");
        try
        {
            string path = Path.Combine(folder, "odd.dll");
            File.WriteAllBytes(path, data);
            Check("not an assembly, and no exception", !LvaContainer.IsAssembly(path));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ── Refusals, each with its message ────────────────────

    /// <summary>What reading <paramref name="data"/> (every body too) is refused with; "" when it reads; "!…" for another exception.</summary>
    private static string Refusal(byte[] data)
    {
        try
        {
            ReadAll(data);
            return "";
        }
        catch (HirFormatException e)
        {
            return e.Message;
        }
        catch (Exception e)
        {
            return $"!{e.GetType().Name}: {e.Message}";
        }
    }

    private static HirAssembly ReadAll(byte[] data)
    {
        var a = LvaFormat.Read(data);
        foreach (var t in a.Types)
            foreach (var m in t.Methods)
                _ = m.Body;
        return a;
    }

    private static void Try(string what, byte[] bytes, List<string> wrong, ref int accepted, ref int refused)
    {
        string refusal = Refusal(bytes);
        if (refusal.Length == 0)
            accepted++;
        else if (refusal.StartsWith('!'))
            wrong.Add($"{what}: {refusal[1..].Split('\n')[0]}");
        else if (string.IsNullOrWhiteSpace(refusal))
            wrong.Add($"{what}: HirFormatException without a message");
        else
            refused++;
    }

    private static byte[] Damage(byte original) => [.. new byte[] { 0x00, 0xFF, 0x7F, 0x80, (byte)(original ^ 0x10), (byte)(original ^ 0x01), (byte)(original + 1) }.Where(v => v != original).Distinct()];

    /// <summary>The constant body of the hand-written file: <c>{ return 1; }</c>.</summary>
    private static readonly byte[] ReturnOne = [0, (byte)StmtTag.Block, 1, (byte)StmtTag.Return, 1, (byte)ExprTag.Literal, 0, (byte)ConstantTag.Integer, (byte)Primitive.I32, 0, 2, 0, 0];

    /// <summary>
    /// A <c>.lva</c> written here byte by byte (not by the writer): assembly <c>Tiny</c>, class <c>Tiny.T</c>, one method
    /// <c>M() : i32</c> with <paramref name="body"/>. The strings are Tiny, T, M; the one type is i32.
    /// </summary>
    private static byte[] Tiny(byte[] body, int? bodyLength = null, int bodyStart = 0, byte[]? types = null, int typeCount = 1, int nameString = 0, int version = LvaFormat.Version, int minor = LvaFormat.Minor, int needs = 0,
        Action<ByteSink>? sections = null)
    {
        var meta = new ByteSink();
        meta.UInt(nameString);          // name
        meta.UInt(0);                   // version: no numbers
        for (int i = 0; i < 6; i++)
            meta.UInt(0);               // references, type references, member references, files, attributes, resources
        meta.Bool(false);               // no entry point
        meta.UInt(1);                   // one type
        meta.UInt(0); meta.UInt(1);     // namespace Tiny, name T
        meta.Byte(0); meta.UInt(0); meta.Byte(0); meta.Int(-1); // class, no flags, public, not nested
        meta.UInt(0); meta.UInt(0); meta.UInt(0); meta.UInt(0); // generics, base, interfaces, underlying
        meta.UInt(0);                   // fields
        meta.UInt(1);                   // methods
        meta.UInt(2); meta.Byte(0); meta.UInt(0); meta.Byte(0); // M, normal, no flags, public
        meta.UInt(0); meta.UInt(0);     // generics, parameters
        meta.UInt(0);                   // result: type 0
        meta.UInt(0); meta.UInt(0); meta.UInt(0); meta.UInt(0); meta.UInt(0); // extern, library, attributes, location, doc
        meta.UInt((bodyLength ?? body.Length) + 1);
        meta.UInt(bodyStart);
        for (int i = 0; i < 6; i++)
            meta.UInt(0);               // properties, events, operators, attributes, location, doc
        sections?.Invoke(meta);
        var file = new ByteSink();
        file.Raw("LVA"u8);
        file.UInt(version);
        if (version != LvaFormat.Oldest)
        {
            file.UInt(minor);
            file.UInt(needs);
        }
        file.UInt(3);
        file.Utf8("Tiny"); file.Utf8("T"); file.Utf8("M");
        file.UInt(typeCount);
        file.Raw(types ?? [(byte)TypeTag.Primitive, (byte)Primitive.I32]);
        file.UInt(meta.Length);
        file.Raw(meta.Span);
        file.UInt(body.Length);
        file.Raw(body);
        return file.Span.ToArray();
    }

    [Fact]
    public void A_file_written_byte_by_byte_as_the_format_says_reads()
    {
        var read = ReadAll(Tiny(ReturnOne));
        var method = read.Types[0].Methods[0];
        Check("the assembly, its type and its method", read.Name == "Tiny" && read.Version.Length == 0 && read.Types[0].FullName == "Tiny.T" && read.Types[0].DeclaringType == -1
            && method.Name == "M" && method.Result == HirType.I32);
        Check("the body: { return 1; }", method.Body is { Locals.Length: 0, Block.Statements: [ReturnStmt { Value: LiteralExpr { Value: IntegerConstant { Type: Primitive.I32 } value } }] } && value.Value == 1);
        Check("the writer writes the same file", LvaFormat.Write(read).AsSpan().SequenceEqual(Tiny(ReturnOne)));
    }

    [Fact]
    public void Files_of_other_versions_read_when_they_only_add()
    {
        static bool IsTiny(HirAssembly read) => read.Types is [{ FullName: "Tiny.T" }] && read.Types[0].Methods[0].Body is { Block.Statements: [ReturnStmt] };
        // A section: its name (a string of the table: 1 is T), its length and its bytes.
        static void Section(ByteSink m, int name, params byte[] bytes)
        {
            m.UInt(name);
            m.UInt(bytes.Length);
            m.Raw(bytes);
        }

        var later = ReadAll(Tiny(ReturnOne, minor: LvaFormat.Minor + 3, sections: m => { Section(m, 1, 9, 9, 9); Section(m, 2); }));
        Check("a later minor version's file reads, without the sections this Larva does not know", IsTiny(later) && later.LanguageData.Count == 0);

        // The oldest version has no minor one, and the language's data straight after the types.
        var plain = ReadAll(Tiny(ReturnOne, version: LvaFormat.Oldest));
        Check("the oldest version still reads", IsTiny(plain));
        var old = ReadAll(Tiny(ReturnOne, version: LvaFormat.Oldest, sections: m => { m.UInt(1); m.UInt(1); m.UInt(2); m.Raw([7, 8]); }));
        Check("and its language's data", IsTiny(old) && old.LanguageData is [{ Name: "T" } only] && only.Data.SequenceEqual(new byte[] { 7, 8 }));
        var again = LvaFormat.Write(old);
        Check("written again, it is of this version, with the same data", again[3] == LvaFormat.Version && ReadAll(again).LanguageData is [{ Name: "T" } kept] && kept.Data.SequenceEqual(new byte[] { 7, 8 }));

        // What a later version adds at the end of a section there is, is not read.
        int at = again.AsSpan().LastIndexOf((ReadOnlySpan<byte>)[1, 1, 2, 7, 8]);
        Check("the data is at the end of its section", at > 0 && again[at - 1] == 5);

        Check("a program is told why a file is refused", LvaFormat.Refusal(Tiny(ReturnOne)) is null && LvaFormat.Refusal(Tiny(ReturnOne, version: LvaFormat.Oldest)) is null
            && LvaFormat.Refusal("nothing"u8) is { } no && no.Contains(".lva", StringComparison.Ordinal)
            && LvaFormat.Refusal(Tiny(ReturnOne, needs: LvaFormat.Minor + 1)) is { } update && update.EndsWith("update Larva", StringComparison.Ordinal));
    }

    [Fact]
    public void Each_malformed_file_is_refused_with_a_message_that_says_what_is_wrong()
    {
        void Refused(string what, byte[] data, string message)
        {
            string refusal = Refusal(data);
            Check($"{what}: {message}", refusal.Contains(message, StringComparison.Ordinal) && !refusal.StartsWith('!'), refusal.Length == 0 ? "it read" : refusal);
        }
        const string notLva = "not a Larva HIR assembly (.lva)";
        Refused("no bytes", [], notLva);
        Refused("two bytes of the magic", "LV"u8.ToArray(), notLva);
        Refused("another magic", "LVB\u0005"u8.ToArray(), notLva);
        Refused("lowercase magic", "lva\u0005"u8.ToArray(), notLva);
        Refused("the magic alone", "LVA"u8.ToArray(), "unexpected end of file");
        Refused("the magic and the version alone", [.. "LVA"u8, LvaFormat.Version], "unexpected end of file");
        Refused("the magic and the three numbers of the version", [.. "LVA"u8, LvaFormat.Version, 0, 0], "unexpected end of file");
        Refused("a file only a later minor version reads", Tiny(ReturnOne, minor: LvaFormat.Minor + 2, needs: LvaFormat.Minor + 1),
            $"format version {LvaFormat.Version}.{LvaFormat.Minor + 2}, which needs a Larva that reads {LvaFormat.Version}.{LvaFormat.Minor + 1}; this one reads up to {LvaFormat.Version}.{LvaFormat.Minor}: update Larva");
        Refused("a section longer than the file", Tiny(ReturnOne, sections: m => { m.UInt(0); m.UInt(90); }), "a count of 90");
        Refused("a section with a name the string table does not have", Tiny(ReturnOne, sections: m => { m.UInt(7); m.UInt(0); }), "string index out of range");
        Refused("an older version", Tiny(ReturnOne, version: LvaFormat.Oldest - 1), $"format version {LvaFormat.Oldest - 1}; this Larva reads versions {LvaFormat.Oldest} to {LvaFormat.Version}");
        Refused("a newer version", Tiny(ReturnOne, version: LvaFormat.Version + 1), $"format version {LvaFormat.Version + 1}; this Larva reads versions {LvaFormat.Oldest} to {LvaFormat.Version}: update Larva");
        Refused("version 300 (two bytes)", Tiny(ReturnOne, version: 300), "format version 300");
        Refused("a version past the integers", [.. "LVA"u8, 0xFF, 0xFF, 0xFF, 0xFF, 0x0F], "count out of range");
        Refused("an integer of eleven bytes", [.. "LVA"u8, .. Enumerable.Repeat((byte)0xFF, 11)], "integer too long");
        Refused("more strings than bytes", [.. "LVA"u8, LvaFormat.Version, 0, 0, 0x40], "a count of 64 with 0 bytes left (the file is damaged)");
        Refused("a string longer than the file", [.. "LVA"u8, LvaFormat.Version, 0, 0, 1, 0x7F, (byte)'x'], "unexpected end of file");
        Refused("an unknown type tag", Tiny(ReturnOne, types: [0x63, 0]), "unknown type tag 99");
        Refused("a type made of a type after it", Tiny(ReturnOne, types: [(byte)TypeTag.Nullable, 1, (byte)TypeTag.Primitive, (byte)Primitive.I32], typeCount: 2), "type index out of range");
        Refused("a type made of itself", Tiny(ReturnOne, types: [(byte)TypeTag.Array, 0, 1]), "type index out of range");
        Refused("a type made of a type the table does not have", Tiny(ReturnOne, types: [(byte)TypeTag.Pointer, 9, 1]), "type index out of range");
        Refused("a name the string table does not have", Tiny(ReturnOne, nameString: 3), "string index out of range");
        Refused("a body that starts past the file", Tiny(ReturnOne, bodyStart: 500), "method body of `M` out of range");
        Refused("a body longer than the file", Tiny(ReturnOne, bodyLength: ReturnOne.Length + 1), "method body of `M` out of range");
        Refused("a body that ends before its statements do", Tiny(ReturnOne, bodyLength: ReturnOne.Length - 4), "unexpected end of file");
        Refused("a body that is not a block", Tiny([0, (byte)StmtTag.Return, 0, 0]), "expected a block");
        Refused("an unknown statement", Tiny([0, 0x63]), "unknown statement tag 99");
        Refused("an unknown statement in a block", Tiny([0, (byte)StmtTag.Block, 1, 0x63, 0, 0]), "unknown statement tag 99");
        Refused("an unknown expression", Tiny([0, (byte)StmtTag.Block, 1, (byte)StmtTag.Expr, 0x63, 0, 0, 0]), "unknown expression tag 99");
        Refused("an expression of a type the table does not have", Tiny([0, (byte)StmtTag.Block, 1, (byte)StmtTag.Expr, (byte)ExprTag.This, 7, 0, 0]), "type index out of range");
        Refused("an unknown constant", Tiny([0, (byte)StmtTag.Block, 1, (byte)StmtTag.Expr, (byte)ExprTag.Literal, 0, 0x63, 0, 0]), "unknown constant tag 99");
        Refused("an unknown pattern", Tiny([0, (byte)StmtTag.Block, 1, (byte)StmtTag.Expr, (byte)ExprTag.Is, 0, (byte)ExprTag.This, 0, 0x63, 0, 0]), "unknown pattern tag 99");
        Refused("a local named by a string the table does not have", Tiny([1, 9, 0, 1, (byte)StmtTag.Block, 0, 0]), "string index out of range");
        Refused("more statements than bytes", Tiny([0, (byte)StmtTag.Block, 5, 0]), "a count of 5 with 1 bytes left (the file is damaged)");
        Refused("a resource name the table does not have (interpolation format)", Tiny([0, (byte)StmtTag.Block, 1, (byte)StmtTag.Expr, (byte)ExprTag.Resource, 0, 3, 0, 0]), "string index out of range");
        Refused("a catch of a type the table does not have", Tiny([0, (byte)StmtTag.Block, 1, (byte)StmtTag.Try, (byte)StmtTag.Block, 0, 0, 1, 5, 0, 0, (byte)StmtTag.Block, 0, 0, 0, 0, 0]), "type index out of range");
    }

    /// <summary>A million nested expressions (three bytes each): refused where the stack would end, not a stack overflow.</summary>
    [Fact]
    public void A_body_nested_deeper_than_the_stack_is_refused()
    {
        const int depth = 1_000_000;
        var body = new List<byte> { 0, (byte)StmtTag.Block, 1, (byte)StmtTag.Expr };
        for (int i = 0; i < depth; i++)
            body.AddRange([(byte)ExprTag.Unary, 0, (byte)UnaryOp.Negate]);
        body.AddRange([(byte)ExprTag.Literal, 0, (byte)ConstantTag.Integer, (byte)Primitive.I32, 0, 2, 0, 0]);
        var file = Tiny([.. body]);
        var read = LvaFormat.Read(file);
        Check("the metadata reads (the body waits)", read.Types[0].Methods[0].BodyPending);
        string refusal = Refusal(file);
        Check("the body is refused: nested too deeply at byte …", refusal.StartsWith("nested too deeply at byte ", StringComparison.Ordinal), refusal.Length > 200 ? refusal[..200] : refusal);
        // Statements, patterns and constants nest too.
        var blocks = new List<byte> { 0 };
        for (int i = 0; i < depth; i++)
            blocks.AddRange([(byte)StmtTag.Block, 1]);
        refusal = Refusal(Tiny([.. blocks]));
        Check("nested blocks are refused the same way", refusal.StartsWith("nested too deeply at byte ", StringComparison.Ordinal), refusal.Length > 200 ? refusal[..200] : refusal);
        var patterns = new List<byte> { 0, (byte)StmtTag.Block, 1, (byte)StmtTag.Expr, (byte)ExprTag.Is, 0, (byte)ExprTag.This, 0 };
        patterns.AddRange(Enumerable.Repeat((byte)PatternTag.Not, depth));
        refusal = Refusal(Tiny([.. patterns]));
        Check("nested patterns are refused the same way", refusal.StartsWith("nested too deeply at byte ", StringComparison.Ordinal), refusal.Length > 200 ? refusal[..200] : refusal);
        var constants = new List<byte> { 0, (byte)StmtTag.Block, 1, (byte)StmtTag.Expr, (byte)ExprTag.Literal, 0 };
        for (int i = 0; i < depth; i++)
            constants.AddRange([(byte)ConstantTag.Array, 0, 1]);
        refusal = Refusal(Tiny([.. constants]));
        Check("nested constants are refused the same way", refusal.StartsWith("nested too deeply at byte ", StringComparison.Ordinal), refusal.Length > 200 ? refusal[..200] : refusal);
    }

    // ── Sweeps over a valid file ───────────────────────────

    /// <summary>Cut at every length, the file with one of everything never reads, and is always the format's error.</summary>
    [Fact]
    public void The_file_cut_at_every_length_is_refused_with_the_formats_error()
    {
        var valid = Everything.Value;
        var wrong = new List<string>();
        int accepted = 0, refused = 0;
        for (int length = 0; length < valid.Length; length++)
            Try($"cut at {length}", valid[..length], wrong, ref accepted, ref refused);
        TestContext.Current.TestOutputHelper?.WriteLine($"{valid.Length} bytes: {refused} cuts refused, {accepted} read, {wrong.Count} wrong");
        Check("every cut is a HirFormatException with a message", wrong.Count == 0, $"{wrong.Count} wrong: " + string.Join("; ", wrong.Take(6)));
        Check("no cut file reads as an assembly", accepted == 0, $"{accepted} cuts read");
        // Bytes after the end are not the file's: the reader takes what the lengths say.
        Check("the whole file reads", Refusal(valid) == "");
    }

    /// <summary>Every byte of the file changed (to seven other values each): it reads, bodies too, or is the format's error.</summary>
    [Fact]
    public void Every_single_byte_of_the_file_damaged_reads_or_is_refused_with_the_formats_error()
    {
        var valid = Everything.Value;
        var wrong = new List<string>();
        int accepted = 0, refused = 0;
        for (int at = 0; at < valid.Length; at++)
        {
            foreach (byte value in Damage(valid[at]))
            {
                var damaged = (byte[])valid.Clone();
                damaged[at] = value;
                Try($"byte {at} = {value:x2}", damaged, wrong, ref accepted, ref refused);
            }
        }
        TestContext.Current.TestOutputHelper?.WriteLine($"{valid.Length} bytes: {accepted} variants read, {refused} refused, {wrong.Count} wrong");
        Check("every damaged file reads or is a HirFormatException with a message", wrong.Count == 0, $"{wrong.Count} wrong: " + string.Join("; ", wrong.Take(8)));
        Check("damage is noticed", refused > 0);
    }
}
