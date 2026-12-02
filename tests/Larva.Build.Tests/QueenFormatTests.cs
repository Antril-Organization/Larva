namespace Larva.Build.Tests;

/// <summary>
/// The text of a <c>.queen</c> file as a contract: every kind of value the parser reads, and every problem it reports
/// (QN001 to QN018) with its exact message and position, and what is still read after it.
/// </summary>
public sealed class QueenFormatTests
{
    private static QueenDocument? Parse(string text, out List<QueenDiagnostic> diagnostics) =>
        QueenParser.Parse(text, "test.queen", diagnostics = []);

    /// <summary>The value of <c>x</c> in a one-chunk file whose entry line is <paramref name="entry"/>, read without problems.</summary>
    private static QueenValue Value(string entry)
    {
        var document = Parse($"queen 1.0;\nchunk P:\n{entry}\n", out var diagnostics);
        Told.Exactly(diagnostics);
        return document!.Chunks.Single()["x"]!.Value;
    }

    // ── the header ──

    [Fact]
    public void A_file_that_does_not_start_with_queen_is_not_read()
    {
        Assert.Null(Parse("chunk PROJ:\n name: A", out var diagnostics));
        Told.Exactly(diagnostics, "QN001 1:1 a .queen file starts with `queen <version>;` (as in `queen 1.0;`)");

        Assert.Null(Parse("", out diagnostics));
        Told.Exactly(diagnostics, "QN001 1:1 a .queen file starts with `queen <version>;` (as in `queen 1.0;`)");

        // Reported where the first word is, past comments and blank lines.
        Assert.Null(Parse("// a comment\n\n  quen 1.0;", out diagnostics));
        Told.Exactly(diagnostics, "QN001 3:3 a .queen file starts with `queen <version>;` (as in `queen 1.0;`)");
    }

    [Fact]
    public void A_header_without_a_version_is_not_read()
    {
        Assert.Null(Parse("queen one;\nchunk P:\n x: 1", out var diagnostics));
        Told.Exactly(diagnostics, "QN002 1:7 `one` is not a format version (as in `1.0`)");

        Assert.Null(Parse("queen ;", out diagnostics));
        Told.Exactly(diagnostics, "QN002 1:7 `` is not a format version (as in `1.0`)");

        // A version's terms are u32: a negative one or one too large is not a version.
        Assert.Null(Parse("queen 1.4294967296;", out diagnostics));
        Told.Exactly(diagnostics, "QN002 1:7 `1.4294967296` is not a format version (as in `1.0`)");
    }

    [Fact]
    public void Another_format_version_is_reported_and_the_file_is_still_read()
    {
        var document = Parse("queen 2.1;\nchunk P:\n x: 1", out var diagnostics);
        Told.Exactly(diagnostics, "QN003 1:7 this compiler reads `queen 1.0`, not `queen 2.1`");
        Assert.Equal([2u, 1u], document!.FormatVersion.Terms);
        Assert.Equal((1, 7), (document.FormatVersion.Line, document.FormatVersion.Column));
        Assert.IsType<QueenNumber>(document.Chunks.Single()["x"]!.Value);

        // `1.0.0` is not `1.0` as written.
        Parse("queen 1.0.0;", out diagnostics);
        Told.Exactly(diagnostics, "QN003 1:7 this compiler reads `queen 1.0`, not `queen 1.0.0`");
    }

    [Fact]
    public void A_header_without_its_semicolon_is_reported_and_the_file_is_still_read()
    {
        var document = Parse("queen 1.0\nchunk P:\n x: 1", out var diagnostics);
        Told.Exactly(diagnostics, "QN004 1:10 expected `;` after the format version");
        Assert.Equal("P", document!.Chunks.Single().Name);
    }

    [Fact]
    public void A_header_alone_is_an_empty_document()
    {
        var document = Parse("queen 1.0;", out var diagnostics);
        Told.Exactly(diagnostics);
        Assert.Empty(document!.Chunks);
        Assert.Equal("test.queen", document.File);
        Assert.Equal("v1.0", document.FormatVersion.Display);
    }

