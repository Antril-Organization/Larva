using Larva.Build.Profiles;
using ValueType = Larva.Build.Profiles.ValueType;

namespace Larva.Build.Tests;

/// <summary>
/// What a profile's types take and how they describe themselves, what its conditions hold for, the types of a program
/// a <c>TYPE</c> key names, and a document checked against its profile: every code the validator gives (QN008, QN011,
/// QN120 to QN128, QN141 to QN143, a rule's own) with its exact message and position.
/// </summary>
public sealed class ProfileTypesTests
{
    private static QueenValue V(string written) => QueenParser.Classify(written, 1, 1);

    private static QueenValue List(params string[] items) => new QueenList([.. items.Select(V)], 1, 1);

    private static void Takes(ValueType type, params string[] written) =>
        Assert.All(written, w => Assert.True(type.Accepts(V(w)), $"{type.Describe()} takes `{w}`"));

    private static void Refuses(ValueType type, params string[] written) =>
        Assert.All(written, w => Assert.False(type.Accepts(V(w)), $"{type.Describe()} does not take `{w}`"));

    // ── what each type takes ──

    [Fact]
    public void Text_takes_any_single_value()
    {
        var type = new TextType();
        Takes(type, "two words", "name", "3", "v1.0", "true", "");
        Assert.False(type.Accepts(List("a", "b")));
        Assert.Equal("text", type.Describe());
        Assert.Empty(type.Values);
    }

    [Fact]
    public void An_identifier_is_a_name_without_dots_and_a_name_may_have_them()
    {
        var identifier = new IdentifierType();
        Takes(identifier, "MyApp", "my_tool", "_x", "a1");
        Refuses(identifier, "My.App", "two words", "3", "true", "v1.0", "my-tool");
        Assert.Equal("a name (letters, digits and `_`)", identifier.Describe());

        var name = new NameType();
        Takes(name, "MyApp", "MyApp.Memory.Collector");
        Refuses(name, "two words", "3", "My..App", ".App");
        Assert.Equal("a name (`Namespace.Type`)", name.Describe());
    }

    [Fact]
    public void An_integer_is_a_whole_number_within_its_range()
    {
        var level = new IntType(0, 3);
        Takes(level, "0", "3", "2.0");
        Refuses(level, "-1", "4", "1.5", "two", "true");
        Takes(new IntType(null, null), "-9000000000", "9000000000");
        Takes(new IntType(1, null), "1", "999999");
        Refuses(new IntType(1, null), "0");
        Takes(new IntType(null, 10), "-5", "10");
        Refuses(new IntType(null, 10), "11");

        Assert.Equal("a whole number from 0 to 3", level.Describe());
        Assert.Equal("a whole number from 1", new IntType(1, null).Describe());
        Assert.Equal("a whole number up to 10", new IntType(null, 10).Describe());
        Assert.Equal("a whole number", new IntType(null, null).Describe());

        // A short range's numbers are offered; a long or an open one's are not.
        Assert.Equal(["0", "1", "2", "3"], level.Values);
        Assert.Equal(["-2", "-1", "0"], new IntType(-2, 0).Values);
        Assert.Equal(17, new IntType(0, 16).Values.Count());
        Assert.Empty(new IntType(0, 17).Values);
        Assert.Empty(new IntType(1, null).Values);
        Assert.Empty(new IntType(null, 3).Values);
    }

    [Fact]
    public void Numbers_and_bools()
    {
        var number = new NumberType();
        Takes(number, "1", "-2.5", "+3");
        Refuses(number, "one", "v1", "true", "1e5");
        Assert.Equal("a number", number.Describe());
        Assert.Empty(number.Values);

        var flag = new BoolType();
        Takes(flag, "true", "false");
        Refuses(flag, "yes", "1", "True");
        Assert.Equal("`true` or `false`", flag.Describe());
        Assert.Equal(["true", "false"], flag.Values);
    }

    [Fact]
    public void A_version_is_written_with_v_or_as_a_plain_number()
    {
        var type = new VersionType();
        Takes(type, "v1.0", "v2.3.11", "1.2", "3", "v1.0.0-rc.1", "1.0.0-rc.1");
        Refuses(type, "-1", "+1", "one", "true");
        Assert.Equal("a version (`v1.0`, `v2.3.11`)", type.Describe());
    }

