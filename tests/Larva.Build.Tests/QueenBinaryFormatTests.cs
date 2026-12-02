using System.Buffers.Binary;
using System.Text;
using Larva.Build.Profiles;

namespace Larva.Build.Tests;

/// <summary>
/// The bytes of a binary queen file (<c>.qbin</c>) as a contract: the layout byte by byte, every kind of value written
/// and read back as it was (by a profile's numbers and with its own names), and every way a file is refused (QN160,
/// QN161) with its exact message. A file cut or changed anywhere is refused or read: it never throws.
/// </summary>
public sealed class QueenBinaryFormatTests
{
    private const string Kinds = """
        tqueen 1.0;
        profile kinds: "Every kind of value"
        chunk MAIN:
           mode: [safe, fast, small]
           level: INT
           modes: LIST([safe, fast, small])
           cpu: [generic, native] | TEXT
           title: TEXT
           data: BYTES
        chunk ITEM many:
           name: TEXT
        chunk OPEN open [red, green]:
           fixed: BOOL
        """;

    private static QueenProfile Profile(string text = Kinds, string name = "kinds") => ProfileParser.Parse(text, $"{name}/template.tqueen", name, [])!;

    private static QueenDocument Parse(string body)
    {
        var problems = new List<QueenDiagnostic>();
        var document = QueenParser.Parse("queen 1.0;\n" + body, "kinds.queen", problems)!;
        Told.Exactly(problems);
        return document;
    }

    private static byte[] Write(QueenDocument document, QueenProfile? profile, bool self = false, string folder = ".")
    {
        var problems = new List<QueenDiagnostic>();
        byte[] packed = QueenBinary.Write(document, profile, folder, problems, self);
        Told.Exactly(problems);
        return packed;
    }

    /// <summary>A document's chunks, keys and values with their kinds, a line each (positions are not part of a binary file).</summary>
    private static string[] Shape(QueenDocument document) =>
        [.. document.Chunks.SelectMany(c => c.Entries.Select(e => $"{c.Name}.{e.Key} = {Shape(e.Value)}").Prepend($"chunk {c.Name}"))];

    private static string Shape(QueenValue value) => value switch
    {
        QueenText text => $"text<{text.Value}>",
        QueenNumber number => $"number<{number.Raw}|{number.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}>",
        QueenBool flag => $"bool<{flag.Value}>",
        QueenVersion version => $"version<{string.Join('.', version.Terms)}>",
        QueenIdentifier name => $"name<{name.Name}>",
        QueenBytes bytes => $"bytes<{bytes.File}|{Convert.ToHexString(bytes.Data ?? [])}>",
        QueenList list => $"[{string.Join(", ", list.Items.Select(Shape))}]",
        QueenTemplate template => $"template<{template.Display}>",
        _ => value.ToString(),
    };

    /// <summary>The bytes of a file, written by hand.</summary>
    private sealed class Bytes
    {
        private readonly List<byte> bytes = [];

        public static Bytes Header(byte format = 1, byte flags = 0, string profile = "", ulong? hash = null)
        {
            var file = new Bytes().Raw("QBIN"u8.ToArray()).Raw(format, flags).Raw(2, 1, 0).Text(profile);
            if (hash is { } layout)
            {
                var eight = new byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(eight, layout);
                file.Raw(eight);
            }
            return file;
        }

        public Bytes Raw(params byte[] more)
        {
            bytes.AddRange(more);
            return this;
        }

        public Bytes Varint(ulong value)
        {
            for (; value >= 0x80; value >>= 7)
                bytes.Add((byte)(value | 0x80));
            bytes.Add((byte)value);
            return this;
        }

        public Bytes Text(string text) => Varint((ulong)Encoding.UTF8.GetByteCount(text)).Raw(Encoding.UTF8.GetBytes(text));

        /// <summary>The names, then one chunk (the first name) with one entry (the second name) whose value follows.</summary>
        public Bytes OneEntry() => Varint(2).Text("A").Text("x").Varint(1).Varint(0).Varint(1).Varint(1);

        public byte[] ToArray() => [.. bytes];
    }

    private static (QueenDocument? Document, QueenProfile? Profile, string[] Told) Read(byte[] data, Func<string, QueenProfile?>? resolve = null)
    {
        var problems = new List<QueenDiagnostic>();
        var (document, profile) = QueenBinary.Read(data, "x.qbin", resolve ?? (_ => null), problems);
        Assert.All(problems, p => Assert.Equal("x.qbin", p.File));
        return (document, profile, Told.Show(problems));
    }

    /// <summary>What a file whose one entry's value is <paramref name="value"/> reads as.</summary>
    private static string Value(Action<Bytes> value)
    {
        var file = Bytes.Header().OneEntry();
        value(file);
        var (document, _, told) = Read(file.ToArray());
        Assert.Empty(told);
        return Shape(document!.Chunks.Single().Entries.Single().Value);
    }

    private static string Refused(byte[] data, Func<string, QueenProfile?>? resolve = null)
    {
        var (document, _, told) = Read(data, resolve);
        Assert.Null(document);
        return Assert.Single(told);
    }

    private static string RefusedValue(Action<Bytes> value)
    {
        var file = Bytes.Header().OneEntry();
        value(file);
        return Refused(file.ToArray());
    }

