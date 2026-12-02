using Larva.Build.Profiles;

namespace Larva.Build.Tests;

/// <summary>
/// The text of a <c>template.tqueen</c> as a contract: every declaration, type, modifier and condition the parser reads,
/// and every problem it reports (TQ001 to TQ030) with its exact message and position, and what is kept after it.
/// </summary>
public sealed class ProfileParserTests
{
    private const string Header = "tqueen 1.0;\nprofile shop: \"A shop\"\n";

    private static QueenProfile? Read(string text, out List<QueenDiagnostic> problems, Func<string, QueenProfile?>? resolve = null) =>
        ProfileParser.Parse(text, "shop/template.tqueen", "shop", problems = [], resolve);

    /// <summary>The profile of <see cref="Header"/> and <paramref name="body"/> (which starts at line 3), and its problems.</summary>
    private static QueenProfile Body(string body, out List<QueenDiagnostic> problems) => Read(Header + body, out problems)!;

    /// <summary>The key <c>k</c> declared by <paramref name="line"/> (line 4, in chunk SHOP), read without problems.</summary>
    private static KeySpec Key(string line)
    {
        var profile = Body("chunk SHOP:\n   other: TEXT\n" + line + "\n", out var problems);
        Told.Exactly(problems);
        return profile.Chunk("SHOP")!.Key("k")!;
    }

    // ── the header and the profile line ──

    [Fact]
    public void A_template_that_does_not_start_with_tqueen_is_not_read()
    {
        Assert.Null(Read("queen 1.0;\nprofile shop: \"x\"", out var problems));
        Told.Exactly(problems, "TQ001 1:1 a .tqueen file starts with `tqueen <version>;` (as in `tqueen 1.0;`)");

        // The word alone, with no version.
        Assert.Null(Read("tqueen", out problems));
        Told.Exactly(problems, "TQ001 1:1 a .tqueen file starts with `tqueen <version>;` (as in `tqueen 1.0;`)");

        // Reported at the first line that says something.
        Assert.Null(Read("\n// a comment\nprofile shop: \"x\"", out problems));
        Told.Exactly(problems, "TQ001 3:1 a .tqueen file starts with `tqueen <version>;` (as in `tqueen 1.0;`)");
    }

    [Fact]
    public void An_empty_template_is_not_read()
    {
        Assert.Null(Read("", out var problems));
        Assert.Equal("TQ001", Assert.Single(problems).Code);
    }

    [Fact]
    public void Another_template_version_is_reported_and_the_template_is_still_read()
    {
        var profile = Read("\n\n  tqueen 2.0;\nprofile shop: \"A shop\"\nchunk SHOP:\n   size: INT\n", out var problems);
        Told.Exactly(problems, "TQ002 3:10 this larva reads `tqueen 1.0`, not `tqueen 2.0`");
        Assert.Equal("A shop", profile!.Description);
        Assert.NotNull(profile.Chunk("SHOP")!.Key("size"));
    }

    [Fact]
    public void A_profile_is_its_name_its_description_and_where_it_was_read()
    {
        var profile = Body("", out var problems);
        Told.Exactly(problems);
        Assert.Equal("shop", profile.Name);
        Assert.Equal("A shop", profile.Description);
        Assert.Equal("shop/template.tqueen", profile.File);
        Assert.Null(profile.Base);
        Assert.False(profile.OpenChunks);
        Assert.False(profile.AllowsOtherChunks);
        Assert.Empty(profile.Chunks);
        Assert.Empty(profile.Rules);
        Assert.True(profile.Is("shop"));
        Assert.False(profile.Is("project"));
    }

    [Fact]
    public void A_template_that_does_not_say_what_it_is_is_reported()
    {
        var profile = Read("tqueen 1.0;\nchunk SHOP:\n   size: INT\n", out var problems);
        Told.Exactly(problems, "TQ008 1:1 a profile says what it is: `profile shop: \"…\"`");
        Assert.Equal("", profile!.Description);
        Assert.NotNull(profile.Chunk("SHOP"));
    }

    [Fact]
    public void A_profile_is_named_after_its_folder()
    {
        var profile = Read("tqueen 1.0;\nprofile store: \"A store\"\n", out var problems);
        Told.Exactly(problems, "TQ003 2:9 the profile is named after its folder: `profile shop`, not `store`");
        // The folder's name is the profile's.
        Assert.Equal("shop", profile!.Name);
        Assert.Equal("A store", profile.Description);
    }

    [Fact]
    public void A_profile_line_may_leave_out_its_name_or_its_description()
    {
        var profile = Read("tqueen 1.0;\nprofile: \"Only a description\"\n", out var problems);
        Told.Exactly(problems);
        Assert.Equal("Only a description", profile!.Description);

        profile = Read("tqueen 1.0;\nprofile shop\n", out problems);
        Told.Exactly(problems);
        Assert.Equal("", profile!.Description);
    }

    [Fact]
    public void A_profile_extends_the_one_its_place_resolves()
    {
        var common = ProfileParser.Parse("tqueen 1.0;\nprofile common: \"Shared\"\nopen chunks\nchunk INFO:\n   owner: TEXT\nchunk SHOP:\n   old: TEXT\nrules:\n   warning when INFO.owner == nobody: \"an owner, please\"\n",
            "common/template.tqueen", "common", []);
        var asked = new List<string>();
        var profile = Read("tqueen 1.0;\nprofile shop extends common: \"A shop\"\nchunk SHOP:\n   size: INT\nrules:\n   error when SHOP.size == 0: \"no shop is that small\"\n", out var problems,
            name => { asked.Add(name); return name == "common" ? common : null; });
        Told.Exactly(problems);
        Assert.Equal(["common"], asked);
        Assert.Same(common, profile!.Base);
        Assert.True(profile.Is("common"));
        // The base's chunks first; one declared again replaces the base's.
        Assert.Equal(["INFO", "SHOP"], profile.Chunks.Select(c => c.Name));
        Assert.Equal(["size"], profile.Chunk("SHOP")!.Keys.Select(k => k.Name));
        Assert.Equal(["owner"], profile.Chunk("INFO")!.Keys.Select(k => k.Name));
        Assert.Equal(["an owner, please", "no shop is that small"], profile.Rules.Select(r => r.Message));
        // Open because its base is.
        Assert.False(profile.OpenChunks);
        Assert.True(profile.AllowsOtherChunks);
    }

