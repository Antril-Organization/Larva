using System.Text.Json.Nodes;

namespace Larva.Cli.Tests;

/// <summary>
/// <c>larva lsp</c> and what a source is analyzed with: the other sources of its folder when it is of no project (or of
/// one whose project file has errors), a dependency kept apart, the editor's own text for a file not saved yet, the
/// borrow check once the analysis finds no error, a profile's template saved, and a language pack that cannot be used.
/// </summary>
public sealed class LspProjectsTests
{
    /// <summary>Where <paramref name="what"/> is in <paramref name="text"/> (its last character with <paramref name="end"/>): line and character.</summary>
    private static (int Line, int Character) Place(string text, string what, bool end = false)
    {
        int at = text.IndexOf(what, StringComparison.Ordinal);
        Assert.True(at >= 0, $"`{what}` is in the text");
        if (end)
            at += what.Length - 1;
        int line = text[..at].Count(c => c == '\n');
        return (line, at - (text.LastIndexOf('\n', at) + 1));
    }

    private const string Helper = "into namespace App\n{\n\tpublic class Helper\n\t{\n\t\tpublic static Twice(i32 v) : i32 { return v * 2; }\n\t}\n}\n";
    private const string Main = "import System;\n\ninto namespace App\n{\n\tMain()\n\t{\n\t\tConsole.WriteLine(Helper.Twice(2));\n\t}\n}\n";

    [Fact]
    public void A_source_of_no_project_is_analyzed_with_the_other_sources_of_its_folder()
    {
        var bench = new Bench("lsp-loose");
        string folder = bench.Folder("loose", ("Main.ant", Main), ("Helper.ant", Helper));
        string main = Path.Combine(folder, "Main.ant");
        using var server = new LspSession(bench.In("loose"), bench.Root);
        server.Open(main, Main, "antril");
        var problems = server.Diagnostics(main);
        Assert.True(problems is { Count: 0 }, "the folder's other source is part of the program: " + problems?.ToJsonString() + server.Log);
        var (line, character) = Place(Main, "Twice");
        Assert.Contains("Twice(i32 v) : i32", server.Hover(main, line, character + 1));
        var definition = server.At("definition", main, line, character + 1)!;
        Assert.EndsWith("/loose/Helper.ant", (string?)definition["uri"]);
        Assert.Equal(Place(Helper, "Twice").Line, (int?)definition["range"]!["start"]!["line"]);

        // The outline has every name at its place, none of them empty.
        var outline = server.Of("documentSymbol", main)!.AsArray();
        Assert.NotEmpty(outline);
        Assert.All(outline, symbol => Assert.False(string.IsNullOrWhiteSpace((string?)symbol!["name"])));

        // A file the editor has and the disk does not yet: its definitions are in the editor's document.
        string fresh = Path.Combine(folder, "Fresh.ant");
        const string text = "into namespace App\n{\n\tpublic class Fresh\n\t{\n\t\tpublic static One() : i32 { return 1; }\n\t\tpublic static Two() : i32 { return One(); }\n\t}\n}\n";
        server.Open(fresh, text, "antril");
        problems = server.Diagnostics(fresh);
        Assert.True(problems is { Count: 0 }, problems?.ToJsonString() + server.Log);
        var use = Place(text, "One();");
        var declared = server.At("definition", fresh, use.Line, use.Character + 1);
        Assert.NotNull(declared);
        Assert.Equal(LspSession.Uri(fresh), (string?)declared["uri"]);
        Assert.Equal(Place(text, "One()").Line, (int?)declared["range"]!["start"]!["line"]);
        Assert.False(File.Exists(fresh));
        Assert.Equal(0, server.Exit());
    }

    [Fact]
    public void A_project_file_with_errors_leaves_its_sources_analyzed_on_their_own()
    {
        var bench = new Bench("lsp-broken-project");
        string app = bench.Folder("app", ("project.queen", "queen 1.0;\nchunk PROJ:\n   name: App,\n   type: nonsense\n"), ("Main.ant", Main), ("Helper.ant", Helper));
        string main = Path.Combine(app, "Main.ant"), queen = Path.Combine(app, "project.queen");
        using var server = new LspSession(bench.In("app"), bench.Root);
        server.Open(main, Main, "antril");
        var problems = server.Diagnostics(main);
        Assert.True(problems is { Count: 0 }, "the sources are still a program: " + problems?.ToJsonString() + server.Log);
        var (line, character) = Place(Main, "Twice");
        Assert.Contains("Twice(i32 v) : i32", server.Hover(main, line, character + 1));
        // The project file's own problem is the project file's.
        server.Open(queen, File.ReadAllText(queen));
        var said = server.Diagnostics(queen);
        Assert.True(said is { Count: 1 } && (string?)said[0]!["code"] == "QN124", said?.ToJsonString());
        Assert.Equal(0, server.Exit());
    }