    // ── chunks ──

    [Fact]
    public void What_is_not_a_chunk_is_reported_and_its_line_skipped()
    {
        var document = Parse("queen 1.0;\nname: A, more: B\nchunk P:\n x: 1", out var diagnostics);
        Told.Exactly(diagnostics, "QN005 2:1 expected `chunk NAME:`, found `name`");
        Assert.Equal(["x"], document!.Chunks.Single().Entries.Select(e => e.Key));

        // Not a word: the character found.
        document = Parse("queen 1.0;\n  = 3\nchunk P:\n x: 1", out diagnostics);
        Told.Exactly(diagnostics, "QN005 2:3 expected `chunk NAME:`, found `=`");
        Assert.Single(document!.Chunks);
    }

    [Fact]
    public void A_chunk_without_a_name_is_reported_and_its_entries_are_still_read()
    {
        var document = Parse("queen 1.0;\nchunk :\n x: 1", out var diagnostics);
        Told.Exactly(diagnostics, "QN006 2:7 a chunk has a name: `chunk NAME:`");
        var chunk = document!.Chunks.Single();
        Assert.Equal("", chunk.Name);
        Assert.Equal(["x"], chunk.Entries.Select(e => e.Key));
    }

    [Fact]
    public void A_chunk_without_its_colon_is_reported_and_its_entries_are_still_read()
    {
        var document = Parse("queen 1.0;\nchunk PROJ\n name: A", out var diagnostics);
        Told.Exactly(diagnostics, "QN007 2:11 expected `:` after `chunk PROJ`");
        Assert.Equal("A", document!.Named("PROJ").Single()["name"]!.Value.Display);
    }

    [Fact]
    public void Chunks_and_entries_know_where_they_are_written()
    {
        var document = Parse("queen 1.0;\n\n  chunk   PROJ:\n     name:   Geo,  type: library\nchunk DEPS:\n", out var diagnostics);
        Told.Exactly(diagnostics);
        var proj = document!.Named("PROJ").Single();
        Assert.Equal((3, 3), (proj.Line, proj.Column));
        Assert.Equal((3, 11), (proj.NameLine, proj.NameColumn));
        var name = proj["name"]!;
        Assert.Equal((4, 6), (name.Line, name.Column));
        Assert.Equal((4, 14), (name.Value.Line, name.Value.Column));
        var type = proj["type"]!;
        Assert.Equal((4, 20), (type.Line, type.Column));
        Assert.Equal((4, 26), (type.Value.Line, type.Value.Column));
        Assert.Null(proj["missing"]);
        // A chunk with nothing in it is a chunk.
        Assert.Empty(document.Named("DEPS").Single().Entries);
        Assert.Empty(document.Named("OTHER"));
    }

    /// <summary>The parser keeps what is written twice: the file's profile says whether it may be (QN008, QN011).</summary>
    [Fact]
    public void Chunks_and_keys_written_twice_are_all_kept()
    {
        var document = Parse("queen 1.0;\nchunk A:\n x: 1,\n x: 2\nchunk A:\n x: 3", out var diagnostics);
        Told.Exactly(diagnostics);
        Assert.Equal(2, document!.Named("A").Count());
        Assert.Equal(["1", "2"], document.Chunks[0].Entries.Select(e => e.Value.Display));
        // The indexer gives the first.
        Assert.Equal("1", document.Chunks[0]["x"]!.Value.Display);
    }

    [Fact]
    public void Keys_take_letters_digits_dots_dashes_and_underscores()
    {
        var document = Parse("queen 1.0;\nchunk P:\n access.default: file,\n my-key_2: 1", out var diagnostics);
        Told.Exactly(diagnostics);
        Assert.Equal(["access.default", "my-key_2"], document!.Chunks.Single().Entries.Select(e => e.Key));
    }

    // ── entries ──