    [Fact]
    public void A_profile_that_extends_one_that_is_not_there_is_reported()
    {
        var profile = Read("tqueen 1.0;\nprofile shop extends base: \"A shop\"\n", out var problems);
        Told.Exactly(problems, "TQ004 2:22 no profile `base` to extend");
        Assert.Null(profile!.Base);
        Assert.Equal("A shop", profile.Description);

        // Itself is not asked for: a profile does not extend itself.
        bool asked = false;
        Read("tqueen 1.0;\nprofile shop extends shop: \"A shop\"\n", out problems, _ => { asked = true; return null; });
        Told.Exactly(problems, "TQ004 2:22 no profile `shop` to extend");
        Assert.False(asked);
    }

    [Fact]
    public void Open_chunks_allows_chunks_the_profile_does_not_declare()
    {
        Assert.True(Body("open chunks\n", out var problems).OpenChunks);
        Told.Exactly(problems);
        // `open` with anything else is not that declaration.
        Assert.False(Body("open everything\n", out problems).OpenChunks);
        Told.Exactly(problems, "TQ006 3:1 expected `profile`, `chunk NAME:` or `rules:`, found `open`");
    }

    [Fact]
    public void A_line_outside_a_chunk_that_declares_nothing_is_reported()
    {
        var profile = Body("name: TEXT\nchunk SHOP:\n   size: INT\n", out var problems);
        Told.Exactly(problems, "TQ006 3:1 expected `profile`, `chunk NAME:` or `rules:`, found `name`");
        Assert.Equal(["size"], profile.Chunk("SHOP")!.Keys.Select(k => k.Name));

        // A second `profile` line is not a declaration.
        Body("  profile shop: \"again\"\n", out problems);
        Told.Exactly(problems, "TQ006 3:3 expected `profile`, `chunk NAME:` or `rules:`, found `profile`");
    }

    [Fact]
    public void Comments_and_blank_lines_declare_nothing()
    {
        var profile = Body("// a comment\n\nchunk SHOP: // the shop\n   // its size\n   size: INT // a whole number\n   url: TEXT = \"https://antril.org\"\n", out var problems);
        Told.Exactly(problems);
        Assert.Equal(["size", "url"], profile.Chunk("SHOP")!.Keys.Select(k => k.Name));
        // `//` in quotes is not a comment (an address is written in quotes: its `:` is a symbol).
        Assert.Equal("https://antril.org", profile.Chunk("SHOP")!.Key("url")!.Default);
    }

    [Fact]
    public void Documentation_lines_describe_the_chunk_or_key_that_follows()
    {
        var profile = Body("/// The shop:\n///   what it sells.\nchunk SHOP:\n   /// Its size.\n   size: INT\n   plain: TEXT\n/// Lost: nothing follows.\n", out var problems);
        Told.Exactly(problems);
        var chunk = profile.Chunk("SHOP")!;
        Assert.Equal("The shop: what it sells.", chunk.Doc);
        Assert.Equal("Its size.", chunk.Key("size")!.Doc);
        Assert.Equal("", chunk.Key("plain")!.Doc);
    }

    // ── chunks ──

    [Fact]
    public void A_chunk_says_whether_it_is_required_repeated_or_open()
    {
        var profile = Body("chunk PLAIN:\nchunk ALL required many open:\nchunk NUMBERS open INT(0..9):\nchunk WORDS open [a, b] required:\nchunk A_1 open:\n", out var problems);
        Told.Exactly(problems);
        Assert.Equal(["PLAIN", "ALL", "NUMBERS", "WORDS", "A_1"], profile.OwnChunks.Select(c => c.Name));
        Assert.Equal([3, 4, 5, 6, 7], profile.OwnChunks.Select(c => c.Line));

        var plain = profile.Chunk("PLAIN")!;
        Assert.False(plain.Required || plain.Many || plain.Open);
        Assert.Equal(new PathType(PathKind.Any), plain.OtherKeys);
        Assert.Empty(plain.Keys);
        Assert.Null(plain.Key("anything"));

        var all = profile.Chunk("ALL")!;
        Assert.True(all.Required && all.Many && all.Open);
        // An open chunk's other keys are paths unless it says their type.
        Assert.Equal(new PathType(PathKind.Any), all.OtherKeys);
        Assert.Equal(new IntType(0, 9), profile.Chunk("NUMBERS")!.OtherKeys);
        var words = profile.Chunk("WORDS")!;
        Assert.Equal(["a", "b"], Assert.IsType<EnumType>(words.OtherKeys).Options);
        Assert.True(words.Open && words.Required);
    }

    [Fact]
    public void A_chunk_name_is_upper_case()
    {
        const string message = "a chunk is `chunk NAME:` (upper-case letters, digits and `_`)";
        var profile = Body("chunk shop:\n   size: INT\n", out var problems);
        // Its keys have no chunk to go to.
        Told.Exactly(problems, $"TQ010 3:1 {message}", "TQ006 4:4 expected `profile`, `chunk NAME:` or `rules:`, found `size`");
        Assert.Empty(profile.Chunks);

        Body("  chunk\n", out problems);
        Told.Exactly(problems, $"TQ010 3:3 {message}");
        Body("chunk 9LIVES:\n", out problems);
        Told.Exactly(problems, $"TQ010 3:1 {message}");
        Body("chunk Shop:\n", out problems);
        Told.Exactly(problems, $"TQ010 3:1 {message}");
        Body("chunk \"SHOP\":\n", out problems);
        Told.Exactly(problems, $"TQ010 3:1 {message}");
    }

    [Fact]
    public void A_chunk_takes_only_its_own_modifiers()
    {
        var profile = Body("chunk SHOP optional required:\n", out var problems);
        Told.Exactly(problems, "TQ011 3:12 a chunk takes `required`, `many` and `open`, not `optional`");
        // What it does take is still read.
        Assert.True(profile.Chunk("SHOP")!.Required);
    }