    // ── the layout ──

    [Fact]
    public void A_file_with_its_own_names_is_laid_out_byte_by_byte()
    {
        byte[] packed = Write(Parse("chunk A:\n   x: hi there\n"), null);
        byte[] expected =
        [
            (byte)'Q', (byte)'B', (byte)'I', (byte)'N', 1, // magic, format
            0,                                              // flags: not by a profile
            2, 1, 0,                                        // queen 1.0
            0,                                              // no profile name
            2, 1, (byte)'A', 1, (byte)'x',                  // two names
            1,                                              // one chunk
            0, 1,                                           // the chunk named 0, one entry
            1,                                              // the key named 1
            0, 8, .. "hi there"u8,                          // text
        ];
        Assert.Equal(expected, packed);
        Assert.True(QueenBinary.Is(packed));
    }

    [Fact]
    public void A_file_by_its_profile_names_chunks_keys_and_options_by_number()
    {
        var profile = Profile();
        byte[] packed = Write(Parse("chunk MAIN:\n   mode: small,\n   level: -3\n"), profile);
        var hash = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(hash, QueenBinary.Hash(profile));
        byte[] expected =
        [
            (byte)'Q', (byte)'B', (byte)'I', (byte)'N', 1,
            1,                                              // flags: by the profile
            2, 1, 0,
            5, .. "kinds"u8, .. hash,                       // the profile and the hash of its layout
            0,                                              // no names
            1,
            0, 2,                                           // chunk 0 (MAIN), two entries
            0, 9, 2,                                        // key 0 (mode): option 2 — three bytes
            1, 1, 5,                                        // key 1 (level): the whole number -3 (zig-zag: 5)
        ];
        Assert.Equal(expected, packed);
    }

    [Fact]
    public void Names_the_profile_does_not_have_go_in_the_table_after_its_own()
    {
        var profile = Profile();
        // An unknown chunk, an unknown key of a known chunk, a key of an open chunk.
        var document = Parse("chunk EXTRA:\n   a: 1\nchunk MAIN:\n   more: 2,\n   level: 3\nchunk OPEN:\n   a: red\n");
        byte[] packed = Write(document, profile);
        var expected = Bytes.Header(flags: 1, profile: "kinds", hash: QueenBinary.Hash(profile))
            .Varint(3).Text("EXTRA").Text("a").Text("more")
            .Varint(3)
            .Varint(3 + 0).Varint(1).Varint(0 + 1).Raw(1, 2)        // chunk: 3 chunks declared + name 0; key: 0 keys + name 1
            .Varint(0).Varint(2).Varint(6 + 2).Raw(1, 4).Varint(1).Raw(1, 6) // MAIN: 6 keys declared + name 2; then key 1
            .Varint(2).Varint(1).Varint(1 + 1).Raw(9, 0)            // OPEN: 1 key declared + name 1; an option of its other keys
            .ToArray();
        Assert.Equal(expected, packed);
        var (read, _, told) = Read(packed, _ => profile);
        Assert.Empty(told);
        Assert.Equal(Shape(document), Shape(read!));
    }

    [Fact]
    public void A_file_starts_with_QBIN_and_at_least_its_format()
    {
        Assert.True(QueenBinary.Is("QBIN\u0001"u8));
        Assert.True(QueenBinary.Is("QBIN\u0009 and anything"u8));
        Assert.False(QueenBinary.Is("QBIN"u8));
        Assert.False(QueenBinary.Is("qbin\u0001"u8));
        Assert.False(QueenBinary.Is("queen 1.0;"u8));
        Assert.False(QueenBinary.Is([]));
        Assert.Equal(".qbin", QueenBinary.Extension);
    }

    // ── values ──

    private const string Everything = """
        chunk MAIN:
           mode: fast,
           modes: [small, safe, other],
           cpu: native,
           level: 300,
           title: "Shop, the \"API\"",
           data: hex"00ff10"
        chunk ITEM:
           name: first
        chunk ITEM:
           name: "second one"
        chunk OPEN:
           fixed: false,
           colour: green,
           other: blue,
           yes: true
        chunk FREE:
           zero: 0, minus: -1, big: 9223372036854775807, small: -9223372036854775808,
           huge: 99999999999999999999, ratio: 1.50, plus: +2, padded: 007, minus0: -0,
           version: v1.0.42, wide: v4294967295,
           name: Color.Red, text: two words, empty: "", quoted: "true",
           list: [1, [two, [v3]], "four, five", []],
           bytes: b64"",
           made: lib$[Name()]-$[1 + 1], only: $[Version("x")]
        """;