    [Fact]
    public void A_line_that_is_not_an_entry_is_reported_and_skipped()
    {
        var document = Parse("queen 1.0;\nchunk P:\n = 3, lost: 1\n ok: 1", out var diagnostics);
        Told.Exactly(diagnostics, "QN009 3:2 expected `key: value`, found `=`");
        Assert.Equal(["ok"], document!.Chunks.Single().Entries.Select(e => e.Key));
    }

    [Fact]
    public void A_key_without_its_colon_is_reported_and_its_line_skipped()
    {
        var document = Parse("queen 1.0;\nchunk P:\n name A\n ok: 1", out var diagnostics);
        Told.Exactly(diagnostics, "QN010 3:7 expected `:` after `name`");
        Assert.Equal(["ok"], document!.Chunks.Single().Entries.Select(e => e.Key));

        // At the end of the line, where the colon would be.
        Parse("queen 1.0;\nchunk P:\n name\n ok: 1", out diagnostics);
        Told.Exactly(diagnostics, "QN010 3:6 expected `:` after `name`");
    }

    [Fact]
    public void An_entry_without_a_value_is_reported_and_kept_as_empty_text()
    {
        var document = Parse("queen 1.0;\nchunk P:\n name:\n ok: 1", out var diagnostics);
        Told.Exactly(diagnostics, "QN016 3:7 an entry has a value");
        var chunk = document!.Chunks.Single();
        Assert.Equal(new QueenText("", 3, 7), chunk["name"]!.Value);
        Assert.Equal("1", chunk["ok"]!.Value.Display);

        Parse("queen 1.0;\nchunk P:\n name: , ok: 1", out diagnostics);
        Told.Exactly(diagnostics, "QN016 3:8 an entry has a value");
    }

    [Fact]
    public void An_entry_ends_at_a_comma_or_at_the_end_of_its_line()
    {
        var document = Parse("queen 1.0;\nchunk P:\n a: 1, b: two words, c: v2\n d: last", out var diagnostics);
        Told.Exactly(diagnostics);
        Assert.Equal(["1", "two words", "v2", "last"], document!.Chunks.Single().Entries.Select(e => e.Value.Display));
    }

    [Fact]
    public void Windows_line_endings_are_not_part_of_a_value()
    {
        var document = Parse("queen 1.0;\r\nchunk P:\r\n name: Geo\r\n text: two words\r\n quoted: \"q\"\r\n", out var diagnostics);
        Told.Exactly(diagnostics);
        var chunk = document!.Chunks.Single();
        Assert.Equal(new QueenIdentifier("Geo", 3, 8), chunk["name"]!.Value);
        Assert.Equal("two words", ((QueenText)chunk["text"]!.Value).Value);
        Assert.Equal("q", ((QueenText)chunk["quoted"]!.Value).Value);
    }

    // ── comments ──

    [Fact]
    public void Comments_start_a_line_or_follow_a_space()
    {
        var document = Parse("""
            // before the header
            queen 1.0; // after it
            /* a block
               over lines */
            chunk P: // the chunk
               a: 1 // one
               b: two /* inline */
               // between entries
               url: https://antril.org/x
               glob: Tests/*.ant
               c: 3
            """, out var diagnostics);
        Told.Exactly(diagnostics);
        var chunk = document!.Chunks.Single();
        Assert.Equal(["a", "b", "url", "glob", "c"], chunk.Entries.Select(e => e.Key));
        Assert.Equal(["1", "two", "https://antril.org/x", "Tests/*.ant", "3"], chunk.Entries.Select(e => e.Value.Display));
    }

    [Fact]
    public void A_block_comment_left_open_runs_to_the_end_of_the_file()
    {
        var document = Parse("queen 1.0;\nchunk P:\n a: 1\n /* never closed\n b: 2", out var diagnostics);
        Told.Exactly(diagnostics);
        Assert.Equal(["a"], document!.Chunks.Single().Entries.Select(e => e.Key));
    }

    // ── scalar values ──