    [Fact]
    public void A_chunk_without_its_colon_is_reported_and_kept()
    {
        var profile = Body("chunk SHOP required\n   size: INT\n", out var problems);
        Told.Exactly(problems, "TQ012 3:12 expected `:` after `chunk SHOP`");
        Assert.True(profile.Chunk("SHOP")!.Required);
        Assert.NotNull(profile.Chunk("SHOP")!.Key("size"));

        Body("chunk SHOP\n", out problems);
        Told.Exactly(problems, "TQ012 3:7 expected `:` after `chunk SHOP`");
    }

    [Fact]
    public void A_chunk_declared_twice_is_reported()
    {
        var profile = Body("chunk SHOP:\n   size: INT\n  chunk SHOP:\n   name: TEXT\n", out var problems);
        Told.Exactly(problems, "TQ005 5:3 chunk `SHOP` is declared twice");
        // The first is the chunk.
        Assert.Equal(["size"], profile.Chunk("SHOP")!.Keys.Select(k => k.Name));
    }

    // ── keys ──

    [Fact]
    public void A_key_is_its_name_its_type_and_its_line()
    {
        var profile = Body("chunk SHOP:\n   name: TEXT\n   gc.collector: NAME\n   my-key_2: BOOL\n", out var problems);
        Told.Exactly(problems);
        var keys = profile.Chunk("SHOP")!.Keys;
        Assert.Equal(["name", "gc.collector", "my-key_2"], keys.Select(k => k.Name));
        Assert.Equal([4, 5, 6], keys.Select(k => k.Line));
        var name = keys[0];
        Assert.IsType<TextType>(name.Type);
        Assert.Null(name.Default);
        Assert.False(name.Required || name.Many);
        Assert.Null(name.OnlyWhen);
        Assert.Null(name.RequiredWhen);
        Assert.Null(name.Deprecated);
        Assert.Null(name.Example);
    }

    [Fact]
    public void A_line_in_a_chunk_that_is_not_a_key_is_reported()
    {
        const string message = "a key is `name: TYPE` (and its modifiers)";
        var profile = Body("chunk SHOP:\n   name TEXT\n   size: INT\n", out var problems);
        Told.Exactly(problems, $"TQ013 4:4 {message}");
        Assert.Equal(["size"], profile.Chunk("SHOP")!.Keys.Select(k => k.Name));

        Body("chunk SHOP:\n \"name\": TEXT\n", out problems);
        Told.Exactly(problems, $"TQ013 4:2 {message}");
        Body("chunk SHOP:\n   : TEXT\n", out problems);
        Told.Exactly(problems, $"TQ013 4:4 {message}");
        Body("chunk SHOP:\n   name\n", out problems);
        Told.Exactly(problems, $"TQ013 4:4 {message}");
    }

    [Fact]
    public void A_key_without_a_type_is_reported_and_not_kept()
    {
        var profile = Body("chunk SHOP:\n   name:\n", out var problems);
        Told.Exactly(problems, "TQ014 4:9 `name` has a type (`TEXT`, `[a, b]`, `INT(0..3)`…)");
        Assert.Empty(profile.Chunk("SHOP")!.Keys);
    }

    [Fact]
    public void A_key_declared_twice_is_reported_and_the_first_is_kept()
    {
        var profile = Body("chunk SHOP:\n   name: TEXT\n   name: INT\nchunk OTHER:\n   name: BOOL\n", out var problems);
        Told.Exactly(problems, "TQ007 5:4 `name` is declared twice in chunk `SHOP`");
        Assert.IsType<TextType>(profile.Chunk("SHOP")!.Keys.Single().Type);
        // Another chunk's key of the same name is another key.
        Assert.IsType<BoolType>(profile.Chunk("OTHER")!.Key("name")!.Type);
    }

    [Fact]
    public void A_key_takes_a_default_and_its_modifiers_in_any_order()
    {
        var key = Key("   k: [exe, tool] = exe  many required  deprecated \"use `other`\"  example \"tool\"");
        Assert.Equal("exe", key.Default);
        Assert.True(key.Required);
        Assert.True(key.Many);
        Assert.Equal("use `other`", key.Deprecated);
        Assert.Equal("tool", key.Example);

        // A word does for a message or an example; a default may be quoted.
        key = Key("   k: TEXT example MyApp deprecated soon = \"two words\"");
        Assert.Equal("MyApp", key.Example);
        Assert.Equal("soon", key.Deprecated);
        Assert.Equal("two words", key.Default);

        // `$folder` and `$file` are filled in when the file is read: any type takes them.
        Assert.Equal("$folder", Key("   k: INT = $folder").Default);
        Assert.Equal("$file", Key("   k: IDENTIFIER = $file").Default);
        // A default written against `=`.
        Assert.Equal("3", Key("   k: INT =3").Default);
    }

    [Fact]
    public void Text_in_quotes_takes_quotes_and_backslashes_written_with_a_backslash()
    {
        Assert.Equal("say \"hi\" to C:\\shop", Key("   k: TEXT deprecated \"say \\\"hi\\\" to C:\\\\shop\"").Deprecated);
        // Another backslash is itself.
        Assert.Equal("a\\b", Key("   k: TEXT deprecated \"a\\b\"").Deprecated);
    }

    [Fact]
    public void What_follows_a_type_and_is_not_a_modifier_is_reported_and_the_key_kept_as_read()
    {
        const string message = "after the type: `= value`, `required`, `many`, `only when …`, `required when …`, `deprecated \"…\"` or `example \"…\"`, not ";
        var profile = Body("chunk SHOP:\n   name: TEXT = shop required optional many\n", out var problems);
        Told.Exactly(problems, $"TQ015 4:31 {message}`optional`");
        var key = profile.Chunk("SHOP")!.Key("name")!;
        Assert.Equal("shop", key.Default);
        Assert.True(key.Required);
        // What came after the problem was not read.
        Assert.False(key.Many);

        // Modifiers that need something after them, and have nothing.
        Body("chunk SHOP:\n   name: TEXT =\n", out problems);
        Told.Exactly(problems, $"TQ015 4:15 {message}`=`");
        Body("chunk SHOP:\n   name: TEXT deprecated\n", out problems);
        Told.Exactly(problems, $"TQ015 4:15 {message}`deprecated`");
        Body("chunk SHOP:\n   name: TEXT example\n", out problems);
        Told.Exactly(problems, $"TQ015 4:15 {message}`example`");
        Body("chunk SHOP:\n   name: TEXT only\n", out problems);
        Told.Exactly(problems, $"TQ015 4:15 {message}`only`");
        Body("chunk SHOP:\n   name: TEXT when kind == a\n", out problems);
        Told.Exactly(problems, $"TQ015 4:15 {message}`when`");
    }