    [Fact]
    public void A_path_is_relative_absolute_or_either()
    {
        string[] relative = ["src/main.ant", "..\\up", "name", "3"];
        string[] rooted = ["/srv/x", "\\\\server\\share", "\\x", "C:/x", "c:\\x", "C:relative"];
        var any = new PathType(PathKind.Any);
        Takes(any, relative);
        Takes(any, rooted);
        Refuses(any, "");
        Assert.False(any.Accepts(List("a", "b")));
        Assert.Equal("a path", any.Describe());

        var inside = new PathType(PathKind.Relative);
        Takes(inside, relative);
        Refuses(inside, rooted);
        Assert.Equal("a path relative to the file's folder", inside.Describe());

        var absolute = new PathType(PathKind.Absolute);
        Takes(absolute, rooted);
        Refuses(absolute, relative);
        Refuses(absolute, "");
        Assert.Equal("an absolute path", absolute.Describe());

        // Rooted on any system, whichever this one is.
        Assert.True(PathType.Rooted("/x") && PathType.Rooted("\\x") && PathType.Rooted("Z:"));
        Assert.False(PathType.Rooted("x") || PathType.Rooted("") || PathType.Rooted("1:x") || PathType.Rooted("ab:x"));
    }

    [Fact]
    public void A_file_has_one_of_its_extensions_or_is_of_its_profile()
    {
        var library = new FileType([".dll", ".lva"], null);
        Takes(library, "bindings/SDL3.dll", "X.LVA", "a.b.dll");
        Refuses(library, "SDL3.so", "dll", "");
        Assert.False(library.Accepts(List("a.dll")));
        Assert.Equal("a file (`.dll`, `.lva`)", library.Describe());

        var any = new FileType([], null);
        Takes(any, "anything", "a.txt");
        Refuses(any, "");
        Assert.Equal("a file", any.Describe());

        // A file of a profile: its name says so (`package` extends `project`).
        var project = new FileType([], "project");
        Takes(project, "project.queen", "../Shared/project.queen", "deps/package.queen");
        Refuses(project, "nest.queen", "project.txt", "Shared", "queen");
        Assert.Equal("a `project` file (`project.queen`)", project.Describe());
    }

    [Fact]
    public void Folders_and_patterns_are_any_single_value_that_is_not_empty()
    {
        var folder = new FolderType();
        Takes(folder, "src", "../out", "C:/x");
        Refuses(folder, "");
        Assert.False(folder.Accepts(List("a")));
        Assert.Equal("a folder", folder.Describe());

        var glob = new GlobType();
        Takes(glob, "src/**", "*.ant", "file.txt");
        Refuses(glob, "");
        Assert.False(glob.Accepts(List("a")));
        Assert.Equal("a file, a folder or a pattern (`src/**`)", glob.Describe());
    }

    [Fact]
    public void An_address_has_a_scheme_or_a_host_with_a_dot()
    {
        var type = new UrlType();
        Takes(type, "https://antril.org/hive", "http://127.0.0.1:8080/", "file:../registry", "antril.org/hive", "antril.org", "my-host.example.com:8443/a/b");
        // A drive is not a scheme; a bare word is not a host; nothing with spaces.
        Refuses(type, "C:/hive", "c:x", "localhost", "registry", "antril.org/two words", "https:", "", ".org");
        Assert.False(type.Accepts(List("antril.org")));
        Assert.Equal("an address (`https://…`, `antril.org/hive`)", type.Describe());
    }

    [Fact]
    public void A_pattern_takes_the_text_that_matches_it()
    {
        var type = new RegexType("^[a-z][a-z0-9-]*$");
        Takes(type, "nest", "my-tool2");
        Refuses(type, "Nest", "2fast", "");
        Assert.False(type.Accepts(List("nest")));
        Assert.Equal("text that matches `^[a-z][a-z0-9-]*$`", type.Describe());
        Assert.Throws<System.Text.RegularExpressions.RegexParseException>(() => new RegexType("a["));
    }