    [Fact]
    public void Unquoted_text_is_classified_by_how_it_reads()
    {
        Assert.Equal(new QueenBool(true, 3, 5), Value(" x: true"));
        Assert.Equal(new QueenBool(false, 3, 5), Value(" x: false"));
        Assert.Equal(new QueenNumber(2m, "2", 3, 5), Value(" x: 2"));
        Assert.Equal(new QueenNumber(-3m, "-3", 3, 5), Value(" x: -3"));
        Assert.Equal(new QueenNumber(2m, "+2", 3, 5), Value(" x: +2"));
        Assert.Equal(new QueenNumber(1.50m, "1.50", 3, 5), Value(" x: 1.50"));
        Assert.Equal(new QueenIdentifier("exe", 3, 5), Value(" x: exe"));
        Assert.Equal(new QueenIdentifier("My.Name_2", 3, 5), Value(" x: My.Name_2"));
        Assert.Equal(new QueenIdentifier("_x", 3, 5), Value(" x: _x"));
        Assert.Equal(new QueenText("two words", 3, 5), Value(" x: two words"));
        Assert.Equal(new QueenText("9lives", 3, 5), Value(" x: 9lives"));
        Assert.Equal(new QueenText("a..b", 3, 5), Value(" x: a..b"));
        Assert.Equal(new QueenText("1e5", 3, 5), Value(" x: 1e5"));
        Assert.Equal(new QueenText(".", 3, 5), Value(" x: ."));
        Assert.Equal(new QueenText("-", 3, 5), Value(" x: -"));
        Assert.Equal(new QueenText("Acme/Json@^1.2", 3, 5), Value(" x: Acme/Json@^1.2"));
        // Classified the same way wherever it is asked.
        Assert.Equal(new QueenBool(true, 7, 9), QueenParser.Classify("true", 7, 9));
        Assert.Equal(new QueenIdentifier("True", 0, 0), QueenParser.Classify("True", 0, 0));
    }

    [Fact]
    public void Numbers_say_whether_they_are_whole()
    {
        Assert.True(((QueenNumber)Value(" x: 3")).IsInteger);
        Assert.True(((QueenNumber)Value(" x: 3.0")).IsInteger);
        Assert.False(((QueenNumber)Value(" x: 3.5")).IsInteger);
        // Shown as written.
        Assert.Equal("3.0", Value(" x: 3.0").Display);
    }

    [Fact]
    public void A_version_is_v_and_u32_terms()
    {
        Assert.Equal([1u, 0u, 42u], ((QueenVersion)Value(" x: v1.0.42")).Terms);
        Assert.Equal([2u], ((QueenVersion)Value(" x: V2")).Terms);
        Assert.Equal("v2.3.11.4", Value(" x: v2.3.11.4").Display);
        Assert.Equal([4294967295u], ((QueenVersion)Value(" x: v4294967295")).Terms);
        // Not versions: a term over u32 (a name), a term that is not a number (a name), an empty term (text), `v` alone.
        Assert.Equal(new QueenIdentifier("v4294967296", 3, 5), Value(" x: v4294967296"));
        Assert.Equal(new QueenIdentifier("v1.x", 3, 5), Value(" x: v1.x"));
        Assert.Equal(new QueenText("v1..2", 3, 5), Value(" x: v1..2"));
        Assert.Equal(new QueenIdentifier("v", 3, 5), Value(" x: v"));
        Assert.Equal(new QueenIdentifier("version", 3, 5), Value(" x: version"));
    }