    [Fact]
    public void A_default_is_a_value_of_the_keys_type()
    {
        var profile = Body("chunk SHOP:\n   size: INT(0..3) = 7\n   kind: [store, kiosk] = stall\n   on: BOOL = yes\n   ok: INT(0..3) = 3\n", out var problems);
        Told.Exactly(problems,
            "TQ016 4:8 the default of `size` is a whole number from 0 to 3, not `7`",
            "TQ016 5:8 the default of `kind` is `store` or `kiosk`, not `stall`",
            "TQ016 6:6 the default of `on` is `true` or `false`, not `yes`");
        // The key is kept, with the default as written.
        Assert.Equal("7", profile.Chunk("SHOP")!.Key("size")!.Default);
    }

    // ── types ──

    [Fact]
    public void Every_type_keyword_is_read()
    {
        Assert.Equal(new TextType(), Key("   k: TEXT").Type);
        Assert.Equal(new IdentifierType(), Key("   k: IDENTIFIER").Type);
        Assert.Equal(new NameType(), Key("   k: NAME").Type);
        Assert.Equal(new NumberType(), Key("   k: NUMBER").Type);
        Assert.Equal(new BoolType(), Key("   k: BOOL").Type);
        Assert.Equal(new VersionType(), Key("   k: VERSION").Type);
        Assert.Equal(new PathType(PathKind.Any), Key("   k: PATH").Type);
        Assert.Equal(new PathType(PathKind.Relative), Key("   k: RPATH").Type);
        Assert.Equal(new PathType(PathKind.Absolute), Key("   k: APATH").Type);
        Assert.Equal(new FolderType(), Key("   k: FOLDER").Type);
        Assert.Equal(new GlobType(), Key("   k: GLOB").Type);
        Assert.Equal(new UrlType(), Key("   k: URL").Type);
        Assert.Equal(new TypeType(null), Key("   k: TYPE").Type);
        Assert.Equal(new TypeType(null), Key("   k: TYPE()").Type);
        Assert.Equal(new TypeType("System.Runtime.IGarbageCollector"), Key("   k: TYPE(implements System.Runtime.IGarbageCollector)").Type);
        Assert.Equal(new BytesType(null), Key("   k: BYTES").Type);
        Assert.Equal(new BytesType(null), Key("   k: BYTES()").Type);
        Assert.Equal(new IntType(null, null), Key("   k: INT").Type);
        Assert.Equal(new IntType(null, null), Key("   k: INT()").Type);
        Assert.Equal("^[a-z]+$", Assert.IsType<RegexType>(Key("   k: REGEX(\"^[a-z]+$\")").Type).Pattern);
        // Every keyword the parser offers is one it reads.
        Assert.Equal(["TEXT", "IDENTIFIER", "NAME", "TYPE", "BYTES", "INT", "NUMBER", "BOOL", "VERSION", "PATH", "RPATH", "APATH", "FILE", "FOLDER", "GLOB", "URL", "REGEX", "LIST"], ProfileParser.TypeKeywords);
        Assert.Equal(["required", "many", "only", "when", "deprecated", "example"], ProfileParser.Modifiers);
    }

    [Fact]
    public void A_word_that_is_not_a_type_is_reported_and_the_key_not_kept()
    {
        var profile = Body("chunk SHOP:\n   x: THING required\n   y: text\n", out var problems);
        const string types = "TEXT, IDENTIFIER, NAME, TYPE, BYTES, INT, NUMBER, BOOL, VERSION, PATH, RPATH, APATH, FILE, FOLDER, GLOB, URL, REGEX, LIST";
        Told.Exactly(problems,
            $"TQ024 4:7 `THING` is not a type ({types}, or `[a, b]`)",
            $"TQ024 5:7 `text` is not a type ({types}, or `[a, b]`)");
        Assert.Empty(profile.Chunk("SHOP")!.Keys);
    }

    [Fact]
    public void A_list_of_words_is_an_enumeration()
    {
        Assert.Equal(["exe", "library", "x86-64-v3", "1.0"], Assert.IsType<EnumType>(Key("   k: [exe, library, x86-64-v3, 1.0]").Type).Options);
        Assert.Equal(["none"], Assert.IsType<EnumType>(Key("   k: [none]").Type).Options);
        Assert.Empty(Assert.IsType<EnumType>(Key("   k: []").Type).Options);
        // Commas are not needed.
        Assert.Equal(["a", "b"], Assert.IsType<EnumType>(Key("   k: [a b]").Type).Options);
    }

    [Fact]
    public void A_list_of_words_left_open_is_reported_and_kept()
    {
        var profile = Body("chunk SHOP:\n   kind: [store, kiosk\n", out var problems);
        Told.Exactly(problems, "TQ018 4:10 a list of values closes with `]`");
        Assert.Equal(["store", "kiosk"], Assert.IsType<EnumType>(profile.Chunk("SHOP")!.Key("kind")!.Type).Options);
    }

    [Fact]
    public void Alternatives_are_a_union_in_order()
    {
        var union = Assert.IsType<UnionType>(Key("   k: [generic, native] | REGEX(\"^[a-z]+$\") | INT(0..3)").Type);
        Assert.Collection(union.Alternatives,
            a => Assert.Equal(["generic", "native"], Assert.IsType<EnumType>(a).Options),
            a => Assert.IsType<RegexType>(a),
            a => Assert.Equal(new IntType(0, 3), a));
    }

