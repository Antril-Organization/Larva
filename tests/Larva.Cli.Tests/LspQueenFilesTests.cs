namespace Larva.Cli.Tests;

/// <summary>
/// Queen files in the editor (<c>larva lsp</c>), from the profile their name chooses: what is completed for each kind
/// of value, what a hover explains, and the same for a profile's own <c>.tqueen</c> template.
/// </summary>
public sealed class LspQueenFilesTests
{
    private const string ShopTemplate = """
        tqueen 1.0;
        profile shop: "A shop's settings"
        /// The shop.
        chunk SHOP required:
           /// Its name.
           name: TEXT = $folder
           size: INT(1..10) = 3
           owner: TEXT  example "Ana"
           logo: BYTES(max 1KB)
           mode: [day, night] = day
           tags: LIST([a, b])
           either: [x, y] | INT
           here: RPATH
           there: APATH
           dir: FOLDER
           pic: FILE(.png)
           proj: FILE(profile project)
           any: PATH
           handler: TYPE
        chunk FLAGS open BOOL:
           known: BOOL
        chunk EXTRA many:
           note: TEXT

        """;

    private const string Program = "import System;\n\ninto namespace App\n{\n\t/// A zebra.\n\tpublic class Zebra { }\n\tpublic interface IRun { }\n\tpublic value Dot { public i32 X; }\n\tMain()\n\t{\n\t\tConsole.WriteLine(\"hello\");\n\t}\n}\n";

    /// <summary>
    /// A repository with a profile of its own (<c>shop</c>) and a project in <c>app</c> with a program, a few files and
    /// folders beside it; the bench and the project's folder.
    /// </summary>
    private static (Bench Bench, string App) Shop()
    {
        var bench = new Bench("lsp-shop");
        bench.Folder(".git");
        bench.Folder(Path.Combine(".larva", "profiles", "shop"), ("template.tqueen", ShopTemplate));
        string app = bench.Folder("app", ("project.queen", "queen 1.0;\nchunk PROJ:\n   name: App\n"), ("Program.ant", Program),
            (Path.Combine("assets", "logo.png"), ""), (Path.Combine("assets", "notes.txt"), ""), (".hidden", ""));
        Directory.CreateDirectory(Path.Combine(app, "bin"));
        return (bench, app);
    }

    /// <summary>A document's lines, found by how they start: what is asked is asked at the end of a line (before its final comma).</summary>
    private sealed class Lines(params string[] lines)
    {
        public string Text => string.Join("\n", lines) + "\n";

        public int Of(string start)
        {
            // The line that is exactly that, else the first that starts with it.
            int line = Array.IndexOf(lines, start);
            if (line < 0)
                line = Array.FindIndex(lines, l => l.StartsWith(start, StringComparison.Ordinal));
            Assert.True(line >= 0, $"a line starts with `{start}`");
            return line;
        }

        public int End(string start) => lines[Of(start)].TrimEnd(',').Length;
    }