    [Fact]
    public void Quoted_text_keeps_commas_comments_and_what_would_read_as_something_else()
    {
        Assert.Equal(new QueenText("a, b // c", 3, 5), Value(" x: \"a, b // c\""));
        Assert.Equal(new QueenText("true", 3, 5), Value(" x: \"true\""));
        Assert.Equal(new QueenText("12", 3, 5), Value(" x: '12'"));
        Assert.Equal(new QueenText("", 3, 5), Value(" x: \"\""));
        Assert.Equal(new QueenText("  spaced  ", 3, 5), Value(" x: \"  spaced  \""));
        // The other quote is text; the quote itself is written with a backslash; another backslash is itself.
        Assert.Equal(new QueenText("it's", 3, 5), Value(" x: \"it's\""));
        Assert.Equal(new QueenText("say \"hi\"", 3, 5), Value(" x: \"say \\\"hi\\\"\""));
        Assert.Equal(new QueenText("it's", 3, 5), Value(" x: 'it\\'s'"));
        Assert.Equal(new QueenText("C:\\dir\\file", 3, 5), Value(" x: \"C:\\dir\\file\""));
    }

    [Fact]
    public void Quoted_text_closes_on_its_line()
    {
        var document = Parse("queen 1.0;\nchunk P:\n name: \"abc\n ok: 1", out var diagnostics);
        Told.Exactly(diagnostics, "QN014 3:8 text that opens with \" closes with it on the same line");
        var chunk = document!.Chunks.Single();
        Assert.Equal(new QueenText("abc", 3, 8), chunk["name"]!.Value);
        Assert.Equal("1", chunk["ok"]!.Value.Display);

        Parse("queen 1.0;\nchunk P:\n name: 'abc", out diagnostics);
        Told.Exactly(diagnostics, "QN014 3:8 text that opens with ' closes with it on the same line");

        // A quote written with a backslash does not close it.
        Parse("queen 1.0;\nchunk P:\n name: \"abc\\\"", out diagnostics);
        Told.Exactly(diagnostics, "QN014 3:8 text that opens with \" closes with it on the same line");
    }

    // ── bytes ──

    [Fact]
    public void Bytes_are_written_as_base64_as_hexadecimal_or_as_a_file()
    {
        var b64 = (QueenBytes)Value(" x: b64\"aGk=\"");
        Assert.Equal([104, 105], b64.Data);
        Assert.Null(b64.File);
        Assert.Equal((3, 5), (b64.Line, b64.Column));
        Assert.Equal("b64\"aGk=\"", b64.Display);

        // Spaces inside are not part of the bytes.
        Assert.Equal([0x00, 0xFF, 0x10], ((QueenBytes)Value(" x: hex\"00 ff 10\"")).Data);
        Assert.Equal([0x89, 0x50], ((QueenBytes)Value(" x: hex\"8950\"")).Data);
        Assert.Equal([], ((QueenBytes)Value(" x: hex\"\"")).Data!);
        Assert.Equal("b64\"\"", Value(" x: b64\"\"").Display);

        var file = (QueenBytes)Value(" x: @assets\\logo.png");
        Assert.Null(file.Data);
        Assert.Equal("assets/logo.png", file.File);
        Assert.Equal("@assets/logo.png", file.Display);

        // `@` alone, and words that only start like bytes, are text and names.
        Assert.Equal(new QueenText("@", 3, 5), Value(" x: @"));
        Assert.Equal(new QueenIdentifier("hexagon", 3, 5), Value(" x: hexagon"));
        Assert.Equal(new QueenIdentifier("b64", 3, 5), Value(" x: b64"));
    }

    [Fact]
    public void Bytes_that_are_not_base64_or_hexadecimal_are_reported_and_empty()
    {
        var document = Parse("queen 1.0;\nchunk P:\n k: hex\"0g\"\n ok: 1", out var diagnostics);
        Told.Exactly(diagnostics, "QN018 3:5 `hex\"…\"` is two hexadecimal digits a byte (`hex\"89504e47\"`)");
        Assert.Equal([], ((QueenBytes)document!.Chunks.Single()["k"]!.Value).Data!);
        Assert.Equal("1", document.Chunks.Single()["ok"]!.Value.Display);

        // An odd number of digits.
        Parse("queen 1.0;\nchunk P:\n k: hex\"abc\"", out diagnostics);
        Told.Exactly(diagnostics, "QN018 3:5 `hex\"…\"` is two hexadecimal digits a byte (`hex\"89504e47\"`)");

        Parse("queen 1.0;\nchunk P:\n   k: b64\"***\"", out diagnostics);
        Told.Exactly(diagnostics, "QN018 3:7 `b64\"…\"` is base64 (`b64\"iVBORw0K\"`)");
    }