    [Fact]
    public void An_alternative_that_is_missing_is_reported_and_the_key_not_kept()
    {
        var profile = Body("chunk SHOP:\n   home: RPATH |\n", out var problems);
        Told.Exactly(problems, "TQ017 4:17 a type is missing");
        Assert.Empty(profile.Chunk("SHOP")!.Keys);
    }

    [Fact]
    public void Arguments_left_open_are_reported_and_read()
    {
        var profile = Body("chunk SHOP:\n   size: INT(0..3\n", out var problems);
        Told.Exactly(problems, "TQ019 4:10 `INT(` closes with `)`");
        Assert.Equal(new IntType(0, 3), profile.Chunk("SHOP")!.Key("size")!.Type);
    }

    [Fact]
    public void An_integer_takes_a_range_open_at_either_end()
    {
        Assert.Equal(new IntType(0, 3), Key("   k: INT(0..3)").Type);
        Assert.Equal(new IntType(1, null), Key("   k: INT(1..)").Type);
        Assert.Equal(new IntType(null, 10), Key("   k: INT(..10)").Type);
        Assert.Equal(new IntType(-5, 5), Key("   k: INT(-5..5)").Type);
        Assert.Equal(new IntType(0, 3), Key("   k: INT(0 .. 3)").Type);
        Assert.Equal(new IntType(null, null), Key("   k: INT(..)").Type);
    }

    [Fact]
    public void An_integer_range_that_is_not_one_is_reported_and_any_integer_taken()
    {
        var profile = Body("chunk SHOP:\n   a: INT(3)\n   b: INT(a..b)\n   c: INT(1..2..3)\n   d: INT(1..x)\n", out var problems);
        Told.Exactly(problems,
            "TQ020 4:7 `INT` takes a range: `INT(0..3)`, not `INT(3)`",
            "TQ020 5:7 `INT` takes a range: `INT(0..3)`, not `INT(a..b)`",
            "TQ020 6:7 `INT` takes a range: `INT(0..3)`, not `INT(1..2..3)`",
            "TQ020 7:7 `INT` takes a range: `INT(0..3)`, not `INT(1..x)`");
        Assert.All(profile.Chunk("SHOP")!.Keys, k => Assert.Equal(new IntType(null, null), k.Type));
    }

    [Fact]
    public void A_file_takes_extensions_or_a_profile()
    {
        var file = Assert.IsType<FileType>(Key("   k: FILE(.dll .lva)").Type);
        Assert.Equal([".dll", ".lva"], file.Extensions);
        Assert.Null(file.Profile);

        file = Assert.IsType<FileType>(Key("   k: FILE(profile project)").Type);
        Assert.Empty(file.Extensions);
        Assert.Equal("project", file.Profile);

        file = Assert.IsType<FileType>(Key("   k: FILE").Type);
        Assert.Empty(file.Extensions);
        Assert.Null(file.Profile);
        Assert.Empty(Assert.IsType<FileType>(Key("   k: FILE()").Type).Extensions);
    }

    [Fact]
    public void A_file_argument_that_is_not_an_extension_is_reported_and_left_out()
    {
        var profile = Body("chunk SHOP:\n   lib: FILE(dll .lva)\n   p: FILE(profile)\n", out var problems);
        const string message = "`FILE` takes extensions (`FILE(.dll .lva)`) or a profile (`FILE(profile project)`)";
        Told.Exactly(problems, $"TQ021 4:9 {message}", $"TQ021 5:7 {message}");
        Assert.Equal([".lva"], Assert.IsType<FileType>(profile.Chunk("SHOP")!.Key("lib")!.Type).Extensions);
        Assert.Null(Assert.IsType<FileType>(profile.Chunk("SHOP")!.Key("p")!.Type).Profile);
    }

    [Fact]
    public void A_pattern_is_in_quotes_and_is_a_regular_expression()
    {
        const string message = "`REGEX` takes a pattern in quotes: `REGEX(\"^[a-z]+$\")`";
        var profile = Body("chunk SHOP:\n   a: REGEX(abc)\n   b: REGEX\n   c: REGEX(\"a\" \"b\")\n   d: REGEX(\"a[\")\n", out var problems);
        Assert.Equal(4, problems.Count);
        Told.Exactly(problems.Take(3), $"TQ022 4:7 {message}", $"TQ022 5:7 {message}", $"TQ022 6:7 {message}");
        // What the pattern has wrong is the regular expression engine's to say.
        var broken = problems[3];
        Assert.Equal(("TQ022", 7, 13), (broken.Code, broken.Line, broken.Column));
        Assert.StartsWith("`a[` is not a pattern: ", broken.Message, StringComparison.Ordinal);
        // The key takes any text instead.
        Assert.All(profile.Chunk("SHOP")!.Keys, k => Assert.IsType<TextType>(k.Type));
    }

    [Fact]
    public void A_list_says_the_type_of_its_items()
    {
        Assert.Equal(new ListType(new GlobType()), Key("   k: LIST(GLOB)").Type);
        // Arguments within arguments.
        Assert.Equal(new ListType(new IntType(0, 3)), Key("   k: LIST(INT(0..3))").Type);
        Assert.Equal(new ListType(new ListType(new BoolType())), Key("   k: LIST(LIST(BOOL))").Type);
        var union = Assert.IsType<UnionType>(Assert.IsType<ListType>(Key("   k: LIST(INT | BOOL)").Type).Item);
        Assert.Equal(2, union.Alternatives.Length);
        Assert.Equal(["a", "b"], Assert.IsType<EnumType>(Assert.IsType<ListType>(Key("   k: LIST([a, b])").Type).Item).Options);
    }

    [Fact]
    public void A_list_without_the_type_of_its_items_is_reported_and_takes_text()
    {
        const string message = "`LIST` takes the type of its items: `LIST(GLOB)`";
        var profile = Body("chunk SHOP:\n   a: LIST\n   b: LIST()\n   c: LIST(THING)\n", out var problems);
        Told.Exactly(problems,
            $"TQ023 4:7 {message}",
            $"TQ023 5:7 {message}",
            "TQ024 6:12 `THING` is not a type (TEXT, IDENTIFIER, NAME, TYPE, BYTES, INT, NUMBER, BOOL, VERSION, PATH, RPATH, APATH, FILE, FOLDER, GLOB, URL, REGEX, LIST, or `[a, b]`)",
            $"TQ023 6:7 {message}");
        Assert.All(profile.Chunk("SHOP")!.Keys, k => Assert.Equal(new ListType(new TextType()), k.Type));
    }