    /// <summary>A dependency that manages memory another way is a program of its own: its sources are not the project's, and its types are still known.</summary>
    [Fact]
    public void A_dependency_with_another_memory_management_is_kept_apart_and_known()
    {
        var bench = new Bench("lsp-foreign");
        const string program = "import System;\nimport Engine;\n\ninto namespace App\n{\n\tMain()\n\t{\n\t\tConsole.WriteLine(Motor.Power());\n\t}\n}\n";
        bench.Folder("engine", ("project.queen", "queen 1.0;\nchunk PROJ:\n   name: Engine,\n   type: library\nchunk BUILD:\n   gc: manual\n"),
            ("Motor.ant", "into namespace Engine\n{\n\tpublic class Motor\n\t{\n\t\tpublic static Power() : i32 { return 7; }\n\t}\n}\n"));
        string app = bench.Folder("app", ("project.queen", "queen 1.0;\nchunk PROJ:\n   name: App\nchunk BUILD:\n   borrowcheck: off\nchunk DEPS:\n   proj: ../engine\n"), ("Program.ant", program));
        string source = Path.Combine(app, "Program.ant");
        using var server = new LspSession(bench.In("app"), bench.Root);
        server.Open(source, program, "antril");
        var problems = server.Diagnostics(source);
        Assert.True(problems is { Count: 0 }, "the dependency's type is known: " + problems?.ToJsonString() + server.Log);
        var (line, character) = Place(program, "Power");
        Assert.Contains("Power() : i32", server.Hover(source, line, character + 1));
        Assert.Equal(0, server.Exit());
    }

    /// <summary>
    /// The borrow check runs over a program whose analysis finds no error (never over one with errors), with the
    /// libraries its project names, and over a file the editor has that is not on disk yet.
    /// </summary>
    [Fact]
    public void The_borrow_check_waits_for_a_program_without_errors_and_links_the_projects_libraries()
    {
        var bench = new Bench("lsp-borrow");
        const string program = "import System;\nimport Raw;\nvalue Counter { public: i32 n; }\nBoth(&mut Counter a, &mut Counter b) { a.n = Box.Peek(1); b.n = 2; }\nMain()\n{\n    Counter x = new Counter();\n    Both(&mut x, &mut x);\n    Console.WriteLine(x.n);\n}\n";
        string app = bench.Folder("app", ("project.queen", "queen 1.0;\nchunk PROJ:\n   name: App\nchunk BUILD:\n   borrowcheck: enforce\nchunk DEPS:\n   assembly: libs/Raw.lva\n"),
            ("Program.ant", program));
        bench.Folder("raw", ("raw.ant", "into namespace Raw { public class Box { public static Peek(i32 v) : i32 { return v; } } }\n"));
        bench.In("raw").Ok("lib", "-o", Path.Combine("..", "app", "libs", "Raw.lva"), "raw.ant");
        string source = Path.Combine(app, "Program.ant");
        using var server = new LspSession(bench.In("app"), bench.Root);

        // With an error of its own, the analysis's diagnostics are all there is.
        server.Open(source, program.Replace("b.n = 2;", "b.n = nothing;"), "antril");
        var first = server.Diagnostics(source);
        Assert.True(first is { Count: > 0 }, "the name that is not there is an error: " + first?.ToJsonString() + server.Log);
        Assert.DoesNotContain(first!, d => (string?)d!["source"] == "borrow checker");

        // Fixed: the analysis finds nothing, and the borrow check (linked with the project's library) finds its error.
        server.Change(source, program);
        var analysis = server.Diagnostics(source);
        Assert.True(analysis is { Count: 0 }, "the analysis finds no error: " + analysis?.ToJsonString());
        var borrows = server.Diagnostics(source);
        Assert.True(borrows is { Count: 1 }, "the borrow check publishes its error: " + borrows?.ToJsonString() + "\n" + server.Log);
        Assert.Equal("ConflictingBorrow", (string?)borrows![0]!["code"]);
        Assert.Equal("borrow checker", (string?)borrows[0]!["source"]);
        Assert.Equal(Place(program, "Both(&mut x").Line, (int?)borrows[0]!["range"]!["start"]!["line"]);
        Assert.DoesNotContain("borrow check:", server.Log);
        Assert.Equal(0, server.Exit());
    }