    [Fact]
    public void Bytes_close_on_their_line()
    {
        var document = Parse("queen 1.0;\nchunk P:\n k: hex\"00ff\n ok: 1", out var diagnostics);
        Told.Exactly(diagnostics, "QN014 3:5 bytes that open with `\"` close with it on the same line");
        // What was written before the end of the line is still read.
        Assert.Equal([0x00, 0xFF], ((QueenBytes)document!.Chunks.Single()["k"]!.Value).Data!);
        Assert.Equal("1", document.Chunks.Single()["ok"]!.Value.Display);
    }

    [Fact]
    public void Bytes_are_equal_when_their_bytes_or_their_file_are()
    {
        var one = new QueenBytes([1, 2, 3], null, 1, 1);
        var same = new QueenBytes([1, 2, 3], null, 1, 1);
        Assert.True(one.Equals(same));
        Assert.Equal(one.GetHashCode(), same.GetHashCode());
        Assert.False(one.Equals(new QueenBytes([1, 2, 4], null, 1, 1)));
        Assert.False(one.Equals(new QueenBytes([1, 2], null, 1, 1)));
        Assert.False(one.Equals(null));
        Assert.True(new QueenBytes(null, "a.png", 1, 1).Equals(new QueenBytes(null, "a.png", 9, 9)));
        Assert.False(new QueenBytes(null, "a.png", 1, 1).Equals(new QueenBytes(null, "b.png", 1, 1)));
        // No bytes written and no bytes at all are the same.
        Assert.True(new QueenBytes(null, null, 1, 1).Equals(new QueenBytes([], null, 1, 1)));
    }