    [Fact]
    public void A_type_of_the_program_says_what_it_implements_and_nothing_else()
    {
        const string message = "`TYPE` takes what the type implements: `TYPE(implements System.Runtime.IGarbageCollector)`";
        var profile = Body("chunk SHOP:\n   a: TYPE(Shop.IPay)\n   b: TYPE(implements)\n   c: TYPE(implements A B)\n", out var problems);
        Told.Exactly(problems, $"TQ029 4:7 {message}", $"TQ029 5:7 {message}", $"TQ029 6:7 {message}");
        Assert.All(profile.Chunk("SHOP")!.Keys, k => Assert.Equal(new TypeType(null), k.Type));
    }

    [Fact]
    public void Bytes_say_how_many_at_most()
    {
        Assert.Equal(new BytesType(100), Key("   k: BYTES(max 100)").Type);
        Assert.Equal(new BytesType(100), Key("   k: BYTES(max 100B)").Type);
        Assert.Equal(new BytesType(512 * 1024), Key("   k: BYTES(max 512KB)").Type);
        Assert.Equal(new BytesType(2 * 1024 * 1024), Key("   k: BYTES(max 2mb)").Type);
        Assert.Equal(new BytesType(1L << 30), Key("   k: BYTES(max 1 GB)").Type);
        Assert.Equal(new BytesType(0), Key("   k: BYTES(max 0)").Type);
    }

    [Fact]
    public void A_size_that_is_not_one_is_reported_and_any_size_taken()
    {
        const string message = "`BYTES` takes how many at most: `BYTES(max 2MB)` (B, KB, MB or GB)";
        var profile = Body("chunk SHOP:\n   a: BYTES(2MB)\n   b: BYTES(max)\n   c: BYTES(max lots)\n   d: BYTES(max 2TB)\n   e: BYTES(max 99999999999GB)\n   f: BYTES(max -1)\n", out var problems);
        Told.Exactly(problems, $"TQ030 4:7 {message}", $"TQ030 5:7 {message}", $"TQ030 6:7 {message}", $"TQ030 7:7 {message}", $"TQ030 8:7 {message}", $"TQ030 9:7 {message}");
        Assert.All(profile.Chunk("SHOP")!.Keys, k => Assert.Equal(new BytesType(null), k.Type));
    }

    // ── conditions ──

    /// <summary>The condition of <c>k</c>'s <c>only when</c> in an open chunk (any key may be named; BUILD and HIVE are open chunks too).</summary>
    private static Condition? When(string condition, out List<QueenDiagnostic> problems) =>
        Body($"chunk SHOP open:\n   k: TEXT only when {condition}\nchunk BUILD open:\nchunk HIVE open:\n", out problems).Chunk("SHOP")!.Key("k")?.OnlyWhen;

    private static Condition When(string condition)
    {
        var read = When(condition, out var problems);
        Told.Exactly(problems);
        return read!;
    }

    [Fact]
    public void A_condition_compares_a_key_with_a_value()
    {
        Assert.Equal(new CompareCondition(new KeyRef(null, "kind"), true, "store"), When("kind == store"));
        Assert.Equal(new CompareCondition(new KeyRef(null, "kind"), false, "store"), When("kind != store"));
        Assert.Equal(new CompareCondition(new KeyRef(null, "kind"), true, "two words"), When("kind == \"two words\""));
        Assert.Equal(new CompareCondition(new KeyRef(null, "size"), true, "3"), When("size==3"));
        // Another chunk's key: an upper-case chunk first. A key's own name may have dots.
        Assert.Equal(new CompareCondition(new KeyRef("BUILD", "gc"), true, "custom"), When("BUILD.gc == custom"));
        Assert.Equal(new KeyRef(null, "gc.collector"), ProfileParser.Reference("gc.collector"));
        Assert.Equal(new KeyRef("BUILD", "gc.collector"), ProfileParser.Reference("BUILD.gc.collector"));
        Assert.Equal(new KeyRef(null, ".x"), ProfileParser.Reference(".x"));
        Assert.Equal("BUILD.gc", new KeyRef("BUILD", "gc").ToString());
        Assert.Equal("gc", new KeyRef(null, "gc").ToString());
    }

    [Fact]
    public void A_condition_asks_whether_a_key_is_one_of_several_values_or_is_there()
    {
        var among = Assert.IsType<InCondition>(When("kind in [store, kiosk, \"a b\"]"));
        Assert.Equal(new KeyRef(null, "kind"), among.Key);
        Assert.Equal(["store", "kiosk", "a b"], among.Values);
        Assert.Equal(new ExistsCondition(new KeyRef(null, "owner")), When("exists(owner)"));
        Assert.Equal(new ExistsCondition(new KeyRef("HIVE", "sign")), When("exists(HIVE.sign)"));
    }

    [Fact]
    public void Conditions_combine_with_not_and_or_and_parentheses()
    {
        var a = new CompareCondition(new KeyRef(null, "a"), true, "1");
        var b = new CompareCondition(new KeyRef(null, "b"), true, "2");
        var c = new CompareCondition(new KeyRef(null, "c"), false, "3");
        Assert.Equal(new NotCondition(a), When("not a == 1"));
        Assert.Equal(new NotCondition(new NotCondition(a)), When("not not a == 1"));
        Assert.Equal(new AndCondition(a, b), When("a == 1 and b == 2"));
        Assert.Equal(new OrCondition(a, b), When("a == 1 or b == 2"));
        // `and` binds tighter than `or`, `not` tighter than both; both group from the left.
        Assert.Equal(new OrCondition(a, new AndCondition(b, c)), When("a == 1 or b == 2 and c != 3"));
        Assert.Equal(new OrCondition(new AndCondition(a, b), c), When("a == 1 and b == 2 or c != 3"));
        Assert.Equal(new AndCondition(new NotCondition(a), b), When("not a == 1 and b == 2"));
        Assert.Equal(new AndCondition(new AndCondition(a, b), c), When("a == 1 and b == 2 and c != 3"));
        Assert.Equal(new OrCondition(new OrCondition(a, b), c), When("a == 1 or b == 2 or c != 3"));
        Assert.Equal(new AndCondition(new OrCondition(a, b), c), When("(a == 1 or b == 2) and c != 3"));
        Assert.Equal(new NotCondition(new OrCondition(a, b)), When("not (a == 1 or b == 2)"));
        Assert.Equal(a, When("((a == 1))"));
    }