    /// <summary>A template saved changes what every file of its profile may say: the open ones are checked again by it.</summary>
    [Fact]
    public void A_template_saved_is_what_its_open_files_are_checked_by()
    {
        var bench = new Bench("lsp-template-saved");
        bench.Folder(".git");
        string template = Path.Combine(bench.Folder(Path.Combine(".larva", "profiles", "shop"), ("template.tqueen", "tqueen 1.0;\nprofile shop: \"A shop\"\nchunk SHOP:\n   size: INT(1..10)\n")), "template.tqueen");
        string app = bench.Folder("app", ("project.queen", "queen 1.0;\nchunk PROJ:\n   name: App\n"));
        string shop = Path.Combine(app, "shop.queen");
        const string text = "queen 1.0;\nchunk SHOP:\n   size: 20\n";
        using var server = new LspSession(bench.In("app"), bench.Root);
        server.Open(shop, text);
        var problems = server.Diagnostics(shop);
        Assert.True(problems is { Count: 1 }, "20 is not from 1 to 10: " + problems?.ToJsonString() + server.Log);

        string wider = File.ReadAllText(template).Replace("INT(1..10)", "INT(1..100)");
        server.Open(template, File.ReadAllText(template));
        File.WriteAllText(template, wider);
        server.Change(template, wider);
        server.Notify("textDocument/didSave", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = LspSession.Uri(template) } });
        JsonArray? again = null;
        for (int i = 0; i < 4 && (again = server.Diagnostics(shop)) is { Count: > 0 }; i++)
        {
        }
        Assert.True(again is { Count: 0 }, "20 is from 1 to 100: " + again?.ToJsonString() + server.Log);
        Assert.Equal(0, server.Exit());
    }

    /// <summary>A queen file's TYPE values are the program's types as the editor has them; while the program does not compile, the last ones there were.</summary>
    [Fact]
    public void A_type_value_is_of_the_program_as_the_editor_has_it()
    {
        var bench = new Bench("lsp-types-open");
        bench.Folder(".git");
        bench.Folder(Path.Combine(".larva", "profiles", "shop"), ("template.tqueen", "tqueen 1.0;\nprofile shop: \"A shop\"\nchunk SHOP:\n   handler: TYPE\n"));
        const string saved = "import System;\n\ninto namespace App\n{\n\tpublic class Zebra { }\n\tMain()\n\t{\n\t\tConsole.WriteLine(\"hello\");\n\t}\n}\n";
        string app = bench.Folder("app", ("project.queen", "queen 1.0;\nchunk PROJ:\n   name: App\n"), ("Program.ant", saved));
        string shop = Path.Combine(app, "shop.queen"), source = Path.Combine(app, "Program.ant");
        const string text = "queen 1.0;\nchunk SHOP:\n   handler: App.Okapi\n";
        using var server = new LspSession(bench.In("app"), bench.Root);

        // A type only the editor's text has (not saved yet).
        server.Open(source, saved.Replace("public class Zebra { }", "public class Zebra { }\n\tpublic class Okapi { }"), "antril");
        Assert.True(server.Diagnostics(source) is { Count: 0 }, server.Log);
        server.Open(shop, text);
        var problems = server.Diagnostics(shop);
        Assert.True(problems is { Count: 0 }, "a type of the editor's text is a good value: " + problems?.ToJsonString() + server.Log);
        var labels = server.Labels(shop, 2, 16)!;
        Assert.Equal(["App.Okapi", "App.Zebra"], labels.Take(2));

        // The program stops compiling: the types it last had are still offered.
        server.Change(source, "into namespace App\n{\n\tpublic class Zebra {\n");
        Assert.True(server.Diagnostics(source) is { Count: > 0 });
        labels = server.Labels(shop, 2, 16)!;
        Assert.Equal(["App.Okapi", "App.Zebra"], labels.Take(2));
        Assert.Equal(0, server.Exit());
    }

    /// <summary>A language pack that cannot be used (changed since it was installed) is said in the server's log: the editor still gets its answers, empty for that language.</summary>
    [Fact]
    public void A_language_pack_that_cannot_be_used_is_logged_and_the_server_goes_on()
    {
        var world = new LanguageWorld("lsp-bad-pack");
        world.Approve("0.8.0");
        world.Larva.Ok("languages", "install", "antril", "--provider", world.Registry);
        string installed = Path.Combine(world.User, "antril");
        File.WriteAllText(Path.Combine(installed, "notes.txt"), "not listed");
        string source = Path.Combine(world.Root, "Main.ant");
        File.WriteAllText(source, "Main() : i32 => 0;\n");

        using var server = new LspSession(world.Larva, world.Root);
        Assert.Equal("larva", (string?)server.Initialized!["serverInfo"]!["name"]);
        server.Open(source, "Main() : i32 => 0;\n", "antril");
        Assert.Null(server.Hover(source, 0, 1));
        Assert.Equal(0, server.Exit());
        Assert.Contains($"larva lsp: the language pack Antril ({installed}) cannot be used: notes.txt is not among its `files`", server.Log);
    }
}