    [Fact]
    public void The_values_of_a_key_are_completed_by_its_type()
    {
        var (bench, app) = Shop();
        string shop = Path.Combine(app, "shop.queen");
        var lines = new Lines(
            "queen 1.0;",
            "chunk SHOP:",
            "   name: ,",
            "   owner: ,",
            "   logo: ,",
            "   logo: @as,",
            "   mode: ,",
            "   tags: [a, ,",
            "   either: ,",
            "   here: C:/,",
            "   there: rel,",
            "   dir: ,",
            "   pic: assets/,",
            "   proj: ,",
            "   any: .,",
            "   size: 3 // c",
            "   unknown: ,",
            "   name: App, si",
            "   ",
            "chunk ",
            "chunk FLAGS:",
            "   other: ",
            "chunk NOPE:",
            "   key: ");
        using var server = new LspSession(bench.In("app"), bench.Root);
        server.Open(shop, lines.Text);
        List<string>? At(string start) => server.Labels(shop, lines.Of(start), lines.End(start));

        // A default (`$folder` filled in) and an example are offered when the type has no values of its own.
        Assert.Equal(["app"], At("   name: ,"));
        var name = server.Completion(shop, lines.Of("   name: ,"), lines.End("   name: ,"))![0]!;
        Assert.Equal("The default. Its name.\n\nTakes text. Default: `$folder`.", (string?)name["documentation"]!["value"]);
        Assert.Equal(["Ana"], At("   owner: "));
        var owner = server.Completion(shop, lines.Of("   owner: "), lines.End("   owner: "))![0]!;
        Assert.StartsWith("Example. ", (string?)owner["documentation"]!["value"]);

        // Bytes: the ways they are written; after `@`, the files there are (the `@` is kept).
        Assert.Equal(["@", "b64\"\"", "hex\"\""], At("   logo: ,"));
        var file = server.Completion(shop, lines.Of("   logo: ,"), lines.End("   logo: ,"))![0]!;
        Assert.Equal("editor.action.triggerSuggest", (string?)file["command"]!["command"]);
        Assert.StartsWith("The bytes of a file, relative to this file's folder", (string?)file["documentation"]!["value"]);
        Assert.Equal(["assets/", "Program.ant", "project.queen"], At("   logo: @as"));
        var asset = server.Completion(shop, lines.Of("   logo: @as"), lines.End("   logo: @as"))![0]!;
        Assert.Equal(10, (int?)asset["textEdit"]!["range"]!["start"]!["character"]);

        // Lists of words, alone, in a list and in a union.
        Assert.Equal(["day", "night"], At("   mode: "));
        Assert.Equal(["a", "b"], At("   tags: [a, "));
        Assert.Equal(["x", "y"], At("   either: "));
        Assert.Equal(["true", "false"], At("   other: "));

        // Paths: a relative one is not completed from an absolute start, nor an absolute one from a relative start.
        Assert.Empty(At("   here: C:/")!);
        Assert.Empty(At("   there: rel")!);
        // A folder: folders only (bin too); a file of some extensions: those, in the folder written; a file of a profile.
        Assert.Equal(["assets/", "bin/"], At("   dir: "));
        Assert.Equal(["logo.png"], At("   pic: assets/"));
        var picture = server.Completion(shop, lines.Of("   pic: assets/"), lines.End("   pic: assets/"))![0]!;
        Assert.Equal(17, (int?)picture["kind"]);
        Assert.Equal(lines.End("   pic: assets/"), (int?)picture["textEdit"]!["range"]!["start"]!["character"]);
        Assert.Equal(["assets/", "project.queen"], At("   proj: "));
        // Hidden files only once a dot is written.
        Assert.Equal([".hidden", "assets/", "Program.ant", "project.queen"], At("   any: ."));

        // Keys: those of the chunk (and `chunk` on a line with no entry before); the chunks after `chunk`.
        var keys = At("   ")!;
        Assert.Equal(["name", "size", "owner"], keys.Take(3));
        Assert.Equal("chunk", keys[^1]);
        var second = At("   name: App, si")!;
        Assert.Contains("size", second);
        Assert.DoesNotContain("chunk", second);
        Assert.Equal(["SHOP", "FLAGS", "EXTRA"], At("chunk "));

        // Nothing to say: after a comment, a key the chunk does not have, a chunk the profile does not have, past the end.
        Assert.Null(At("   size: 3 // c"));
        Assert.Null(At("   unknown: "));
        Assert.Null(At("   key: "));
        Assert.Null(server.Labels(shop, 99, 0));
        Assert.Equal(0, server.Exit());
    }