    [Fact]
    public void A_condition_ends_at_the_next_modifier()
    {
        var profile = Body("chunk SHOP:\n   kind: [store, kiosk]\n   owner: NAME  required when kind == kiosk  only when kind != store  many\n   till: BOOL  only when kind == store  required  example \"true\"\n   d: INT only when kind == store = 3\n", out var problems);
        Told.Exactly(problems);
        var owner = profile.Chunk("SHOP")!.Key("owner")!;
        Assert.Equal("kind == kiosk", owner.RequiredWhen!.Text);
        Assert.Equal("kind != store", owner.OnlyWhen!.Text);
        Assert.True(owner.Many);
        Assert.False(owner.Required);
        var till = profile.Chunk("SHOP")!.Key("till")!;
        Assert.Equal("kind == store", till.OnlyWhen!.Text);
        Assert.True(till.Required);
        Assert.Equal("true", till.Example);
        Assert.Equal("3", profile.Chunk("SHOP")!.Key("d")!.Default);
    }

    [Fact]
    public void When_without_a_condition_is_reported_and_the_key_kept()
    {
        const string message = "`when` is followed by a condition (`type == tool`)";
        var profile = Body("chunk SHOP:\n   till: BOOL only when\n   safe: BOOL required when many\n", out var problems);
        Told.Exactly(problems, $"TQ025 4:20 {message}", $"TQ025 5:29 {message}");
        Assert.Null(profile.Chunk("SHOP")!.Key("till")!.OnlyWhen);
        var safe = profile.Chunk("SHOP")!.Key("safe")!;
        Assert.Null(safe.RequiredWhen);
        // The modifier the condition stopped at is still read.
        Assert.True(safe.Many);
    }

    [Fact]
    public void A_condition_that_ends_too_soon_is_reported()
    {
        const string message = "the condition ends too soon";
        Assert.Null(When("kind == store and", out var problems));
        Told.Exactly(problems, $"TQ025 4:36 {message}");
        Assert.Null(When("kind == store or", out problems));
        Told.Exactly(problems, $"TQ025 4:36 {message}");
        Assert.Null(When("not", out problems));
        Told.Exactly(problems, $"TQ025 4:22 {message}");
        Assert.Null(When("kind == a and not", out problems));
        Told.Exactly(problems, $"TQ025 4:36 {message}");
        Assert.Null(When("kind == a or b == 1 and", out problems));
        Told.Exactly(problems, $"TQ025 4:42 {message}");
    }

    [Fact]
    public void What_is_left_after_a_condition_is_reported()
    {
        Assert.Null(When("kind == store kiosk", out var problems));
        Told.Exactly(problems, "TQ026 4:36 unexpected `kiosk` in the condition");
        Assert.Null(When("kind == store )", out problems));
        Told.Exactly(problems, "TQ026 4:36 unexpected `)` in the condition");
    }

    [Fact]
    public void A_parenthesis_left_open_in_a_condition_is_reported()
    {
        // Reported at the last word read; what was read is the condition.
        var read = When("(kind == store", out var problems);
        Told.Exactly(problems, "TQ026 4:31 a `(` in a condition closes with `)`");
        Assert.Equal("kind == store", read!.Text);
    }

    [Fact]
    public void A_condition_that_does_not_compare_a_key_is_reported()
    {
        const string message = "a condition compares a key: `key == value`, `key != value`, `key in [a, b]`, `exists(key)`, not ";
        Assert.Null(When("== store", out var problems));
        Told.Exactly(problems, $"TQ026 4:22 {message}`==`");
        // A key alone says nothing.
        Assert.Null(When("kind", out problems));
        Told.Exactly(problems, $"TQ026 4:22 {message}`kind`");
        Assert.Null(When("\"kind\" == store", out problems));
        Told.Exactly(problems, $"TQ026 4:22 {message}`kind`");
        // `exists` without its parentheses is a key that compares with nothing.
        Assert.Null(When("exists", out problems));
        Told.Exactly(problems, $"TQ026 4:22 {message}`exists`");
    }

    [Fact]
    public void A_condition_compares_with_its_own_operators_only()
    {
        const string message = "a condition compares with `==`, `!=` or `in [...]`, not ";
        Assert.Null(When("size < 3", out var problems));
        Told.Exactly(problems, $"TQ026 4:27 {message}`<`");
        // An operator with nothing after it.
        Assert.Null(When("kind ==", out problems));
        Told.Exactly(problems, $"TQ026 4:27 {message}`==`");
        // `in` takes a list.
        Assert.Null(When("kind in store", out problems));
        Told.Exactly(problems, $"TQ026 4:27 {message}`in`");
    }

    [Fact]
    public void Conditions_name_keys_that_exist()
    {
        var profile = Body("chunk SHOP:\n   kind: [store, kiosk]\n   till: BOOL only when type == store\n   safe: BOOL required when OTHER.x == 1 or SHOP.nope == 2\n   ok: BOOL only when SHOP.kind == store and OPEN.anything == 1\nchunk OPEN open:\n", out var problems);
        Told.Exactly(problems,
            "TQ009 5:1 chunk `SHOP` has no key `type`",
            "TQ009 6:1 no chunk `OTHER`",
            "TQ009 6:1 chunk `SHOP` has no key `nope`");
        // The conditions are kept as written.
        Assert.Equal("type == store", profile.Chunk("SHOP")!.Key("till")!.OnlyWhen!.Text);
    }

    // ── rules ──