    /// <summary>A pattern that would take forever on some text gives up (it is checked while someone types): the text is not taken.</summary>
    [Fact]
    public void A_pattern_that_takes_too_long_refuses_the_text()
    {
        var type = new RegexType("^(a+)+$");
        Assert.True(type.Accepts(V("aaaa")));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(type.Accepts(new QueenText(new string('a', 64) + "!", 1, 1)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"gave up after {watch.Elapsed}");
    }

    [Fact]
    public void An_enumeration_takes_its_words_as_written()
    {
        var kind = new EnumType(["exe", "library", "x86-64"]);
        Takes(kind, "exe", "library", "x86-64");
        Refuses(kind, "Exe", "tool", "");
        Assert.False(kind.Accepts(List("exe")));
        Assert.Equal("`exe`, `library` or `x86-64`", kind.Describe());
        Assert.Equal("`a` or `b`", new EnumType(["a", "b"]).Describe());
        Assert.Equal("`none`", new EnumType(["none"]).Describe());
        Assert.Equal("nothing", new EnumType([]).Describe());
        Assert.Equal(["exe", "library", "x86-64"], kind.Values);
        // Words that read as numbers or bools are options too.
        Takes(new EnumType(["1", "true", "v2"]), "1", "true", "v2");
    }

    [Fact]
    public void A_union_takes_what_any_alternative_takes()
    {
        var cpu = new UnionType([new EnumType(["generic", "native"]), new BoolType(), new IntType(0, 3)]);
        Takes(cpu, "generic", "true", "2");
        Refuses(cpu, "znver3", "7");
        Assert.Equal("`generic` or `native`, or `true` or `false`, or a whole number from 0 to 3", cpu.Describe());
        Assert.Equal(["generic", "native", "true", "false", "0", "1", "2", "3"], cpu.Values);
        // Offered once.
        Assert.Equal(["a", "b", "c"], new UnionType([new EnumType(["a", "b"]), new EnumType(["b", "c"])]).Values);
    }

    [Fact]
    public void A_list_takes_one_item_or_several()
    {
        var tags = new ListType(new IdentifierType());
        Takes(tags, "one");
        Assert.True(tags.Accepts(List("one", "two")));
        Assert.True(tags.Accepts(List()));
        Assert.False(tags.Accepts(List("one", "two words")));
        Refuses(tags, "two words");
        Assert.Equal("a name (letters, digits and `_`), or a list of them", tags.Describe());
        Assert.Empty(tags.Values);
        Assert.Equal(["a", "b"], new ListType(new EnumType(["a", "b"])).Values);
    }

    [Fact]
    public void A_type_of_the_program_is_written_as_a_name()
    {
        var any = new TypeType(null);
        Takes(any, "Collector", "MyApp.Memory.Collector");
        Refuses(any, "two words", "3");
        Assert.Equal("a type of the program", any.Describe());
        Assert.Equal("a type of the program that implements `System.IDisposable`", new TypeType("System.IDisposable").Describe());
    }

    [Fact]
    public void Bytes_describe_themselves_with_their_size()
    {
        var any = new BytesType(null);
        Assert.True(any.Accepts(new QueenBytes([1], null, 1, 1)));
        Assert.True(any.Accepts(V("@logo.png")));
        Refuses(any, "logo.png", "3");
        Assert.Equal("bytes (`b64\"…\"`, `hex\"…\"` or `@file`)", any.Describe());
        Assert.Equal("bytes (`b64\"…\"`, `hex\"…\"` or `@file`), 2MB at most", new BytesType(2 << 20).Describe());
        // How many is the validator's to check (QN128): the type takes bytes of any size.
        Assert.True(new BytesType(1).Accepts(new QueenBytes([1, 2, 3], null, 1, 1)));
    }

    [Fact]
    public void Sizes_are_written_and_read_in_the_largest_unit_that_is_exact()
    {
        Assert.Equal("1GB", BytesType.Size(1L << 30));
        Assert.Equal("3GB", BytesType.Size(3L << 30));
        Assert.Equal("2MB", BytesType.Size(2 << 20));
        Assert.Equal("1536MB", BytesType.Size(1536L << 20));
        Assert.Equal("512KB", BytesType.Size(512 << 10));
        Assert.Equal("100 bytes", BytesType.Size(100));
        Assert.Equal("1025 bytes", BytesType.Size(1025));
        Assert.Equal("0 bytes", BytesType.Size(0));

        Assert.Equal(2L << 20, BytesType.ParseSize("2MB"));
        Assert.Equal(512L << 10, BytesType.ParseSize("512kb"));
        Assert.Equal(1L << 30, BytesType.ParseSize("1Gb"));
        Assert.Equal(100, BytesType.ParseSize("100"));
        Assert.Equal(100, BytesType.ParseSize("100B"));
        Assert.Equal(0, BytesType.ParseSize("0"));
        // The most a size can be, and one more.
        Assert.Equal(long.MaxValue >> 30 << 30, BytesType.ParseSize($"{long.MaxValue >> 30}GB"));
        Assert.Null(BytesType.ParseSize($"{(long.MaxValue >> 30) + 1}GB"));
        Assert.Null(BytesType.ParseSize(""));
        Assert.Null(BytesType.ParseSize("MB"));
        Assert.Null(BytesType.ParseSize("2TB"));
        Assert.Null(BytesType.ParseSize("-2MB"));
        Assert.Null(BytesType.ParseSize("2 MB"));
        Assert.Null(BytesType.ParseSize("99999999999999999999"));
    }

    [Fact]
    public void The_types_inside_a_type_are_found()
    {
        var bytes = new BytesType(8);
        var type = new TypeType("I");
        Assert.Same(bytes, QueenValidator.BytesOf(bytes));
        Assert.Same(bytes, QueenValidator.BytesOf(new ListType(bytes)));
        Assert.Same(bytes, QueenValidator.BytesOf(new UnionType([new TextType(), new ListType(bytes)])));
        Assert.Null(QueenValidator.BytesOf(new UnionType([new TextType(), type])));
        Assert.Null(QueenValidator.BytesOf(null));
        Assert.Same(type, QueenValidator.TypeOf(type));
        Assert.Same(type, QueenValidator.TypeOf(new ListType(new UnionType([new TextType(), type]))));
        Assert.Null(QueenValidator.TypeOf(new TextType()));
        Assert.Null(QueenValidator.TypeOf(null));
    }

    // ── conditions ──

    private static ValueLookup From(params (string Key, string Value)[] values) =>
        key => values.Where(v => v.Key == key.ToString()).Select(v => v.Value).FirstOrDefault();

    [Fact]
    public void A_comparison_holds_for_the_value_as_written()
    {
        var kind = new KeyRef(null, "kind");
        var equal = new CompareCondition(kind, true, "store");
        Assert.True(equal.Holds(From(("kind", "store"))));
        Assert.False(equal.Holds(From(("kind", "Store"))));
        Assert.False(equal.Holds(From()));
        Assert.Equal("kind == store", equal.Text);
        Assert.Equal([kind], equal.Keys);

        var different = new CompareCondition(new KeyRef("SHOP", "kind"), false, "store");
        Assert.True(different.Holds(From(("SHOP.kind", "kiosk"))));
        Assert.False(different.Holds(From(("SHOP.kind", "store"))));
        // A key that is not set is not that value.
        Assert.True(different.Holds(From()));
        Assert.Equal("SHOP.kind != store", different.Text);
    }

    [Fact]
    public void In_and_exists_hold_for_a_key_that_is_set()
    {
        var kind = new KeyRef(null, "kind");
        var among = new InCondition(kind, ["store", "kiosk"]);
        Assert.True(among.Holds(From(("kind", "kiosk"))));
        Assert.False(among.Holds(From(("kind", "stall"))));
        Assert.False(among.Holds(From()));
        Assert.Equal("kind in [store, kiosk]", among.Text);
        Assert.Equal([kind], among.Keys);

        var there = new ExistsCondition(new KeyRef("HIVE", "sign"));
        Assert.True(there.Holds(From(("HIVE.sign", ""))));
        Assert.False(there.Holds(From(("sign", "x"))));
        Assert.Equal("exists(HIVE.sign)", there.Text);
        Assert.Equal([new KeyRef("HIVE", "sign")], there.Keys);
    }

    [Fact]
    public void Not_and_or_combine_conditions_and_read_all_their_keys()
    {
        var a = new CompareCondition(new KeyRef(null, "a"), true, "1");
        var b = new CompareCondition(new KeyRef(null, "b"), true, "2");
        var neither = From();
        var onlyA = From(("a", "1"));
        var both = From(("a", "1"), ("b", "2"));

        var not = new NotCondition(a);
        Assert.True(not.Holds(neither));
        Assert.False(not.Holds(onlyA));
        Assert.Equal("not a == 1", not.Text);
        Assert.Equal([new KeyRef(null, "a")], not.Keys);

        var and = new AndCondition(a, b);
        Assert.False(and.Holds(neither) || and.Holds(onlyA));
        Assert.True(and.Holds(both));
        Assert.Equal("a == 1 and b == 2", and.Text);
        Assert.Equal([new KeyRef(null, "a"), new KeyRef(null, "b")], and.Keys);

        var or = new OrCondition(a, b);
        Assert.False(or.Holds(neither));
        Assert.True(or.Holds(onlyA) && or.Holds(both) && or.Holds(From(("b", "2"))));
        Assert.Equal("a == 1 or b == 2", or.Text);
        Assert.Equal([new KeyRef(null, "a"), new KeyRef(null, "b")], or.Keys);
    }

    // ── the types of a program ──

    [Fact]
    public void A_type_is_found_by_its_full_name_or_by_its_name_alone_when_only_one_has_it()
    {
        var card = new ProgramType("Shop.Card", "class", new HashSet<string> { "Shop.IPay", "System.Object" }, Own: true);
        var cash = new ProgramType("Shop.Cash", "class", new HashSet<string>(), Own: true);
        var otherCash = new ProgramType("Bank.Cash", "class", new HashSet<string>(), Own: true);
        var list = new ProgramType("System.List", "class", new HashSet<string>(), Own: false);
        var ownList = new ProgramType("Shop.List", "class", new HashSet<string>(), Own: true);
        var map = new ProgramType("System.Map", "class", new HashSet<string>(), Own: false);
        var otherMap = new ProgramType("Other.Map", "class", new HashSet<string>(), Own: false);
        var set = new ProgramType("System.Set", "class", new HashSet<string>(), Own: false);
        var types = new ProgramTypes([card, cash, otherCash, list, ownList, map, otherMap, set]);

        Assert.Equal("Card", card.Name);
        Assert.Equal("Top", new ProgramType("Top", "class", new HashSet<string>(), true).Name);
        Assert.Same(card, types.Find("Shop.Card"));
        Assert.Same(card, types.Find("Card"));
        // Two of the program's own have the name: neither.
        Assert.Null(types.Find("Cash"));
        Assert.Same(otherCash, types.Find("Bank.Cash"));
        // The program's own wins over a library's.
        Assert.Same(ownList, types.Find("List"));
        // A library's, when it is the only one with the name; not when two have it.
        Assert.Same(set, types.Find("Set"));
        Assert.Null(types.Find("Map"));
        Assert.Null(types.Find("Nope"));
        Assert.Null(types.Find("Shop.Nope"));
        Assert.Null(types.Find("card"));
        Assert.Equal(8, types.All.Count);
    }

    [Fact]
    public void A_type_is_what_it_derives_from_and_implements()
    {
        var card = new ProgramType("Shop.Card", "class", new HashSet<string> { "Shop.IPay", "System.Object" }, Own: true);
        Assert.True(card.IsA("Shop.Card"));
        Assert.True(card.IsA("Shop.IPay"));
        // By name alone: the last part of something it is.
        Assert.True(card.IsA("IPay"));
        Assert.True(card.IsA("Object"));
        Assert.False(card.IsA("Pay"));
        Assert.False(card.IsA("Other.IPay"));
        Assert.False(card.IsA("Card"));
    }

    [Fact]
    public void The_types_a_key_may_name_are_the_programs_own_first()
    {
        var pay = new ProgramType("Shop.IPay", "interface", new HashSet<string>(), Own: true);
        var card = new ProgramType("Shop.Card", "class", new HashSet<string> { "Shop.IPay" }, Own: true);
        var coin = new ProgramType("Shop.Coin", "value", new HashSet<string> { "Shop.IPay" }, Own: true);
        var kind = new ProgramType("Shop.Kind", "enum", new HashSet<string> { "Shop.IPay" }, Own: true);
        var wire = new ProgramType("Bank.Wire", "class", new HashSet<string> { "Shop.IPay" }, Own: false);
        var text = new ProgramType("Bank.Text", "class", new HashSet<string>(), Own: false);
        var types = new ProgramTypes([wire, text, kind, coin, card, pay]);

        // Classes, values and interfaces; not enumerations.
        Assert.Equal(["Shop.Card", "Shop.Coin", "Shop.IPay", "Bank.Text", "Bank.Wire"], types.Candidates(new TypeType(null)).Select(t => t.FullName));
        // What implements it, not the interface itself.
        Assert.Equal(["Shop.Card", "Shop.Coin", "Bank.Wire"], types.Candidates(new TypeType("Shop.IPay")).Select(t => t.FullName));
        Assert.Empty(types.Candidates(new TypeType("Shop.INope")));
    }

    // ── a document against its profile ──

    private const string Shop = """
        tqueen 1.0;
        profile shop: "A shop"
        chunk SHOP required:
           name: TEXT = $file
           kind: [store, kiosk] = store
           size: INT(1..10)
           owner: NAME  required when kind == kiosk
           till: BOOL  only when kind == store
           old: TEXT  deprecated "use `name`"
           tags: LIST(IDENTIFIER)  many
           id: IDENTIFIER  required
           logo: BYTES(max 4)
        chunk ITEM many:
           sku: TEXT  required
           box: [small, large] = small
           fragile: BOOL  only when box == large
        chunk EXTRA open INT:
           base: TEXT
        rules:
           error QN150 when SHOP.kind == kiosk and SHOP.size == 10: "a kiosk is smaller than 10"
           warning when SHOP.name == shop: "a shop is not called shop"
           warning QN151 when exists(EXTRA.base): "extras are going away"
        """;

    private static QueenProfile Profile(string text = Shop, string name = "shop")
    {
        var problems = new List<QueenDiagnostic>();
        var profile = ProfileParser.Parse(text, $"{name}/template.tqueen", name, problems)!;
        Told.Exactly(problems);
        return profile;
    }

    /// <summary>What a document (after its <c>queen 1.0;</c> line: its first line is 2) is told by the shop profile.</summary>
    private static string[] Check(string body, QueenProfile? profile = null, string file = "Corner/shop.queen")
    {
        var diagnostics = new List<QueenDiagnostic>();
        var document = QueenParser.Parse("queen 1.0;\n" + body, file, diagnostics)!;
        QueenValidator.Validate(document, profile ?? Profile(), diagnostics);
        Assert.All(diagnostics, d => Assert.Equal(file, d.File));
        return Told.Show(diagnostics);
    }

    [Fact]
    public void A_document_that_follows_its_profile_is_told_nothing()
    {
        Assert.Empty(Check("chunk SHOP:\n   name: Corner,\n   kind: store,\n   size: 10,\n   till: true,\n   tags: one,\n   tags: [two, three],\n   id: c1,\n   logo: hex\"01020304\"\nchunk ITEM:\n   sku: A-1\nchunk ITEM:\n   sku: A-2,\n   box: large,\n   fragile: true\n"));
    }

    [Fact]
    public void A_required_chunk_that_is_missing_is_QN120()
    {
        // (The name it would have by default, `shop`, is what the profile's second rule warns of.)
        Assert.Equal(["QN120 1:1 a `shop` file has a `chunk SHOP:`", "QN142? 1:1 a shop is not called shop"], Check("chunk ITEM:\n   sku: A-1\n"));
        Assert.Equal(["QN120 1:1 a `shop` file has a `chunk SHOP:`", "QN142? 1:1 a shop is not called shop"], Check(""));
    }

    [Fact]
    public void A_required_key_that_is_missing_is_QN122_at_its_chunk()
    {
        Assert.Equal(["QN122 2:1 SHOP needs a `id` (a name (letters, digits and `_`))"], Check("chunk SHOP:\n   name: Corner\n"));
        // Each chunk of a `many` chunk on its own.
        Assert.Equal(["QN122 6:3 ITEM needs a `sku` (text)"], Check("chunk SHOP:\n   name: Corner, id: c1\nchunk ITEM:\n   sku: A-1\n  chunk ITEM:\n   box: small\n"));
    }

    [Fact]
    public void A_key_the_chunk_does_not_have_is_a_QN121_warning_at_its_value()
    {
        Assert.Equal(["QN121? 4:12 `colour` is not a SHOP key (name, kind, size, owner, till, old, tags, id, logo)"],
            Check("chunk SHOP:\n   name: Corner, id: c1,\n   colour: red\n"));
        // Its value is not checked, and it may be there twice.
        Assert.Equal(["QN121? 3:32 `nope` is not a SHOP key (name, kind, size, owner, till, old, tags, id, logo)", "QN121? 3:46 `nope` is not a SHOP key (name, kind, size, owner, till, old, tags, id, logo)"],
            Check("chunk SHOP:\n   name: Corner, id: c1, nope: [1, 2], nope: 2\n"));
    }

    [Fact]
    public void A_key_set_twice_is_QN011_at_the_second_unless_it_is_many()
    {
        Assert.Equal(["QN011 4:4 `size` is set twice in chunk `SHOP`", "QN011 5:4 `size` is set twice in chunk `SHOP`"],
            Check("chunk SHOP:\n   name: Corner, id: c1, size: 1,\n   size: 2,\n   size: 3,\n   tags: a, tags: b\n"));
        // Once in each chunk of a `many` chunk is once.
        Assert.Empty(Check("chunk SHOP:\n   name: Corner, id: c1\nchunk ITEM:\n   sku: A\nchunk ITEM:\n   sku: B\n"));
    }

    [Fact]
    public void A_value_of_the_wrong_type_is_QN124_at_the_value()
    {
        Assert.Equal([
                "QN124 3:10 `kind` is `store` or `kiosk`, not `stall`",
                "QN124 4:10 `size` is a whole number from 1 to 10, not `11`",
                "QN124 5:10 `till` is `true` or `false`, not `yes`",
                // …and, the kind not being `store`, it would do nothing.
                "QN126? 5:10 `till` is for when kind == store: here it does nothing",
                "QN124 6:10 `tags` is a name (letters, digits and `_`), or a list of them, not `[ok, two words]`",
                "QN124 7:8 `id` is a name (letters, digits and `_`), not `[c1]`",
                "QN124 8:10 `logo` is bytes (`b64\"…\"`, `hex\"…\"` or `@file`), 4 bytes at most, not `logo.png`",
                "QN142? 1:1 a shop is not called shop",
            ],
            Check("chunk SHOP:\n   kind: stall,\n   size: 11,\n   till: yes,\n   tags: [ok, two words],\n   id: [c1],\n   logo: logo.png\n"));
    }

    /// <summary>A message shows a value as written; long bytes by how many they are.</summary>
    [Fact]
    public void Bytes_in_a_message_are_shown_by_their_size_when_they_are_long()
    {
        string hex = string.Concat(Enumerable.Repeat("ab", 25));
        Assert.Equal(["QN124 2:26 `id` is a name (letters, digits and `_`), not `b64\"…\" (25 bytes)`"], Check($"chunk SHOP: name: x, id: hex\"{hex}\"\n"));
        Assert.Equal(["QN124 2:26 `id` is a name (letters, digits and `_`), not `b64\"AQID\"`"], Check("chunk SHOP: name: x, id: hex\"010203\"\n"));
        // In a list, as written.
        Assert.Equal([$"QN124 2:27 `name` is text, not `[b64\"{Convert.ToBase64String(Convert.FromHexString(hex))}\", b64\"AQ==\"]`"],
            Check($"chunk SHOP: id: c1, name: [hex\"{hex}\", hex\"01\"]\n"));
    }

    [Fact]
    public void An_open_chunk_takes_other_keys_of_its_type()
    {
        Assert.Equal(new[] { "QN151? 4:10 extras are going away", "QN124 6:11 `spare` is a whole number, not `many`" }.Order(),
            Check("chunk SHOP: name: Corner, id: c1\nchunk EXTRA:\n   base: anything at all,\n   first: 1,\n   spare: many\n").Order());
    }

    [Fact]
    public void A_key_a_condition_requires_is_QN125_at_its_chunk()
    {
        Assert.Equal(["QN125 2:3 kind == kiosk: SHOP needs `owner` (a name (`Namespace.Type`))"], Check("  chunk SHOP:\n   name: Corner, id: c1,\n   kind: kiosk\n"));
        Assert.Empty(Check("chunk SHOP:\n   name: Corner, id: c1, kind: kiosk, owner: Ana.Perez\n"));
        // The default does not ask for it.
        Assert.Empty(Check("chunk SHOP:\n   name: Corner, id: c1\n"));
    }

    [Fact]
    public void A_key_set_where_its_condition_does_not_hold_is_a_QN126_warning_at_its_value()
    {
        Assert.Equal(["QN126? 4:42 `till` is for when kind == store: here it does nothing"],
            Check("chunk SHOP:\n   name: Corner, id: c1, owner: Ana,\n   kind: kiosk,                    till: true\n"));
        // Holding by the default, and by the chunk's own value in a `many` chunk.
        Assert.Empty(Check("chunk SHOP:\n   name: Corner, id: c1, till: false\n"));
        Assert.Equal(["QN126? 7:21 `fragile` is for when box == large: here it does nothing"],
            Check("chunk SHOP:\n   name: Corner, id: c1\nchunk ITEM:\n   sku: A, box: large, fragile: true\nchunk ITEM:\n   sku: B, fragile: true\n"));
    }

    [Fact]
    public void A_deprecated_key_is_a_QN143_warning_at_the_key()
    {
        Assert.Equal(["QN143? 3:4 `old` is deprecated: use `name`"], Check("chunk SHOP:\n   old: Corner Shop, id: c1, name: Corner\n"));
    }

    [Fact]
    public void Bytes_are_no_more_than_the_key_takes_and_their_file_is_there()
    {
        string folder = TestEnvironment.TempFolder("profile-bytes");
        try
        {
            string file = Path.Combine(folder, "shop.queen");
            File.WriteAllBytes(Path.Combine(folder, "small.bin"), [1, 2, 3, 4]);
            File.WriteAllBytes(Path.Combine(folder, "large.bin"), new byte[2048]);
            Assert.Empty(Check("chunk SHOP: name: Corner, id: c1, logo: @small.bin\n", file: file));
            Assert.Equal(["QN128 2:41 `logo` takes 4 bytes at most, not 2KB"], Check("chunk SHOP: name: Corner, id: c1, logo: @large.bin\n", file: file));
            Assert.Equal(["QN127 2:41 `logo`: `gone/logo.png` is not there (a path relative to the file's folder)"], Check("chunk SHOP: name: Corner, id: c1, logo: @gone\\logo.png\n", file: file));
            Assert.Equal(["QN128 2:41 `logo` takes 4 bytes at most, not 5 bytes"], Check("chunk SHOP: name: Corner, id: c1, logo: hex\"0102030405\"\n", file: file));
            Assert.Empty(Check("chunk SHOP: name: Corner, id: c1, logo: b64\"\"\n", file: file));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Each_of_a_lists_bytes_is_checked()
    {
        var profile = Profile("tqueen 1.0;\nprofile art: \"Art\"\nchunk ART:\n   icons: LIST(BYTES(max 2))\n   any: BYTES | TEXT\n", "art");
        Assert.Equal(["QN128 2:31 `icons` takes 2 bytes at most, not 3 bytes", "QN127 2:44 `icons`: `nope.bin` is not there (a path relative to the file's folder)"],
            Check("chunk ART: icons: [hex\"0102\", hex\"010203\", @nope.bin], any: plain text\n", profile, "Gallery/art.queen"));
    }

    [Fact]
    public void A_chunk_written_twice_is_QN008_at_its_name_unless_it_is_many()
    {
        Assert.Equal(["QN008 4:9 chunk `SHOP` appears twice (a `shop` file has one: its template says `chunk SHOP many` for several)"],
            Check("chunk SHOP:\n   name: Corner, id: c1\nchunk   SHOP:\n   name: Other, id: c2\n"));
    }

    [Fact]
    public void A_chunk_the_profile_does_not_have_is_a_QN141_warning()
    {
        Assert.Equal(["QN141? 4:2 `STOCK` is not a chunk of a `shop` file (SHOP, ITEM, EXTRA)"],
            Check("chunk SHOP:\n   name: Corner, id: c1\n chunk STOCK:\n   anything: [goes, here]\n"));
        // Twice: an error, whatever it is.
        Assert.Equal(["QN141? 3:1 `STOCK` is not a chunk of a `shop` file (SHOP, ITEM, EXTRA)", "QN008 4:7 chunk `STOCK` appears twice", "QN141? 4:1 `STOCK` is not a chunk of a `shop` file (SHOP, ITEM, EXTRA)"],
            Check("chunk SHOP: name: Corner, id: c1\nchunk STOCK:\nchunk STOCK:\n"));
    }

    [Fact]
    public void A_profile_with_open_chunks_keeps_other_chunks_as_written()
    {
        var open = Profile("tqueen 1.0;\nprofile free: \"Free\"\nopen chunks\nchunk A:\n   x: INT\n", "free");
        Assert.Empty(Check("chunk A: x: 1\nchunk ANYTHING:\n   goes: [here]\n", open, "f/free.queen"));
        Assert.Equal(["QN008 4:7 chunk `ANYTHING` appears twice"], Check("chunk A: x: 1\nchunk ANYTHING:\nchunk ANYTHING:\n", open, "f/free.queen"));
    }

    [Fact]
    public void A_rule_is_reported_with_its_code_at_the_first_key_it_reads_that_the_file_sets()
    {
        Assert.Equal(["QN150 4:10 a kiosk is smaller than 10"], Check("chunk SHOP:\n   name: Corner, id: c1, owner: Ana,\n   kind: kiosk,\n   size: 10\n"));
        Assert.Empty(Check("chunk SHOP:\n   name: Corner, id: c1, owner: Ana,\n   kind: kiosk,\n   size: 9\n"));
    }

    /// <summary>A key the file does not set reads as its default: <c>$file</c> is the file's name, <c>$folder</c> its folder's.</summary>
    [Fact]
    public void A_rule_reads_a_default_filled_in_and_is_reported_at_the_top_when_no_key_is_set()
    {
        Assert.Equal(["QN142? 1:1 a shop is not called shop"], Check("chunk SHOP:\n   id: c1\n"));
        Assert.Equal(["QN142? 3:10 a shop is not called shop"], Check("chunk SHOP:\n   name: shop, id: c1\n"));
        Assert.Empty(Check("chunk SHOP:\n   id: c1\n", file: "Corner/other.queen"));

        var byFolder = Profile("tqueen 1.0;\nprofile shop: \"A shop\"\nchunk SHOP:\n   name: TEXT = $folder\n   id: TEXT\nrules:\n   error when SHOP.name == Corner: \"not the folder's name\"\n");
        Assert.Equal(["QN142 1:1 not the folder's name"], Check("chunk SHOP:\n   id: c1\n", byFolder));
        Assert.Empty(Check("chunk SHOP:\n   id: c1\n", byFolder, "Elsewhere/shop.queen"));
        Assert.Equal("Corner", QueenValidator.Fill("$folder", "Corner", "Corner/shop.queen"));
        Assert.Equal("shop", QueenValidator.Fill("$file", "Corner", "Corner/shop.queen"));
        Assert.Equal("$other", QueenValidator.Fill("$other", "Corner", "Corner/shop.queen"));
    }

    /// <summary>A rule's key without its chunk (TQ009 in the template) is a key no file sets.</summary>
    [Fact]
    public void A_rule_whose_key_names_no_chunk_reads_nothing()
    {
        var problems = new List<QueenDiagnostic>();
        var profile = ProfileParser.Parse("tqueen 1.0;\nprofile shop: \"A shop\"\nchunk SHOP:\n   size: INT\nrules:\n   error when size == 1: \"never\"\n   warning QN152 when size != 1: \"always\"\n", "shop/template.tqueen", "shop", problems)!;
        Assert.Equal(["TQ009", "TQ009"], problems.Select(p => p.Code));
        Assert.Equal(["QN152? 1:1 always"], Check("chunk SHOP:\n   size: 1\n", profile));
    }

    [Fact]
    public void Values_not_evaluated_yet_are_not_checked()
    {
        Assert.Empty(Check("chunk SHOP:\n   name: Corner, id: $[Id()], size: $[1 + 1], tags: [a, x$[n]]\n"));
        // What is around them is.
        Assert.Equal(["QN124 3:37 `kind` is `store` or `kiosk`, not `stall`"], Check("chunk SHOP:\n   name: Corner, id: $[Id()], kind: stall\n"));
    }

    [Fact]
    public void A_value_as_written_is_checked_against_one_key()
    {
        var profile = Profile();
        Assert.Null(QueenValidator.Problem(profile, "SHOP", "size", "3"));
        Assert.Equal("`size` is a whole number from 1 to 10", QueenValidator.Problem(profile, "SHOP", "size", "30"));
        Assert.Equal("`kind` is `store` or `kiosk`", QueenValidator.Problem(profile, "SHOP", "kind", "true"));
        Assert.Equal("`nope` is not a SHOP key", QueenValidator.Problem(profile, "SHOP", "nope", "1"));
        Assert.Equal("`size` is not a NOPE key", QueenValidator.Problem(profile, "NOPE", "size", "1"));
        // An open chunk's other keys are not keys with a type of their own.
        Assert.Equal("`first` is not a EXTRA key", QueenValidator.Problem(profile, "EXTRA", "first", "1"));
    }
}