    [Fact]
    public void A_type_value_is_completed_and_explained_with_the_program_s_types()
    {
        var (bench, app) = Shop();
        string shop = Path.Combine(app, "shop.queen");
        const string text = "queen 1.0;\nchunk SHOP:\n   handler: App.Zebra\n";
        using var server = new LspSession(bench.In("app"), bench.Root);
        server.Open(shop, text);
        var problems = server.Diagnostics(shop);
        Assert.True(problems is { Count: 0 }, "a type of the program is a good value: " + problems?.ToJsonString() + server.Log);

        // The program's own types first, then the libraries'.
        var items = server.Completion(shop, 2, 16)!;
        Assert.Equal(["App.Dot", "App.IRun", "App.Zebra"], items.Take(3).Select(i => (string?)i!["label"]));
        Assert.Contains(items, i => (string?)i!["label"] == "System.Console" && (string?)i["detail"] == "class of a library");
        var dot = items[0]!;
        Assert.Equal(22, (int?)dot["kind"]);
        Assert.Equal("value of the program", (string?)dot["detail"]);
        Assert.Equal("0App.Dot", (string?)dot["sortText"]);
        Assert.Equal("**value App.Dot**\n\nProgram.ant:8", (string?)dot["documentation"]!["value"]);
        Assert.Equal(12, (int?)dot["textEdit"]!["range"]!["start"]!["character"]);
        Assert.Equal(8, (int?)items[1]!["kind"]);
        Assert.Equal(7, (int?)items[2]!["kind"]);

        Assert.Equal("**class App.Zebra**\n\nIs: `System.Any`\n\nA zebra.\n\nProgram.ant:6", server.Hover(shop, 2, 16));

        // A type the program does not have is the file's problem.
        server.Change(shop, text.Replace("App.Zebra", "App.Horse"));
        var missing = server.Diagnostics(shop);
        Assert.True(missing is { Count: 1 } && (string?)missing[0]!["code"] == "QN144", "a type there is not: " + missing?.ToJsonString());
        Assert.Equal(0, server.Exit());
    }

    [Fact]
    public void A_hover_explains_the_words_chunks_and_keys_of_a_queen_file()
    {
        var (bench, app) = Shop();
        string shop = Path.Combine(app, "shop.queen");
        var lines = new Lines(
            "queen 1.0;",
            "chunk SHOP:",
            "   name: App,",
            "   size: 3,",
            "   owner: Ana,",
            "   either: x,",
            "   logo: b64\"AA\", ok: true,",
            "   x: $[Env(\"A\")] ",
            "   ",
            "// chunk SHOP",
            "chunk FLAGS:",
            "   known: false");
        using var server = new LspSession(bench.In("app"), bench.Root);
        server.Open(shop, lines.Text);
        string? At(string start, int character) => server.Hover(shop, lines.Of(start), character);

        Assert.StartsWith("**queen 1.0;** The header of a queen file", At("queen", 2));
        string? chunk = At("chunk SHOP:", 2);
        Assert.StartsWith("**chunk NAME:** A section of the file", chunk);
        Assert.EndsWith("The chunks of a `shop` file: `SHOP`, `FLAGS`, `EXTRA` (many).", chunk);
        Assert.StartsWith("**chunk SHOP**\n\nThe shop.\n\nKeys: `name`, `size`, `owner`,", At("chunk SHOP:", 8));
        Assert.Equal("**chunk FLAGS**\n\n\n\nKeys: `known`", At("chunk FLAGS:", 8));

        Assert.Equal("**SHOP name**\n\nIts name.\n\nTakes text. Default: `$folder`.", At("   name:", 5));
        Assert.Equal("**SHOP size**\n\n\n\nTakes a whole number from 1 to 10. Default: `3`.", At("   size:", 5));
        Assert.Equal("**SHOP owner**\n\n\n\nTakes text.\n\nExample: `owner: Ana`", At("   owner:", 5));
        Assert.Equal("**SHOP either**\n\n\n\nTakes `x` or `y`, or a whole number.", At("   either:", 5));

        Assert.StartsWith("**b64\"…\"** Bytes written in base64", At("   logo:", 10));
        Assert.Equal("**true**", At("   logo:", 24));
        Assert.Equal("**false**", At("   known:", 12));
        var computed = server.At("hover", shop, lines.Of("   x:"), 9)!;
        Assert.StartsWith("**$[expression]** A value computed when the project is loaded", (string?)computed["contents"]!["value"]);
        Assert.Equal(6, (int?)computed["range"]!["start"]!["character"]);
        Assert.Equal(17, (int?)computed["range"]!["end"]!["character"]);

        // Nothing to say: a value that is no word of the format, an empty place, a comment, past the end.
        Assert.Null(At("   owner:", 11));
        Assert.Null(At("   ", 1));
        Assert.Null(At("// chunk", 5));
        Assert.Null(server.Hover(shop, 99, 0));
        // A queen file no profile has the name of, and one that is not open.
        string other = Path.Combine(app, "other.queen");
        server.Open(other, "queen 1.0;\nchunk SHOP:\n   name: App\n");
        Assert.Null(server.Hover(other, 1, 8));
        Assert.Null(server.Labels(other, 2, 9));
        Assert.Null(server.Hover(Path.Combine(app, "closed.queen"), 0, 2));
        Assert.Equal(0, server.Exit());
    }