    [Fact]
    public void A_rule_is_an_error_or_a_warning_with_its_code_condition_and_message()
    {
        var profile = Body("chunk SHOP:\n   kind: [store, kiosk]\n   size: INT\nrules:\n   error QN150 when SHOP.kind == kiosk and SHOP.size == 10: \"a kiosk is smaller than 10\"\n\n   // a comment\n   warning when exists(SHOP.size): \"sizes are going away\"\n", out var problems);
        Told.Exactly(problems);
        Assert.Collection(profile.Rules,
            r =>
            {
                Assert.Equal((true, "QN150", "a kiosk is smaller than 10", 7), (r.IsError, r.Code, r.Message, r.Line));
                Assert.Equal("SHOP.kind == kiosk and SHOP.size == 10", r.When.Text);
            },
            // Without a code: QN142.
            r => Assert.Equal((false, "QN142", "sizes are going away", 10, "exists(SHOP.size)"), (r.IsError, r.Code, r.Message, r.Line, r.When.Text)));
    }

    [Fact]
    public void A_chunk_after_the_rules_takes_keys_again()
    {
        var profile = Body("chunk A:\n   x: INT\nrules:\n   error when A.x == 1: \"no\"\nchunk B:\n   y: INT\n", out var problems);
        Told.Exactly(problems);
        Assert.Single(profile.Rules);
        Assert.Equal(["y"], profile.Chunk("B")!.Keys.Select(k => k.Name));
    }

    [Fact]
    public void A_line_in_the_rules_that_is_not_a_rule_is_reported()
    {
        var profile = Body("chunk SHOP:\n   size: INT\nrules:\n   note when SHOP.size == 1: \"m\"\n   size: INT\n", out var problems);
        const string message = "a rule is `error when COND: \"message\"` or `warning when …`";
        Told.Exactly(problems, $"TQ027 6:4 {message}", $"TQ027 7:4 {message}");
        Assert.Empty(profile.Rules);
        // `rules:` needs its colon to start the rules.
        Body("chunk SHOP:\n   size: INT\nrules\n", out problems);
        Told.Exactly(problems, "TQ013 5:1 a key is `name: TYPE` (and its modifiers)");
    }

    [Fact]
    public void A_rule_says_when_it_applies()
    {
        const string message = "a rule says `when` it applies";
        var profile = Body("chunk SHOP:\n   size: INT\nrules:\n   error\n   error QN150\n   warning QN150 SHOP.size == 1: \"m\"\n", out var problems);
        Told.Exactly(problems, $"TQ027 6:4 {message}", $"TQ027 7:10 {message}", $"TQ027 8:18 {message}");
        Assert.Empty(profile.Rules);
    }

    [Fact]
    public void A_rule_ends_with_its_message()
    {
        const string message = "a rule ends with its message: `: \"…\"`";
        var profile = Body("chunk SHOP:\n   size: INT\nrules:\n   error when SHOP.size == 1\n   error when SHOP.size == 1:\n   error when SHOP.size == 1: message\n", out var problems);
        Told.Exactly(problems, $"TQ028 6:28 {message}", $"TQ028 7:29 {message}", $"TQ028 8:29 {message}");
        Assert.Empty(profile.Rules);
    }

    [Fact]
    public void A_rule_whose_condition_is_wrong_is_not_kept()
    {
        var profile = Body("chunk SHOP:\n   size: INT\nrules:\n   error when: \"m\"\n   error when SHOP.size < 1: \"m\"\n", out var problems);
        Told.Exactly(problems,
            "TQ025 6:14 `when` is followed by a condition (`type == tool`)",
            "TQ026 7:25 a condition compares with `==`, `!=` or `in [...]`, not `<`");
        Assert.Empty(profile.Rules);
    }

    [Fact]
    public void A_rule_names_the_chunk_of_every_key_it_reads()
    {
        var profile = Body("chunk SHOP:\n   size: INT\nrules:\n   error when size == 1: \"m\"\n   error when NOPE.size == 1 or SHOP.height == 2: \"m\"\n", out var problems);
        Told.Exactly(problems,
            "TQ009 6:1 `size` in a rule names its chunk: `CHUNK.size`",
            "TQ009 7:1 no chunk `NOPE`",
            "TQ009 7:1 chunk `SHOP` has no key `height`");
        // Reported, and kept as written.
        Assert.Equal(2, profile.Rules.Count());
    }

    // ── tokens ──

    [Fact]
    public void A_line_is_words_strings_and_symbols_at_their_columns()
    {
        var tokens = ProfileParser.Tokens("  k: [a,b] | INT(0..3) = \"x y\" a==b c!=d  // gone", 7);
        Assert.Equal(["k", ":", "[", "a", ",", "b", "]", "|", "INT", "(", "0..3", ")", "=", "x y", "a", "==", "b", "c", "!=", "d"], tokens.Select(t => t.Text));
        Assert.Equal([3, 4, 6, 7, 8, 9, 10, 12, 14, 17, 18, 22, 24, 26, 32, 33, 35, 37, 38, 40], tokens.Select(t => t.Column));
        Assert.All(tokens, t => Assert.Equal(7, t.Line));
        Assert.Equal(["x y"], tokens.Where(t => t.IsString).Select(t => t.Text));
        Assert.Equal(["k", "a", "b", "INT", "0..3", "a", "b", "c", "d"], tokens.Where(t => t.IsWord).Select(t => t.Text));
    }

    [Fact]
    public void Words_start_with_a_letter_a_digit_or_one_of_a_few_signs()
    {
        Assert.All(ProfileParser.Tokens("abc 9x _x $folder .dll -5 ^1.2", 1), t => Assert.True(t.IsWord, t.Text));
        Assert.All(ProfileParser.Tokens("< > ! @x \"quoted\" ;", 1), t => Assert.False(t.IsWord, t.Text));
        // A string left open runs to the end of the line; a comment starts the line or follows a space.
        Assert.Equal(["open // not a comment"], ProfileParser.Tokens("\"open // not a comment", 1).Select(t => t.Text));
        Assert.Empty(ProfileParser.Tokens("// only a comment", 1));
        Assert.Empty(ProfileParser.Tokens("   \t  ", 1));
        Assert.Equal(["a//b"], ProfileParser.Tokens("a//b", 1).Select(t => t.Text));
    }
}