    [Fact]
    public void Bytes_load_what_is_written_or_their_file()
    {
        string folder = TestEnvironment.TempFolder("queen-bytes");
        try
        {
            File.WriteAllBytes(Path.Combine(folder, "logo.bin"), [9, 8, 7]);
            Assert.Equal([1, 2], new QueenBytes([1, 2], null, 1, 1).Load(folder));
            Assert.Equal([9, 8, 7], new QueenBytes(null, "logo.bin", 1, 1).Load(folder));
            // A file that is not there, a folder, or a name no file can have: no bytes, not an exception.
            Assert.Null(new QueenBytes(null, "missing.bin", 1, 1).Load(folder));
            Assert.Null(new QueenBytes(null, ".", 1, 1).Load(folder));
            Assert.Null(new QueenBytes(null, "a\0b", 1, 1).Load(folder));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // ── lists ──

    [Fact]
    public void Lists_hold_values_of_any_kind_over_any_number_of_lines()
    {
        var list = (QueenList)Value(" x: [one, two words, v2, 3, true, \"a, b\", hex\"ff\", @f.bin,\n      // a comment inside\n      [in, [deep]],\n     ]");
        Assert.Equal((3, 5), (list.Line, list.Column));
        Assert.Collection(list.Items,
            i => Assert.Equal(new QueenIdentifier("one", 3, 6), i),
            i => Assert.Equal(new QueenText("two words", 3, 11), i),
            i => Assert.IsType<QueenVersion>(i),
            i => Assert.Equal(new QueenNumber(3m, "3", 3, 26), i),
            i => Assert.IsType<QueenBool>(i),
            i => Assert.Equal("a, b", ((QueenText)i).Value),
            i => Assert.Equal([0xFF], ((QueenBytes)i).Data),
            i => Assert.Equal("f.bin", ((QueenBytes)i).File),
            i => Assert.Equal("[in, [deep]]", i.Display));
        Assert.Equal("[one, two words, v2, 3, true, a, b, b64\"/w==\", @f.bin, [in, [deep]]]", list.Display);
    }

    [Fact]
    public void An_empty_list_and_a_trailing_comma_are_read()
    {
        Assert.Empty(((QueenList)Value(" x: []")).Items);
        Assert.Empty(((QueenList)Value(" x: [  \n ]")).Items);
        Assert.Equal(2, ((QueenList)Value(" x: [a, b,]")).Items.Length);
        Assert.Equal("[]", Value(" x: []").Display);
    }

    [Fact]
    public void An_entry_after_a_list_needs_no_comma()
    {
        var document = Parse("queen 1.0;\nchunk P:\n a: [1, 2]\n b: [3], c: 4", out var diagnostics);
        Told.Exactly(diagnostics);
        Assert.Equal(["[1, 2]", "[3]", "4"], document!.Chunks.Single().Entries.Select(e => e.Value.Display));
    }

    [Fact]
    public void A_list_left_open_is_reported_where_it_opens_and_keeps_its_items()
    {
        // After an item.
        var document = Parse("queen 1.0;\nchunk P:\n tags: [a, b", out var diagnostics);
        Told.Exactly(diagnostics, "QN012 3:8 a list closes with `]`");
        Assert.Equal("[a, b]", document!.Chunks.Single()["tags"]!.Value.Display);

        // After a comma.
        document = Parse("queen 1.0;\nchunk P:\n tags: [a,\n", out diagnostics);
        Told.Exactly(diagnostics, "QN012 3:8 a list closes with `]`");
        Assert.Equal("[a]", document!.Chunks.Single()["tags"]!.Value.Display);

        // Right after it opens.
        document = Parse("queen 1.0;\nchunk P:\n tags: [", out diagnostics);
        Told.Exactly(diagnostics, "QN012 3:8 a list closes with `]`");
        Assert.Equal("[]", document!.Chunks.Single()["tags"]!.Value.Display);

        // An inner list: both are open.
        Parse("queen 1.0;\nchunk P:\n tags: [a, [b", out diagnostics);
        Told.Exactly(diagnostics, "QN012 3:12 a list closes with `]`", "QN012 3:8 a list closes with `]`");
    }

    [Fact]
    public void List_items_without_a_comma_between_them_are_reported()
    {
        var document = Parse("queen 1.0;\nchunk P:\n tags: [\"a\" \"b\"]\n ok: 1", out var diagnostics);
        // The list ends at the item that has no comma before it; the rest of its line is not an entry.
        Told.Exactly(diagnostics,
            "QN013 3:13 list items are separated by `,`",
            "QN009 3:13 expected `key: value`, found `\"`");
        var chunk = document!.Chunks.Single();
        Assert.Equal("[a]", chunk["tags"]!.Value.Display);
        Assert.Equal("1", chunk["ok"]!.Value.Display);
    }

    [Fact]
    public void A_list_nested_too_deep_is_skipped_whole_even_with_brackets_in_quotes()
    {
        string open = new('[', QueenParser.MaxListDepth + 1), close = new(']', QueenParser.MaxListDepth + 1);
        var document = Parse($"queen 1.0;\nchunk P:\n tags: {open}\"]]]\", 'x[' {close},\n ok: 1", out var diagnostics);
        // Reported at the list one level too deep.
        Told.Exactly(diagnostics, $"QN017 3:{8 + QueenParser.MaxListDepth} lists nest more than 32 deep");
        var chunk = document!.Chunks.Single();
        Assert.Equal(["tags", "ok"], chunk.Entries.Select(e => e.Key));
        Assert.Equal("1", chunk["ok"]!.Value.Display);
    }

    // ── $[…] ──

    [Fact]
    public void A_template_is_its_text_and_its_expressions_in_order()
    {
        var template = (QueenTemplate)Value(" x:   lib$[Name()]-v$[1 + 1].0  ");
        Assert.Equal((3, 7), (template.Line, template.Column));
        Assert.Collection(template.Parts,
            p => Assert.Equal("lib", p),
            p => Assert.Equal(new QueenExpression("Name()", 3, 10), p),
            p => Assert.Equal("-v", p),
            p => Assert.Equal(new QueenExpression("1 + 1", 3, 21), p),
            p => Assert.Equal(".0", p));
        Assert.Equal(["Name()", "1 + 1"], template.Expressions.Select(e => e.Source));
        Assert.Equal("lib$[Name()]-v$[1 + 1].0", template.Display);

        // Alone: one part, its source trimmed.
        var alone = (QueenTemplate)Value(" x: $[  Version()  ]");
        Assert.Equal(new object[] { new QueenExpression("Version()", 3, 5) }, alone.Parts);
        Assert.Equal("$[Version()]", alone.Display);
    }

    [Fact]
    public void An_expression_may_hold_brackets_quotes_commas_and_line_breaks()
    {
        Assert.Equal("a[0] + b[i[1]]", ((QueenTemplate)Value(" x: $[a[0] + b[i[1]]]")).Expressions.Single().Source);
        // A `]` in a string does not close it; a quote written with a backslash does not close the string.
        Assert.Equal("f(\"]\")", ((QueenTemplate)Value(" x: $[f(\"]\")]")).Expressions.Single().Source);
        Assert.Equal("f(']')", ((QueenTemplate)Value(" x: $[f(']')]")).Expressions.Single().Source);
        Assert.Equal("f(\"a\\\"]\")", ((QueenTemplate)Value(" x: $[f(\"a\\\"]\")]")).Expressions.Single().Source);
        Assert.Equal("Max(1, 2)", ((QueenTemplate)Value(" x: $[Max(1, 2)]")).Expressions.Single().Source);
        Assert.Equal("1 +\n 2", ((QueenTemplate)Value(" x: $[1 +\n 2]")).Expressions.Single().Source);

        // In a list, each item its own template.
        var list = (QueenList)Value(" x: [$[a[0]], pre$[b]]");
        Assert.Equal(["$[a[0]]", "pre$[b]"], list.Items.Select(i => i.Display));
        Assert.All(list.Items, i => Assert.IsType<QueenTemplate>(i));
    }

    [Fact]
    public void An_expression_left_open_is_reported_where_it_opens()
    {
        var document = Parse("queen 1.0;\nchunk P:\n v: a$[1 + (2\n ok: 1", out var diagnostics);
        Told.Exactly(diagnostics, "QN015 3:6 `$[` closes with `]`");
        // It ran to the end of the file: what followed is its source.
        var template = (QueenTemplate)document!.Chunks.Single().Entries.Single().Value;
        Assert.Equal("1 + (2\n ok: 1", template.Expressions.Single().Source);

        // A string left open inside it hides the `]`.
        Parse("queen 1.0;\nchunk P:\n v: $[\"open]", out diagnostics);
        Told.Exactly(diagnostics, "QN015 3:5 `$[` closes with `]`");
    }

    // ── diagnostics ──

    [Fact]
    public void A_diagnostic_reads_as_file_position_severity_code_and_message()
    {
        Assert.Equal("a/b.queen(3,7): error QN016: an entry has a value", new QueenDiagnostic("QN016", "an entry has a value", "a/b.queen", 3, 7).ToString());
        Assert.Equal("b.queen(1,2): warning QN121: x", new QueenDiagnostic("QN121", "x", "b.queen", 1, 2, IsError: false).ToString());
        Assert.True(new QueenDiagnostic("QN016", "m", "f", 1, 1).IsError);
    }

    [Fact]
    public void Every_problem_names_the_file_it_was_read_as()
    {
        var diagnostics = new List<QueenDiagnostic>();
        QueenParser.Parse("queen 1.0\nchunk :\n = 1\n k\n v: [\"a\" \"b\"", "some/where.queen", diagnostics);
        Assert.NotEmpty(diagnostics);
        Assert.All(diagnostics, d => Assert.Equal("some/where.queen", d.File));
        Assert.All(diagnostics, d => Assert.True(d.IsError));
    }
}