    private static readonly Lines Template = new(
        "tqueen 1.0;",
        "profile shop: \"A shop\" extends ",
        "/// The shop.",
        "chunk SHOP required many open:",
        "   /// Its mode.",
        "   mode: [day, night] = day",
        "   lights: BOOL  only when mode == night",
        "   size: ",
        "   name: TEXT ",
        "   file: FILE(profile ",
        "   need: TEXT  required when ",
        "   pick: TEXT  only when mode in [day, ",
        "   both: TEXT  only when not (",
        "   ex: TEXT  only when exists(",
        "   two: INT | ",
        "chunk EXTRA ",
        "",
        "// a comment",
        "rules:",
        "   ",
        "   error when ",
        "   error when SHOP.mode != ",
        "   warning when SHOP.mode == night and SHOP.lights == false: \"dark\"",
        "   error when SHOP.",
        "open chunks");

    /// <summary>A repository with two profiles: <c>base</c>, and <c>shop</c> whose template is being written (open in the editor as <see cref="Template"/>).</summary>
    private static (Bench Bench, string Template) Profiles()
    {
        var bench = new Bench("lsp-template");
        bench.Folder(".git");
        bench.Folder(Path.Combine(".larva", "profiles", "base"), ("template.tqueen", "tqueen 1.0;\nprofile base: \"The base\"\nchunk BASE:\n   id: INT\n"));
        string shop = bench.Folder(Path.Combine(".larva", "profiles", "shop"));
        return (bench, Path.Combine(shop, "template.tqueen"));
    }

    [Fact]
    public void A_template_is_completed_with_its_words_types_and_what_it_declares()
    {
        var (bench, template) = Profiles();
        using var server = new LspSession(bench.In("."), bench.Root);
        server.Open(template, Template.Text);
        List<string>? At(string start) => server.Labels(template, Template.Of(start), Template.End(start));

        // The words a line starts with; a chunk's modifiers; a key's type, then its modifiers.
        Assert.Equal(["chunk", "profile", "rules:", "open chunks"], server.Labels(template, 16, 0));
        Assert.Equal(["required", "many", "open"], At("chunk EXTRA "));
        var types = At("   size: ")!;
        Assert.Equal(["TEXT", "IDENTIFIER", "NAME", "TYPE", "BYTES", "INT"], types.Take(6));
        Assert.Contains("LIST", types);
        Assert.Equal(types, At("   two: INT | "));
        Assert.Equal(["required", "many", "only when", "required when", "deprecated \"\"", "example \"\"", "="], At("   name: TEXT "));
        var only = server.Completion(template, Template.Of("   name: TEXT "), Template.End("   name: TEXT "))![2]!;
        Assert.StartsWith("**only when CONDITION**", (string?)only["documentation"]!["value"]);

        // The other profiles this place sees, after `extends` and for a file of a profile.
        var profiles = At("profile shop")!;
        Assert.Contains("base", profiles);
        Assert.Contains("project", profiles);
        Assert.DoesNotContain("shop", profiles);
        Assert.Equal(profiles, At("   file: FILE(profile "));

        // In a condition of a key: its chunk's keys, the chunks, `not` and `exists(`; in a rule, the chunks only.
        var condition = At("   need: TEXT  required when ")!;
        Assert.Equal(["mode", "lights"], condition.Take(2));
        Assert.Equal(["SHOP.", "EXTRA.", "not", "exists("], condition.TakeLast(4));
        Assert.Equal(condition, At("   both: TEXT  only when not ("));
        Assert.Equal(condition, At("   ex: TEXT  only when exists("));
        Assert.Equal(["SHOP.", "EXTRA.", "not", "exists("], server.Labels(template, Template.Of("   error when "), "   error when ".Length));

        // The values a key compares with; a chunk's keys after its dot; a rule's first words.
        Assert.Equal(["day", "night"], At("   pick: TEXT  only when mode in [day, "));
        Assert.Equal(["day", "night"], At("   error when SHOP.mode != "));
        Assert.Equal(["mode", "lights"], At("   error when SHOP.")!.Take(2));
        Assert.Equal(["error when", "warning when"], server.Labels(template, Template.Of("   "), 3));

        // Nothing in a comment, nor past the end.
        Assert.Null(At("// a comment"));
        Assert.Null(server.Labels(template, 99, 0));
        Assert.Equal(0, server.Exit());
    }