    private static readonly string[] EverythingRead =
    [
        "chunk MAIN",
        "MAIN.mode = name<fast>",
        "MAIN.modes = [name<small>, name<safe>, name<other>]",
        "MAIN.cpu = name<native>",
        "MAIN.level = number<300|300>",
        "MAIN.title = text<Shop, the \"API\">",
        "MAIN.data = bytes<|00FF10>",
        "chunk ITEM",
        "ITEM.name = name<first>",
        "chunk ITEM",
        "ITEM.name = text<second one>",
        "chunk OPEN",
        "OPEN.fixed = bool<False>",
        "OPEN.colour = name<green>",
        "OPEN.other = name<blue>",
        "OPEN.yes = bool<True>",
        "chunk FREE",
        "FREE.zero = number<0|0>",
        "FREE.minus = number<-1|-1>",
        "FREE.big = number<9223372036854775807|9223372036854775807>",
        "FREE.small = number<-9223372036854775808|-9223372036854775808>",
        "FREE.huge = number<99999999999999999999|99999999999999999999>",
        "FREE.ratio = number<1.50|1.50>",
        "FREE.plus = number<+2|2>",
        "FREE.padded = number<007|7>",
        "FREE.minus0 = number<-0|0>",
        "FREE.version = version<1.0.42>",
        "FREE.wide = version<4294967295>",
        "FREE.name = name<Color.Red>",
        "FREE.text = text<two words>",
        "FREE.empty = text<>",
        "FREE.quoted = text<true>",
        "FREE.list = [number<1|1>, [name<two>, [version<3>]], text<four, five>, []]",
        "FREE.bytes = bytes<|>",
        "FREE.made = template<lib$[Name()]-$[1 + 1]>",
        "FREE.only = template<$[Version(\"x\")]>",
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Every_kind_of_value_reads_back_as_it_was_written(bool self)
    {
        var profile = Profile();
        var document = Parse(Everything);
        Assert.Equal(EverythingRead, Shape(document));

        byte[] packed = Write(document, profile, self);
        var (read, readProfile, told) = Read(packed, name => name == "kinds" ? profile : null);
        Assert.Empty(told);
        Assert.Same(profile, readProfile);
        Assert.Equal(EverythingRead, Shape(read!));
        Assert.Equal([1u, 0u], read!.FormatVersion.Terms);
        Assert.Equal("x.qbin", read.File);
        // Written again, the same bytes.
        Assert.Equal(packed, Write(read, profile, self));
    }

    [Fact]
    public void A_file_with_its_own_names_reads_without_its_profile()
    {
        var profile = Profile();
        byte[] packed = Write(Parse(Everything), profile, self: true);
        var (read, readProfile, told) = Read(packed);
        Assert.Empty(told);
        Assert.Null(readProfile);
        Assert.Equal(EverythingRead, Shape(read!));
        // It still says which profile it is a file of.
        Assert.Equal("kinds", Encoding.UTF8.GetString(packed, 10, 5));
        // By the profile's numbers it is smaller.
        Assert.True(Write(Parse(Everything), profile).Length < packed.Length);
    }

    [Fact]
    public void Without_a_profile_a_file_is_written_with_its_names()
    {
        var document = Parse(Everything);
        byte[] packed = Write(document, null);
        Assert.Equal(0, packed[5]);
        var (read, readProfile, told) = Read(packed, _ => throw new InvalidOperationException("no profile is asked for"));
        Assert.Empty(told);
        Assert.Null(readProfile);
        Assert.Equal(EverythingRead, Shape(read!));
    }

    [Fact]
    public void The_format_version_of_the_document_is_kept()
    {
        var problems = new List<QueenDiagnostic>();
        var document = QueenParser.Parse("queen 2.7.1;\nchunk A:\n   x: 1\n", "a.queen", problems)!;
        var (read, _, told) = Read(QueenBinary.Write(document, null, ".", []));
        Assert.Empty(told);
        Assert.Equal([2u, 7u, 1u], read!.FormatVersion.Terms);
    }

    [Fact]
    public void Long_values_are_written_whole()
    {
        var data = new byte[70_000];
        new Random(7).NextBytes(data);
        string text = new('ñ', 20_000);
        var document = new QueenDocument("big.queen", new QueenVersion([1, 0], 1, 1),
            [new QueenChunk("BIG", [new QueenEntry("data", new QueenBytes(data, null, 1, 1), 1, 1), new QueenEntry("text", new QueenText(text, 1, 1), 1, 1)], 1, 1)]);
        byte[] packed = Write(document, null);
        // The bytes as they are (no base64), the text as UTF-8, and a few bytes more.
        Assert.InRange(packed.Length, 70_000 + 40_000, 70_000 + 40_000 + 64);
        var (read, _, told) = Read(packed);
        Assert.Empty(told);
        Assert.Equal(data, ((QueenBytes)read!.Chunks[0]["data"]!.Value).Data);
        Assert.Equal(text, ((QueenText)read.Chunks[0]["text"]!.Value).Value);
    }

    [Fact]
    public void A_files_bytes_are_read_when_it_is_packed()
    {
        string folder = TestEnvironment.TempFolder("qbin-file");
        try
        {
            File.WriteAllBytes(Path.Combine(folder, "logo.bin"), [9, 8, 7]);
            var document = Parse("chunk MAIN:\n   data: @logo.bin\n");
            var (read, _, told) = Read(Write(document, Profile(), folder: folder), _ => Profile());
            Assert.Empty(told);
            Assert.Equal(["chunk MAIN", "MAIN.data = bytes<|090807>"], Shape(read!));

            // A file that is not there: reported where it is named, and packed as no bytes.
            var problems = new List<QueenDiagnostic>();
            byte[] packed = QueenBinary.Write(Parse("chunk MAIN:\n   title: x,\n   data: [@gone.bin, hex\"01\"]\n"), Profile(), folder, problems);
            Told.Exactly(problems, "QN127 4:11 `gone.bin` is not there (a path relative to the file's folder)");
            Assert.Equal("kinds.queen", problems[0].File);
            (read, _, told) = Read(packed, _ => Profile());
            Assert.Empty(told);
            Assert.Equal("MAIN.data = [bytes<|>, bytes<|01>]", Shape(read!)[2]);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Each_tag_reads_as_its_kind_of_value()
    {
        Assert.Equal("text<hé>", Value(v => v.Raw(0).Text("hé")));
        Assert.Equal("number<0|0>", Value(v => v.Raw(1, 0)));
        Assert.Equal("number<-1|-1>", Value(v => v.Raw(1, 1)));
        Assert.Equal("number<1|1>", Value(v => v.Raw(1, 2)));
        Assert.Equal("number<150|150>", Value(v => v.Raw(1).Varint(300)));
        Assert.Equal("number<-9223372036854775808|-9223372036854775808>", Value(v => v.Raw(1).Varint(ulong.MaxValue)));
        Assert.Equal("number<1.50|1.50>", Value(v => v.Raw(2).Text("1.50")));
        Assert.Equal("bool<False>", Value(v => v.Raw(3)));
        Assert.Equal("bool<True>", Value(v => v.Raw(4)));
        Assert.Equal("version<1.0.4294967295>", Value(v => v.Raw(5, 3, 1, 0).Varint(uint.MaxValue)));
        Assert.Equal("version<>", Value(v => v.Raw(5, 0)));
        Assert.Equal("name<Color.Red>", Value(v => v.Raw(6).Text("Color.Red")));
        Assert.Equal("[bool<True>, [], text<a>]", Value(v => v.Raw(7, 3, 4, 7, 0, 0).Text("a")));
        Assert.Equal("bytes<|0102FF>", Value(v => v.Raw(8, 3, 1, 2, 0xFF)));
        Assert.Equal("bytes<|>", Value(v => v.Raw(8, 0)));
        // An expression is read again as it was written: a template, or whatever else the text is.
        Assert.Equal("template<v$[1 + 1].0>", Value(v => v.Raw(10).Text("v$[1 + 1].0")));
        Assert.Equal("name<plain>", Value(v => v.Raw(10).Text("plain")));
        Assert.Equal("text<>", Value(v => v.Raw(10).Text("")));
    }

    [Fact]
    public void Lists_nest_as_deep_as_in_text_and_no_deeper()
    {
        static Action<Bytes> Nested(int depth) => v =>
        {
            for (int i = 0; i < depth; i++)
                v.Raw(7, 1);
            v.Raw(4);
        };
        string deepest = Value(Nested(QueenParser.MaxListDepth));
        Assert.StartsWith(new string('[', QueenParser.MaxListDepth) + "bool<True>", deepest, StringComparison.Ordinal);
        Assert.Equal("QN160 1:1 not a binary queen file: lists nest more than 32 deep", RefusedValue(Nested(QueenParser.MaxListDepth + 1)));
        static Action<Bytes> EndingEmpty(int depth) => v =>
        {
            for (int i = 1; i < depth; i++)
                v.Raw(7, 1);
            v.Raw(7, 0);
        };
        Assert.Equal(new string('[', 32) + new string(']', 32), Value(EndingEmpty(32)));
        Assert.Equal("QN160 1:1 not a binary queen file: lists nest more than 32 deep", RefusedValue(EndingEmpty(33)));
        // Thousands of lists inside each other are refused the same way, with no deep recursion.
        Assert.Equal("QN160 1:1 not a binary queen file: lists nest more than 32 deep", RefusedValue(Nested(100_000)));
    }

    // ── files that are not read ──

    [Fact]
    public void What_does_not_start_with_QBIN_is_not_a_binary_queen_file()
    {
        const string told = "QN160 1:1 not a binary queen file: it does not start with `QBIN`";
        Assert.Equal(told, Refused([]));
        Assert.Equal(told, Refused("QBIN"u8.ToArray()));
        Assert.Equal(told, Refused("queen 1.0;\nchunk A:\n   x: 1\n"u8.ToArray()));
        Assert.Equal(told, Refused([0, 0, 0, 0, 0, 0, 0, 0]));
    }

    [Fact]
    public void Another_format_is_not_read()
    {
        Assert.Equal("QN160 1:1 not a binary queen file: format 2, this larva reads 1", Refused(Bytes.Header(format: 2).Varint(0).Varint(0).ToArray()));
        Assert.Equal("QN160 1:1 not a binary queen file: format 0, this larva reads 1", Refused(Bytes.Header(format: 0).Varint(0).Varint(0).ToArray()));
    }

    [Fact]
    public void An_empty_document_is_a_header_and_two_zeros()
    {
        var (document, profile, told) = Read(Bytes.Header().Varint(0).Varint(0).ToArray());
        Assert.Empty(told);
        Assert.Null(profile);
        Assert.Empty(document!.Chunks);
        Assert.Equal([1u, 0u], document.FormatVersion.Terms);
    }

    [Fact]
    public void A_file_by_a_profile_needs_that_profile_with_the_same_layout()
    {
        var profile = Profile();
        byte[] packed = Write(Parse("chunk MAIN:\n   mode: fast\n"), profile);
        var asked = new List<string>();
        var (document, read, told) = Read(packed, name => { asked.Add(name); return null; });
        Assert.Equal(["kinds"], asked);
        Assert.Null(document);
        Assert.Null(read);
        Assert.Equal(["QN161 1:1 it is written by the `kinds` profile, and no profile has that name here"], told);

        // Another layout: an option more, a key renamed, a key more, a chunk renamed. The profile found is still told.
        foreach (string changed in new[] { Kinds.Replace("mode: [safe, fast, small]", "mode: [safe, fast, small, tiny]"), Kinds.Replace("level:", "depth:"), Kinds + "\n   more: INT\n", Kinds.Replace("chunk ITEM", "chunk THING") })
        {
            var other = Profile(changed);
            (document, read, told) = Read(packed, _ => other);
            Assert.Null(document);
            Assert.Same(other, read);
            Assert.Equal(["QN161 1:1 it is written by another version of the `kinds` profile (its chunks, keys or options differ): pack it again with this one"], told);
        }
    }

    [Fact]
    public void The_layout_of_a_profile_is_its_names_in_order_not_what_its_keys_take()
    {
        ulong hash = QueenBinary.Hash(Profile());
        Assert.Equal(hash, QueenBinary.Hash(Profile()));
        // The same numbers mean the same: documentation, defaults, modifiers and types that are not options.
        Assert.Equal(hash, QueenBinary.Hash(Profile(Kinds.Replace("level: INT", "/// The level.\n   level: INT(0..9) = 3  required")
            .Replace("title: TEXT", "title: NAME").Replace("\"Every kind of value\"", "\"Another description\"").Replace("chunk ITEM many:", "chunk ITEM required:"))));
        // Other numbers, or other names for them.
        Assert.NotEqual(hash, QueenBinary.Hash(Profile(Kinds.Replace("mode: [safe, fast, small]", "mode: [fast, safe, small]"))));
        Assert.NotEqual(hash, QueenBinary.Hash(Profile(Kinds.ReplaceLineEndings("\n").Replace("   level: INT\n   modes: LIST([safe, fast, small])\n", "   modes: LIST([safe, fast, small])\n   level: INT\n"))));
        Assert.NotEqual(hash, QueenBinary.Hash(Profile(Kinds.Replace("cpu: [generic, native] | TEXT", "cpu: TEXT"))));
        Assert.NotEqual(hash, QueenBinary.Hash(Profile(Kinds.Replace("profile kinds", "profile sorts"), "sorts")));
        // A base's chunks are part of it.
        var basis = ProfileParser.Parse("tqueen 1.0;\nprofile base: \"\"\nchunk BASE:\n   b: INT\n", "base/template.tqueen", "base", [])!;
        var extended = ProfileParser.Parse(Kinds.Replace("profile kinds", "profile kinds extends base"), "kinds/template.tqueen", "kinds", [], _ => basis)!;
        Assert.NotEqual(hash, QueenBinary.Hash(extended));
    }

    [Fact]
    public void A_file_with_its_names_gives_the_profile_it_names_when_there_is_one()
    {
        var profile = Profile();
        byte[] packed = Write(Parse("chunk MAIN:\n   mode: fast\n"), profile, self: true);
        var (document, read, told) = Read(packed, name => name == "kinds" ? profile : null);
        Assert.Empty(told);
        Assert.Same(profile, read);
        Assert.Equal(["chunk MAIN", "MAIN.mode = name<fast>"], Shape(document!));
        // Whatever its layout is now: names say what they are.
        var other = Profile(Kinds.Replace("mode: [safe, fast, small]", "mode: [small, fast]"));
        (document, read, told) = Read(packed, _ => other);
        Assert.Empty(told);
        Assert.Same(other, read);
        Assert.Equal(["chunk MAIN", "MAIN.mode = name<fast>"], Shape(document!));
    }

    [Fact]
    public void Open_key_options_are_part_of_the_layout()
    {
        var profile = Profile();
        byte[] packed = Write(Parse("chunk OPEN:\n   custom: red\n"), profile);
        var (document, _, told) = Read(packed, _ => profile);
        Assert.Empty(told);
        Assert.Equal(["chunk OPEN", "OPEN.custom = name<red>"], Shape(document!));

        var reordered = Profile(Kinds.Replace("open [red, green]", "open [green, red]"));
        Assert.StartsWith("QN161 ", Refused(packed, _ => reordered), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_writer_enforces_the_readers_version_term_limit(bool header)
    {
        QueenDocument WithTerms(int count)
        {
            var version = new QueenVersion([.. Enumerable.Repeat(1u, count)], 1, 7);
            return new QueenDocument("x.queen", header ? version : new QueenVersion([1, 0], 1, 7),
                [new QueenChunk("A", [new QueenEntry("x", header ? new QueenBool(true, 1, 1) : version, 1, 1)], 1, 1)]);
        }

        var valid = WithTerms(64);
        var (read, _, told) = Read(Write(valid, null));
        Assert.Empty(told);
        Assert.Equal(valid.FormatVersion.Terms, read!.FormatVersion.Terms);
        Assert.Equal(Shape(valid), Shape(read));

        var problems = new List<QueenDiagnostic>();
        Assert.Empty(QueenBinary.Write(WithTerms(65), null, ".", problems));
        Assert.Equal("QN162", Assert.Single(problems).Code);
    }

    [Fact]
    public void A_file_that_ends_before_it_should_is_not_read()
    {
        const string told = "QN160 1:1 not a binary queen file: it ends before it should";
        Assert.Equal(told, Refused("QBIN\u0001"u8.ToArray()));
        Assert.Equal(told, Refused("QBIN\u0001\u0000"u8.ToArray()));
        Assert.Equal(told, Refused(Bytes.Header().ToArray()));
        Assert.Equal(told, Refused(Bytes.Header().Varint(0).ToArray()));
        // By a profile: its hash is eight bytes.
        Assert.Equal(told, Refused(Bytes.Header(flags: 1, profile: "kinds").Raw(1, 2, 3).ToArray(), _ => Profile()));
        Assert.Equal(told, RefusedValue(_ => { }));
        Assert.Equal(told, RefusedValue(v => v.Raw(1)));
        Assert.Equal(told, RefusedValue(v => v.Raw(1, 0x80)));
    }

    [Fact]
    public void A_count_larger_than_the_file_is_refused_before_anything_is_made_for_it()
    {
        Assert.Equal("QN160 1:1 not a binary queen file: a count of 5, more than it holds", RefusedValue(v => v.Raw(0, 5, (byte)'a')));
        Assert.Equal("QN160 1:1 not a binary queen file: a count of 4294967295, more than it holds", RefusedValue(v => v.Raw(8).Varint(uint.MaxValue).Raw(1, 2)));
        Assert.Equal("QN160 1:1 not a binary queen file: a count of 18446744073709551615, more than it holds", RefusedValue(v => v.Raw(7).Varint(ulong.MaxValue)));
        Assert.Equal("QN160 1:1 not a binary queen file: a count of 1, more than it holds", RefusedValue(v => v.Raw(7, 1)));
        // Names, chunks, entries.
        Assert.Equal("QN160 1:1 not a binary queen file: a count of 100, more than it holds", Refused(Bytes.Header().Varint(100).ToArray()));
        Assert.Equal("QN160 1:1 not a binary queen file: a count of 9, more than it holds", Refused(Bytes.Header().Varint(0).Varint(9).Raw(0).ToArray()));
        Assert.Equal("QN160 1:1 not a binary queen file: a count of 7, more than it holds", Refused(Bytes.Header().Varint(1).Text("A").Varint(1).Varint(0).Varint(7).ToArray()));
        // A version has 64 terms at most (the header's, and a value's).
        byte[] header = [.. "QBIN"u8, 1, 0, 65, .. new byte[200]];
        Assert.Equal("QN160 1:1 not a binary queen file: a count of 65, more than it holds", Refused(header));
        Assert.Equal("QN160 1:1 not a binary queen file: a count of 65, more than it holds", RefusedValue(v => v.Raw(5, 65).Raw(new byte[200])));
    }

    [Fact]
    public void A_number_is_at_most_64_bits()
    {
        Assert.Equal($"number<{long.MinValue}|{long.MinValue}>", Value(v => v.Raw(1).Varint(ulong.MaxValue)));
        Assert.Equal("QN160 1:1 not a binary queen file: a number longer than 64 bits",
            RefusedValue(v => v.Raw(1, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x02)));
        Assert.Equal("QN160 1:1 not a binary queen file: a number longer than 64 bits",
            RefusedValue(v => v.Raw(1, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01)));
    }

    [Fact]
    public void A_version_term_is_a_u32()
    {
        string told = RefusedValue(v => v.Raw(5, 1).Varint((ulong)uint.MaxValue + 1));
        Assert.StartsWith("QN160 1:1 not a binary queen file: ", told, StringComparison.Ordinal);
        byte[] header = [.. "QBIN"u8, 1, 0, 1, 0x80, 0x80, 0x80, 0x80, 0x10, 0, 0, 0];
        Assert.StartsWith("QN160 1:1 not a binary queen file: ", Refused(header), StringComparison.Ordinal);
    }

    [Fact]
    public void A_name_that_is_not_in_the_table_is_refused()
    {
        // A chunk's, then a key's.
        Assert.Equal("QN160 1:1 not a binary queen file: name 2 is not in the file", Refused(Bytes.Header().Varint(2).Text("A").Text("x").Varint(1).Varint(2).Varint(0).ToArray()));
        Assert.Equal("QN160 1:1 not a binary queen file: name 7 is not in the file", Refused(Bytes.Header().Varint(2).Text("A").Text("x").Varint(1).Varint(0).Varint(1).Varint(7).Raw(4).ToArray()));
        Assert.Equal("QN160 1:1 not a binary queen file: name 18446744073709551615 is not in the file", Refused(Bytes.Header().Varint(1).Text("A").Varint(1).Varint(ulong.MaxValue).Varint(0).ToArray()));
        // By a profile: past its chunks and its keys the table follows.
        var profile = Profile();
        var head = Bytes.Header(flags: 1, profile: "kinds", hash: QueenBinary.Hash(profile));
        Assert.Equal("QN160 1:1 not a binary queen file: name 3 is not in the file", Refused(head.Varint(0).Varint(1).Varint(3).Varint(0).ToArray(), _ => profile));
        head = Bytes.Header(flags: 1, profile: "kinds", hash: QueenBinary.Hash(profile));
        Assert.Equal("QN160 1:1 not a binary queen file: name 6 is not in the file", Refused(head.Varint(0).Varint(1).Varint(0).Varint(1).Varint(6).Raw(4).ToArray(), _ => profile));
    }

    [Fact]
    public void An_option_is_one_of_the_keys()
    {
        var profile = Profile();
        byte[] Mode(ulong option) => Bytes.Header(flags: 1, profile: "kinds", hash: QueenBinary.Hash(profile)).Varint(0).Varint(1).Varint(0).Varint(1).Varint(0).Raw(9).Varint(option).ToArray();
        var (document, _, told) = Read(Mode(2), _ => profile);
        Assert.Empty(told);
        Assert.Equal(["chunk MAIN", "MAIN.mode = name<small>"], Shape(document!));
        Assert.Equal("QN160 1:1 not a binary queen file: option 3 is not one of the key's", Refused(Mode(3), _ => profile));
        Assert.Equal("QN160 1:1 not a binary queen file: option 18446744073709551615 is not one of the key's", Refused(Mode(ulong.MaxValue), _ => profile));
        // A key that has no options (here, one named in the file's own table).
        Assert.Equal("QN160 1:1 not a binary queen file: option 0 is not one of the key's", RefusedValue(v => v.Raw(9, 0)));
    }

    [Fact]
    public void A_value_has_one_of_the_known_tags_and_a_number_reads_as_one()
    {
        Assert.Equal("QN160 1:1 not a binary queen file: a value tagged 11", RefusedValue(v => v.Raw(11)));
        Assert.Equal("QN160 1:1 not a binary queen file: a value tagged 255", RefusedValue(v => v.Raw(255)));
        Assert.Equal("QN160 1:1 not a binary queen file: `abc` is not a number", RefusedValue(v => v.Raw(2).Text("abc")));
        Assert.Equal("QN160 1:1 not a binary queen file: `` is not a number", RefusedValue(v => v.Raw(2).Text("")));
        Assert.Equal("QN160 1:1 not a binary queen file: `1e5` is not a number", RefusedValue(v => v.Raw(2).Text("1e5")));
    }

    [Fact]
    public void Bytes_after_the_last_chunk_are_reported()
    {
        byte[] packed = [.. Write(Parse("chunk A:\n   x: 1\n"), null), 0];
        var (_, _, told) = Read(packed);
        Assert.Equal(["QN160 1:1 not a binary queen file: bytes after its last chunk"], told);
    }

    [Fact]
    public void A_file_with_bytes_after_its_last_chunk_gives_no_document()
    {
        byte[] packed = [.. Write(Parse("chunk A:\n   x: 1\n"), null), 0];
        Assert.Equal("QN160 1:1 not a binary queen file: bytes after its last chunk", Refused(packed));
    }

    /// <summary>A file cut anywhere is refused (QN160; QN161 never: the profile is there), whatever was cut.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_file_cut_anywhere_is_refused(bool self)
    {
        var profile = Profile();
        byte[] packed = Write(Parse(Everything), profile, self);
        for (int cut = 0; cut < packed.Length; cut++)
        {
            var (document, _, told) = Read(packed[..cut], _ => profile);
            Assert.True(document is null, $"cut at {cut} of {packed.Length}: read");
            Assert.StartsWith("QN160 1:1 not a binary queen file: ", Assert.Single(told), StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// A file with any one byte changed is read or refused with QN160/QN161: reading never throws, and what is read
    /// can be written again.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_file_with_a_byte_changed_is_read_or_refused_and_never_throws(bool self)
    {
        var profile = Profile();
        byte[] packed = Write(Parse(Everything), profile, self);
        int read = 0, refused = 0;
        for (int at = 0; at < packed.Length; at++)
        {
            foreach (byte change in new byte[] { 0x00, 0x01, 0x7F, 0x80, 0xFF, (byte)(packed[at] ^ 0x01), (byte)(packed[at] + 1), (byte)(packed[at] ^ 0x80) })
            {
                if (change == packed[at])
                    continue;
                byte[] changed = [.. packed];
                changed[at] = change;
                var problems = new List<QueenDiagnostic>();
                var (document, _) = QueenBinary.Read(changed, "x.qbin", _ => profile, problems);
                if (document is null)
                {
                    refused++;
                    Assert.All(problems, p => Assert.Contains(p.Code, new[] { "QN160", "QN161" }));
                    Assert.NotEmpty(problems);
                }
                else
                {
                    read++;
                    _ = QueenBinary.Text(document);
                    QueenBinary.Write(document, profile, ".", [], self);
                }
            }
        }
        Assert.True(read > 0 && refused > 0, $"{read} read, {refused} refused");
    }

    // ── as text again ──

    [Fact]
    public void A_document_is_written_as_queen_text()
    {
        var document = Parse("chunk MAIN:\n   mode: fast,\n   level: 3,\n   data: hex\"00ff10\"\nchunk EMPTY:\nchunk FREE:\n   list: [a, \"b, c\", [1, v2]]\n");
        Assert.Equal("queen 1.0;\n\nchunk MAIN:\n   mode: fast,\n   level: 3,\n   data: b64\"AP8Q\"\n\nchunk EMPTY:\n\nchunk FREE:\n   list: [a, \"b, c\", [1, v2]]\n", QueenBinary.Text(document));
        var other = QueenParser.Parse("queen 3.1;\n", "x.queen", [])!;
        Assert.Equal("queen 3.1;\n", QueenBinary.Text(other));
    }

    /// <summary>The text of <paramref name="value"/> as the one entry of a document, and what that text reads as.</summary>
    private static (string Written, string Read) Again(QueenValue value)
    {
        var document = new QueenDocument("x.queen", new QueenVersion([1, 0], 1, 1), [new QueenChunk("A", [new QueenEntry("x", value, 1, 1), new QueenEntry("after", new QueenBool(true, 1, 1), 1, 1)], 1, 1)]);
        string text = QueenBinary.Text(document);
        var problems = new List<QueenDiagnostic>();
        var read = QueenParser.Parse(text, "x.queen", problems);
        Assert.True(problems.Count == 0, $"{string.Join("; ", problems)}\n{text}");
        Assert.True(read!.Chunks.Single().Entries.Select(e => e.Key).SequenceEqual(["x", "after"]), text);
        string line = text.Split('\n').Single(l => l.StartsWith("   x: ", StringComparison.Ordinal));
        return (line["   x: ".Length..].TrimEnd(','), Shape(read.Chunks.Single()["x"]!.Value));
    }

    [Fact]
    public void Text_is_quoted_when_it_would_read_as_something_else()
    {
        Assert.Equal(("two words", "text<two words>"), Again(new QueenText("two words", 1, 1)));
        Assert.Equal(("src/*.ant", "text<src/*.ant>"), Again(new QueenText("src/*.ant", 1, 1)));
        Assert.Equal(("it's", "text<it's>"), Again(new QueenText("it's", 1, 1)));
        foreach (string text in new[] { "true", "false", "12", "-1.5", "v1.0", "name", "Color.Red", "", " padded", "padded ", "a, b", "https://antril.org", "x // y", "pre$[x]", "[a", "@file", "b64\"AA==\"", "hex\"00\"", "\"quoted\"", "'single'", "say \"hi\", you" })
        {
            var (written, read) = Again(new QueenText(text, 1, 1));
            Assert.Equal($"\"{text.Replace("\"", "\\\"")}\"", written);
            Assert.Equal($"text<{text}>", read);
        }
    }

    [Fact]
    public void Every_other_kind_is_written_as_it_reads()
    {
        Assert.Equal(("1.50", "number<1.50|1.50>"), Again(new QueenNumber(1.5m, "1.50", 1, 1)));
        Assert.Equal(("true", "bool<True>"), Again(new QueenBool(true, 1, 1)));
        Assert.Equal(("v1.0.42", "version<1.0.42>"), Again(new QueenVersion([1, 0, 42], 1, 1)));
        Assert.Equal(("Color.Red", "name<Color.Red>"), Again(new QueenIdentifier("Color.Red", 1, 1)));
        Assert.Equal(("b64\"AQL/\"", "bytes<|0102FF>"), Again(new QueenBytes([1, 2, 0xFF], null, 1, 1)));
        Assert.Equal(("b64\"\"", "bytes<|>"), Again(new QueenBytes([], null, 1, 1)));
        Assert.Equal(("[]", "[]"), Again(new QueenList([], 1, 1)));
        Assert.Equal(("[a, \"true\", [\"b, c\"], b64\"AQ==\"]", "[name<a>, text<true>, [text<b, c>], bytes<|01>]"),
            Again(new QueenList([new QueenIdentifier("a", 1, 1), new QueenText("true", 1, 1), new QueenList([new QueenText("b, c", 1, 1)], 1, 1), new QueenBytes([1], null, 1, 1)], 1, 1)));
        Assert.Equal(("lib$[Name()]", "template<lib$[Name()]>"), Again(new QueenTemplate(["lib", new QueenExpression("Name()", 1, 1)], 1, 1)));
    }

    [Fact]
    public void Text_with_a_block_comment_opener_reads_back_as_it_was()
    {
        Assert.Equal("text<a /* b>", Again(new QueenText("a /* b", 1, 1)).Read);
    }

    [Fact]
    public void Text_with_a_bracket_in_a_list_reads_back_as_it_was()
    {
        Assert.Equal("[text<a]b>, name<c>]", Again(new QueenList([new QueenText("a]b", 1, 1), new QueenIdentifier("c", 1, 1)], 1, 1)).Read);
    }

    [Theory]
    [InlineData("one\ntwo")]
    [InlineData("one\r\ntwo")]
    public void Text_with_a_line_break_is_refused_instead_of_truncated(string value)
    {
        Assert.Contains("line break", Assert.Throws<FormatException>(() => Again(new QueenText(value, 1, 1))).Message);
    }
}