    [Fact]
    public void A_hover_explains_the_words_of_a_template_and_what_it_declares()
    {
        var (bench, template) = Profiles();
        using var server = new LspSession(bench.In("."), bench.Root);
        server.Open(template, Template.Text);
        string? At(string start, int character) => server.Hover(template, Template.Of(start), character);

        Assert.StartsWith("**tqueen 1.0;** The header of a template", At("tqueen", 2));
        Assert.StartsWith("**profile NAME: \"what it is\"**", At("profile shop", 3));
        Assert.StartsWith("**profile NAME extends BASE:**", At("profile shop", 26));
        Assert.StartsWith("**chunk SHOP** required many open\n\nThe shop.\n\nKeys: `mode`, `lights`,", At("chunk SHOP", 8));
        Assert.StartsWith("**required** (of a chunk)", At("chunk SHOP", 14));
        Assert.StartsWith("**many** (of a chunk)", At("chunk SHOP", 22));
        Assert.StartsWith("**open [TYPE]** (of a chunk)", At("chunk SHOP", 27));
        Assert.StartsWith("**open chunks**", At("open chunks", 2));
        Assert.StartsWith("**open chunks**", At("open chunks", 8));
        Assert.StartsWith("**rules:**", At("rules:", 2));

        // A key where it is declared and where a condition or a rule names it; the words around it.
        const string mode = "**SHOP mode**\n\nIts mode.\n\nTakes `day` or `night`. Default: `day`.";
        Assert.Equal(mode, At("   mode:", 5));
        Assert.Equal(mode, At("   lights:", 28));
        Assert.Equal(mode, At("   warning when", 20));
        Assert.StartsWith("**= DEFAULT**", At("   mode:", 23));
        Assert.StartsWith("**only when CONDITION**", At("   lights:", 18));
        Assert.StartsWith("**key == value**", At("   lights:", 33));
        Assert.StartsWith("**required when CONDITION**", At("   need:", 16));
        Assert.StartsWith("**warning [CODE] when CONDITION: \"message\"**", At("   warning when", 5));
        Assert.StartsWith("**warning [CODE] when CONDITION: \"message\"**", At("   warning when", 12));
        Assert.StartsWith("**error [CODE] when CONDITION: \"message\"**", At("   error when SHOP.mode", 12));

        // Nothing to say: a value, an empty line, a comment, past the end.
        Assert.Null(At("   warning when", 33));
        Assert.Null(server.Hover(template, 16, 0));
        Assert.Null(At("// a comment", 5));
        Assert.Null(server.Hover(template, 99, 0));
        Assert.Equal(0, server.Exit());
    }
}
