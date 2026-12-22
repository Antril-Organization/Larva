using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Larva.Cli.Tests;

/// <summary>
/// <c>larva lsp</c> as a process over its standard streams: with an installed language, the background borrow check of a
/// project that enforces it reaches the editor; and what a bad message does to the loop (logged and skipped).
/// </summary>
public sealed class LspTests
{
    [Fact]
    public void BorrowCheck_PublishesTheProjectsBorrowErrors()
    {
        var world = new LanguageWorld("lsp-borrows");
        world.Approve("0.8.0");
        world.Larva.Ok("languages", "install", "antril", "--provider", world.Registry);

        // A project that enforces the borrow checker, and a source whose only error is a borrow error: the analysis
        // finds nothing, the borrow check (compiled, linked with System.Core and System.Bindings, lowered) finds it.
        string app = Path.Combine(world.Root, "app");
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "project.queen"), "queen 1.0;\nchunk PROJ:\n   name: App\nchunk BUILD:\n   backend: llvm,\n   borrowcheck: enforce,\n   output: out/App.exe\n");
        string source = Path.Combine(app, "Program.ant");
        const string program = "import System;\nvalue Counter { public: i32 n; }\nBoth(&mut Counter a, &mut Counter b) { a.n = 1; b.n = 2; }\nMain()\n{\n    Counter x = new Counter();\n    Both(&mut x, &mut x);\n    Console.WriteLine(x.n);\n}\n";
        File.WriteAllText(source, program);

        using var server = new Server(world.Larva);
        server.Request("initialize", new JsonObject { ["processId"] = null, ["rootUri"] = Uri(app), ["capabilities"] = new JsonObject() });
        server.Notify("initialized", new JsonObject());
        server.Notify("textDocument/didOpen", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = Uri(source), ["languageId"] = "antril", ["version"] = 1, ["text"] = program },
        });
        // The analysis publishes first (no error), the borrow check a moment later.
        var analysis = server.Diagnostics(Uri(source));
        Assert.True(analysis is { Count: 0 }, "the analysis finds no error: " + analysis?.ToJsonString());
        var borrows = server.Diagnostics(Uri(source));
        Assert.True(borrows is { Count: 1 }, "the borrow check publishes its error: " + borrows?.ToJsonString() + "\n" + server.Log);
        var error = borrows![0]!;
        Assert.Equal("ConflictingBorrow", (string?)error["code"]);
        Assert.Equal("borrow checker", (string?)error["source"]);
        Assert.Equal(1, (int?)error["severity"]);
        Assert.Equal(6, (int?)error["range"]!["start"]!["line"]);
        Assert.DoesNotContain("borrow check:", server.Log);
        server.Request("shutdown", null);
        server.Notify("exit", null);
    }

    /// <summary>
    /// A burst of typing (20 changes sent at once) then a completion: the changes a newer one replaces are never analyzed,
    /// so the completion is answered at once, about the last text.
    /// </summary>
    [Fact]
    public void A_burst_of_changes_does_not_hold_up_completion()
    {
        var world = new LanguageWorld("lsp-burst");
        world.Approve("0.8.0");
        world.Larva.Ok("languages", "install", "antril", "--provider", world.Registry);
        string app = Path.Combine(world.Root, "app");
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "project.queen"), "queen 1.0;\nchunk PROJ:\n   name: App\nchunk BUILD:\n   output: out/App.exe\n");
        string source = Path.Combine(app, "Program.ant");
        // Big enough that analyzing every change in turn takes seconds.
        string body = string.Concat(Enumerable.Range(0, 400).Select(j =>
            $"Work{j}(i32 a) : i32\n{{\n    i32 s = 0;\n    loop (i32 k = 0..a) {{ s += k * {j}; }}\n    Console.WriteLine(s);\n    return s;\n}}\n"));
        string Text(int version) => $"import System;\nHelper{version}() {{ }}\nMain()\n{{\n    Hel\n}}\n" + body;
        File.WriteAllText(source, Text(0));

        using var server = new Server(world.Larva);
        server.Request("initialize", new JsonObject { ["processId"] = null, ["rootUri"] = Uri(app), ["capabilities"] = new JsonObject() });
        server.Notify("initialized", new JsonObject());
        server.Notify("textDocument/didOpen", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = Uri(source), ["languageId"] = "antril", ["version"] = 0, ["text"] = Text(0) },
        });
        Assert.NotNull(server.Diagnostics(Uri(source)));

        var clock = Stopwatch.StartNew();
        for (int version = 1; version <= 20; version++)
        {
            server.Notify("textDocument/didChange", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = Uri(source), ["version"] = version },
                ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = Text(version) }),
            });
        }
        var completion = server.Request("textDocument/completion", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = Uri(source) },
            ["position"] = new JsonObject { ["line"] = 4, ["character"] = 7 },
        });
        clock.Stop();
        var items = (completion as JsonObject)?["items"] as JsonArray ?? completion as JsonArray ?? [];
        var helpers = items.Select(i => (string?)i!["label"]).Where(l => l?.StartsWith("Helper", StringComparison.Ordinal) == true).ToList();
        Assert.True(helpers.SequenceEqual(["Helper20"]), "the completion is about the last text: " + string.Join(", ", helpers) + "\n" + server.Log);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"the completion is answered in {clock.Elapsed.TotalSeconds:F1} s");
        // The document's diagnostics are published once more (for the last text), not once per change.
        Assert.NotNull(server.Diagnostics(Uri(source)));
        server.Request("shutdown", null);
        server.Notify("exit", null);
    }

    /// <summary>
    /// References and rename over two open files of a project: every place a function is named (its declaration with the
    /// editor's `includeDeclaration`, without it when not), renamed in both files at once; a library's name is not
    /// renamed, and a new name that is not a name is refused. Then formatting, in the editor and with `larva fmt`.
    /// </summary>
    [Fact]
    public void References_and_rename_cover_the_open_files()
    {
        var world = new LanguageWorld("lsp-references");
        world.Approve("0.8.0");
        world.Larva.Ok("languages", "install", "antril", "--provider", world.Registry);
        string app = Path.Combine(world.Root, "app");
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "project.queen"), "queen 1.0;\nchunk PROJ:\n   name: App\nchunk BUILD:\n   output: out/App.exe\n");
        string tools = Path.Combine(app, "Tools.ant"), main = Path.Combine(app, "Program.ant");
        const string toolsText = "into namespace App\n{\n    Twice(i32 n) : i32 => n * 2;\n    Mix(i32 a, i32 b) : i32 => a + b;\n}\n";
        const string mainText = "import System;\n\ninto namespace App\n{\n    Main()\n    {\n        Console.WriteLine(Twice(Twice(1)));\n        Console.WriteLine(Mix(2, 3));\n    }\n}\n";
        File.WriteAllText(tools, toolsText);
        File.WriteAllText(main, mainText);

        using var server = new Server(world.Larva);
        var capabilities = server.Request("initialize", new JsonObject { ["processId"] = null, ["rootUri"] = Uri(app), ["capabilities"] = new JsonObject() })?["capabilities"];
        Assert.True(capabilities?["referencesProvider"]?.GetValue<bool>() == true && capabilities["renameProvider"]?["prepareProvider"]?.GetValue<bool>() == true
            && capabilities["documentHighlightProvider"]?.GetValue<bool>() == true && capabilities["foldingRangeProvider"]?.GetValue<bool>() == true
            && capabilities["inlayHintProvider"]?.GetValue<bool>() == true && capabilities["codeActionProvider"] is JsonObject && capabilities["semanticTokensProvider"]?["full"]?["delta"]?.GetValue<bool>() == true, capabilities?.ToJsonString());
        server.Notify("initialized", new JsonObject());
        foreach (var (file, text) in new[] { (tools, toolsText), (main, mainText) })
        {
            server.Notify("textDocument/didOpen", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = Uri(file), ["languageId"] = "antril", ["version"] = 0, ["text"] = text },
            });
            Assert.NotNull(server.Diagnostics(Uri(file)));
        }
        JsonObject At(int line, int character, JsonObject? more = null)
        {
            var request = new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = Uri(main) },
                ["position"] = new JsonObject { ["line"] = line, ["character"] = character },
            };
            foreach (var (key, value) in more ?? [])
                request[key] = value?.DeepClone();
            return request;
        }
        string Where(JsonNode? locations) => string.Join(" ", (locations as JsonArray ?? []).Select(l =>
            $"{System.Uri.UnescapeDataString(l!["uri"]!.GetValue<string>()).Split('/', '\\')[^1]}:{l["range"]!["start"]!["line"]}:{l["range"]!["start"]!["character"]}-{l["range"]!["end"]!["character"]}"));

        var all = server.Request("textDocument/references", At(6, 26, new JsonObject { ["context"] = new JsonObject { ["includeDeclaration"] = true } }));
        Assert.True(Where(all) == "Program.ant:6:26-31 Program.ant:6:32-37 Tools.ant:2:4-9", Where(all) + "\n" + server.Log);
        var uses = server.Request("textDocument/references", At(6, 26, new JsonObject { ["context"] = new JsonObject { ["includeDeclaration"] = false } }));
        Assert.Equal("Program.ant:6:26-31 Program.ant:6:32-37", Where(uses));

        var prepared = server.Request("textDocument/prepareRename", At(6, 28));
        Assert.True(prepared?["placeholder"]?.GetValue<string>() == "Twice" && prepared["range"]!["start"]!["character"]!.GetValue<int>() == 26, prepared?.ToJsonString());
        var renamed = server.Request("textDocument/rename", At(6, 28, new JsonObject { ["newName"] = "Double" }))?["changes"] as JsonObject;
        Assert.True(renamed is not null && renamed.Count == 2 && (renamed[Uri(main)] as JsonArray)!.Count == 2 && (renamed[Uri(tools)] as JsonArray)!.Count == 1
            && renamed.SelectMany(c => (c.Value as JsonArray)!).All(e => e!["newText"]!.GetValue<string>() == "Double"), renamed?.ToJsonString());

        // A library's member is not renamed, and a new name must be a name: both are refused (with no result).
        Assert.Null(server.Request("textDocument/prepareRename", At(6, 18)));
        Assert.Null(server.Request("textDocument/rename", At(6, 28, new JsonObject { ["newName"] = "2x" })));

        // Highlights: the name's places in this document only.
        var highlights = server.Request("textDocument/documentHighlight", At(6, 28)) as JsonArray;
        Assert.True(highlights is { Count: 2 } && highlights.All(h => h!["range"]!["start"]!["line"]!.GetValue<int>() == 6), highlights?.ToJsonString());
        // Folding: each block, to the line before its `}`.
        var folds = server.Request("textDocument/foldingRange", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = Uri(main) } }) as JsonArray;
        Assert.Equal("5-7 3-8", string.Join(" ", (folds ?? []).Select(f => $"{f!["startLine"]}-{f["endLine"]}")));
        // Inlay hints: the parameters' names before literal arguments (not for a function of one parameter), in the range asked.
        JsonObject Lines(int from, int to) => new()
        {
            ["textDocument"] = new JsonObject { ["uri"] = Uri(main) },
            ["range"] = new JsonObject { ["start"] = new JsonObject { ["line"] = from, ["character"] = 0 }, ["end"] = new JsonObject { ["line"] = to, ["character"] = 0 } },
        };
        var hints = server.Request("textDocument/inlayHint", Lines(0, 10)) as JsonArray;
        Assert.Equal("7:30a: 7:33b:", string.Join(" ", (hints ?? []).Select(h => $"{h!["position"]!["line"]}:{h["position"]!["character"]}{h["label"]}")));
        Assert.Empty((server.Request("textDocument/inlayHint", Lines(0, 6)) as JsonArray)!);
        // Semantic tokens with a result id, then as a delta: nothing when nothing changed, an edit when the text did.
        var full = server.Request("textDocument/semanticTokens/full", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = Uri(main) } });
        string? resultId = full?["resultId"]?.GetValue<string>();
        JsonObject Delta(string? previous) => new() { ["textDocument"] = new JsonObject { ["uri"] = Uri(main) }, ["previousResultId"] = previous };
        var same = server.Request("textDocument/semanticTokens/full/delta", Delta(resultId));
        Assert.True(resultId is not null && same?["edits"] is JsonArray { Count: 0 } && same["resultId"]?.GetValue<string>() != resultId, same?.ToJsonString());
        server.Notify("textDocument/didChange", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = Uri(main), ["version"] = 1 },
            ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = mainText.Replace("Mix(2, 3)", "Mix(2, Twice(3))") }),
        });
        Assert.NotNull(server.Diagnostics(Uri(main)));
        var changed = server.Request("textDocument/semanticTokens/full/delta", Delta(same!["resultId"]!.GetValue<string>()));
        Assert.True(changed?["edits"] is JsonArray { Count: 1 } edits1 && edits1[0]!["data"] is JsonArray { Count: > 0 }, changed?.ToJsonString());
        var unknown = server.Request("textDocument/semanticTokens/full/delta", Delta("old"));
        Assert.True(unknown?["data"] is JsonArray { Count: > 0 }, "an unknown result id gets all the tokens: " + unknown?.ToJsonString());

        // Quick fixes: a diagnostic carries its fix, and the code action the editor asks for with it is that edit.
        server.Notify("textDocument/didChange", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = Uri(main), ["version"] = 2 },
            ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = mainText.Replace("Console.WriteLine(Mix(2, 3));", "Consle.WriteLine(Mix(2, 3));") }),
        });
        var withFix = server.Diagnostics(Uri(main));
        var misspelled = withFix?.FirstOrDefault(d => d?["data"]?["fixes"] is JsonArray);
        Assert.True(misspelled is not null, withFix?.ToJsonString());
        var actions = server.Request("textDocument/codeAction", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = Uri(main) },
            ["range"] = misspelled!["range"]!.DeepClone(),
            ["context"] = new JsonObject { ["diagnostics"] = new JsonArray(misspelled.DeepClone()) },
        }) as JsonArray;
        var change = actions?[0]?["edit"]?["changes"]?[Uri(main)]?[0];
        Assert.True(actions is { Count: 1 } && actions[0]!["title"]!.GetValue<string>() == "Change to `Console`" && actions[0]!["kind"]!.GetValue<string>() == "quickfix"
            && change?["newText"]?.GetValue<string>() == "Console" && change["range"]!["start"]!["line"]!.GetValue<int>() == 7, actions?.ToJsonString());

        // Formatting: the document in Antril's one style (tabs), as one edit of the whole text.
        var edits = server.Request("textDocument/formatting", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = Uri(tools) }, ["options"] = new JsonObject { ["tabSize"] = 4, ["insertSpaces"] = true } }) as JsonArray;
        Assert.True(edits is { Count: 1 } && edits[0]!["newText"]!.GetValue<string>() == toolsText.Replace("    ", "\t") && edits[0]!["range"]!["end"]!["line"]!.GetValue<int>() == 5, edits?.ToJsonString());
        server.Request("shutdown", null);
        server.Notify("exit", null);

        // larva fmt: --check names what is not formatted (exit 1); without it the files are written, then nothing is left.
        var (code, said) = world.Larva.Run("fmt", "--check", app);
        Assert.True(code == 1 && said.Contains("Tools.ant") && said.Contains("Program.ant") && File.ReadAllText(tools) == toolsText, said);
        Assert.Contains("2 files written", world.Larva.Ok("fmt", app));
        Assert.Equal(toolsText.Replace("    ", "\t"), File.ReadAllText(tools));
        (code, said) = world.Larva.Run("fmt", "--check", app);
        Assert.True(code == 0 && said.Contains("2 files formatted"), said);
    }

    /// <summary>
    /// A Weave page in the editor: what is wrong in its code is said where it is in the page; in braces it is completed,
    /// hovered and followed as its language's code (with the class it joins and the components beside it); its markup
    /// has none of that; and the class's own file is not told what is wrong in the page.
    /// </summary>
    [Fact]
    public void Weave_pages_are_checked_and_completed_in_their_code()
    {
        var world = new LanguageWorld("lsp-weave");
        if (!WebComponentsTests.PackWritesViews())
            return;
        world.Approve("0.8.0");
        world.Larva.Ok("languages", "install", "antril", "--provider", world.Registry);
        string app = Path.Combine(world.Root, "app");
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "project.queen"), "queen 1.0;\nchunk PROJ:\n   name: Shop\nchunk BUILD:\n   output: out/Shop.exe\n   borrowcheck: off\n");
        string code = Path.Combine(app, "Shop.ant");
        File.WriteAllText(code, """
            import System;
            import System.Web.Components;

            into namespace Store
            {
            	public class Shop
            	{
            		public:
            			i32 Count = 0;
            			/// What the cart costs.
            			Total() : i32 { return Count * 10; }
            	}

            	Main() { App.Mount(new Shop(), "#app"); }
            }
            """);
        File.WriteAllText(Path.Combine(app, "Badge.weave"), "@namespace Store\n@code { public: i32 Value = 0; }\n<b>{Value}</b>\n");
        string page = Path.Combine(app, "Shop.weave");
        string text = "@namespace Store\n<h1>Shop</h1>\n<p>{Tot}</p>\n<Badge Value={Count} />\n<p>{Missing}</p>\n";
        File.WriteAllText(page, text);

        using var server = new Server(world.Larva);
        server.Request("initialize", new JsonObject { ["processId"] = null, ["rootUri"] = Uri(app), ["capabilities"] = new JsonObject() });
        server.Notify("initialized", new JsonObject());
        server.Notify("textDocument/didOpen", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = Uri(page), ["languageId"] = "weave", ["version"] = 0, ["text"] = text },
        });
        var diagnostics = server.Diagnostics(Uri(page)) ?? [];
        string said = string.Join("\n", diagnostics.Select(d => $"{d!["range"]!["start"]!["line"]}:{d["range"]!["start"]!["character"]} {d["code"]} {d["message"]}"));
        Assert.Contains("4:4 AN", said);   // {Missing}, line 5 of the page
        Assert.Contains("2:4 AN", said);   // {Tot} is not a name either, until it is completed
        Assert.Equal(2, diagnostics.Count);

        JsonNode? At(string method, int line, int character) => server.Request(method, new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = Uri(page) },
            ["position"] = new JsonObject { ["line"] = line, ["character"] = character },
        });
        var items = (At("textDocument/completion", 2, 7) as JsonObject)?["items"] as JsonArray ?? [];
        var total = items.FirstOrDefault(i => (string?)i!["label"] == "Total");
        Assert.True(total is not null, "Total is offered: " + string.Join(", ", items.Select(i => (string?)i!["label"]).Take(40)) + "\n" + server.Log);
        // What it replaces is the word typed, in the page.
        Assert.Equal(2, (int)total!["textEdit"]!["range"]!["start"]!["line"]!);
        Assert.Equal(4, (int)total["textEdit"]!["range"]!["start"]!["character"]!);
        Assert.Equal(7, (int)total["textEdit"]!["range"]!["end"]!["character"]!);
        // A component's property is its class's member, from the other page.
        Assert.Contains("Count", ((At("textDocument/completion", 3, 17) as JsonObject)?["items"] as JsonArray ?? []).Select(i => (string?)i!["label"]));
        // The markup is not code.
        Assert.Empty(((At("textDocument/completion", 1, 5) as JsonObject)?["items"] as JsonArray ?? []));

        server.Notify("textDocument/didChange", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = Uri(page), ["version"] = 1 },
            ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = text.Replace("{Tot}", "{Total()}") }),
        });
        Assert.Contains("What the cart costs", At("textDocument/hover", 2, 6)?["contents"]?["value"]?.GetValue<string>() ?? "");
        var definition = At("textDocument/definition", 2, 6);
        var target = definition as JsonObject ?? (definition as JsonArray)?.FirstOrDefault() as JsonObject;
        Assert.EndsWith("Shop.ant", target?["uri"]?.GetValue<string>() ?? "");
        Assert.Equal(10, (int)target!["range"]!["start"]!["line"]!);

        // The directives after an @ at the start of a line: Weave's and the language's (its pack says which).
        server.Notify("textDocument/didChange", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = Uri(page), ["version"] = 2 },
            ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = "@namespace Store\n@i\n<p>{Total()}</p>\n" }),
        });
        var directives = ((At("textDocument/completion", 1, 2) as JsonObject)?["items"] as JsonArray ?? []).Select(i => (string?)i!["label"]).ToList();
        Assert.True(directives.Contains("@import") && directives.Contains("@implements") && directives.Contains("@inherits") && directives.Contains("@if"),
            "directives offered: " + string.Join(", ", directives));
        Assert.DoesNotContain("@namespace", directives);
        Assert.Contains("namespace of the component", At("textDocument/hover", 0, 3)?["contents"]?["value"]?.GetValue<string>() ?? "");

        // HTML that is not HTML's: a warning, on the word.
        server.Notify("textDocument/didChange", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = Uri(page), ["version"] = 3 },
            ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = "@namespace Store\n<p>{Total()}</p>\n<buton>x</buton>\n" }),
        });
        JsonArray? checkedPage;
        do
            checkedPage = server.Diagnostics(Uri(page)); // those of the texts before may still be there to read
        while (checkedPage is not null && !checkedPage.Any(d => (string?)d!["code"] == "WV0101"));
        var warning = Assert.Single(checkedPage ?? [])!;
        Assert.Equal(("WV0101", 2), ((string?)warning["code"], (int)warning["severity"]!));
        Assert.Equal((2, 1, 6), ((int)warning["range"]!["start"]!["line"]!, (int)warning["range"]!["start"]!["character"]!, (int)warning["range"]!["end"]!["character"]!));

        // The class's file: what is wrong in the page is not said here.
        server.Notify("textDocument/didOpen", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = Uri(code), ["languageId"] = "antril", ["version"] = 0, ["text"] = File.ReadAllText(code) },
        });
        Assert.Empty(server.Diagnostics(Uri(code)) ?? []);
        server.Request("shutdown", null);
        server.Notify("exit", null);
    }

    /// <summary>
    /// Queen files in the editor, by their profile: a project file named otherwise is QN140; `project.queen` is checked
    /// and completed from the `project` profile; a profile's `.tqueen` reports its own problems (TQ…).
    /// </summary>
    [Fact]
    public void Queen_files_are_checked_and_completed_from_their_profile()
    {
        var world = new LanguageWorld("lsp-queen");
        string app = Path.Combine(world.Root, "app");
        Directory.CreateDirectory(app);
        using var server = new Server(world.Larva);
        server.Request("initialize", new JsonObject { ["processId"] = null, ["rootUri"] = Uri(app), ["capabilities"] = new JsonObject() });
        server.Notify("initialized", new JsonObject());
        void Open(string path, string text) => server.Notify("textDocument/didOpen", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = Uri(path), ["languageId"] = "queen", ["version"] = 1, ["text"] = text },
        });
        string Codes(JsonArray? diagnostics) => string.Join(" ", diagnostics?.Select(d => (string?)d!["code"]) ?? []);

        string old = Path.Combine(app, "App.queen");
        Open(old, "queen 1.0;\nchunk PROJ:\n   name: App\n");
        Assert.True(Codes(server.Diagnostics(Uri(old))).Contains("QN140"), "a project file named otherwise: QN140\n" + server.Log);

        string project = Path.Combine(app, "project.queen");
        const string text = "queen 1.0;\nchunk PROJ:\n   name: App\nchunk BUILD:\n   gc: magic,\n   optimization: 9\n";
        Open(project, text);
        var problems = server.Diagnostics(Uri(project));
        Assert.True(problems?.Count(d => (string?)d!["code"] == "QN124") == 2, "project.queen is checked by its profile: " + problems?.ToJsonString());
        var completion = server.Request("textDocument/completion", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = Uri(project) },
            ["position"] = new JsonObject { ["line"] = 4, ["character"] = 7 },
        });
        var labels = (completion?["items"] as JsonArray ?? []).Select(i => (string?)i!["label"]).ToList();
        Assert.True(labels.Contains("refcount") && labels.Contains("custom"), "the values of `gc` from the profile: " + string.Join(", ", labels));

        // Paths are completed with the files and folders there are, a segment at a time, in lists too.
        Directory.CreateDirectory(Path.Combine(app, "assets", "images"));
        File.WriteAllText(Path.Combine(app, "assets", "logo.png"), "");
        File.WriteAllText(Path.Combine(app, "Main.ant"), "");
        Directory.CreateDirectory(Path.Combine(app, "bin"));
        List<string> At(string path, int line, int character) =>
            ((server.Request("textDocument/completion", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = Uri(path) },
                ["position"] = new JsonObject { ["line"] = line, ["character"] = character },
            })?["items"] as JsonArray) ?? []).Select(i => (string?)i!["label"] ?? "").ToList();
        const string paths = "queen 1.0;\nchunk PROJ:\n   name: App\nchunk BUILD:\n   output: \nchunk FILES:\n   copy: [project.queen, assets/\n";
        server.Notify("textDocument/didChange", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = Uri(project), ["version"] = 2 },
            ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = paths }),
        });
        var top = At(project, 4, 11);
        Assert.True(top.Contains("assets/") && top.Contains("Main.ant") && !top.Contains("bin/"), "a path: the files and folders there are: " + string.Join(", ", top));
        var inside = At(project, 6, 32);
        Assert.True(inside.SequenceEqual(["images/", "logo.png"]), "in a list, inside a folder: " + string.Join(", ", inside));

        // A template: CHUNK. completes its keys in a rule, and a comparison the values of the key.
        string rules = Path.Combine(world.Root, "profiles", "kiosk", "template.tqueen");
        Directory.CreateDirectory(Path.GetDirectoryName(rules)!);
        Open(rules, "tqueen 1.0;\nprofile kiosk: \"A kiosk\"\nchunk SETTINGS:\n   mode: [day, night] = day\n   lights: BOOL\nrules:\n   error when SETTINGS.\n   error when SETTINGS.mode == \n");
        var keys = At(rules, 6, 23);
        Assert.True(keys.Contains("mode") && keys.Contains("lights"), "SETTINGS. in a rule: its keys: " + string.Join(", ", keys));
        var values = At(rules, 7, 31);
        Assert.True(values.SequenceEqual(["day", "night"]), "SETTINGS.mode ==: its values: " + string.Join(", ", values));
        var chunks = At(rules, 6, 14);
        Assert.Contains("SETTINGS.", chunks);

        // Hovers: what a keyword does (by where it is: `many` of a chunk, `only when`), a type, `CHUNK.key` in a rule.
        string Hover(string path, int line, int character) =>
            (string?)server.Request("textDocument/hover", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = Uri(path) },
                ["position"] = new JsonObject { ["line"] = line, ["character"] = character },
            })?["contents"]?["value"] ?? "";
        server.Notify("textDocument/didChange", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = Uri(rules), ["version"] = 2 },
            ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = "tqueen 1.0;\nprofile kiosk: \"A kiosk\"\nchunk SETTINGS many:\n   mode: [day, night] = day  only when lights == true\n   lights: BOOL\nrules:\n   error when SETTINGS.mode == night: \"no\"\n" }),
        });
        Assert.Contains("(of a chunk)", Hover(rules, 2, 17));
        Assert.Contains("only when CONDITION", Hover(rules, 3, 31));
        Assert.Contains("**BOOL**", Hover(rules, 4, 13));
        Assert.Contains("**SETTINGS mode**", Hover(rules, 6, 24));
        Assert.Contains("A rule", Hover(rules, 6, 5));
        Assert.Contains("**chunk NAME:**", Hover(project, 1, 2));
        Assert.Contains("**queen 1.0;**", Hover(project, 0, 2));

        string template = Path.Combine(world.Root, "profiles", "shop", "template.tqueen");
        Directory.CreateDirectory(Path.GetDirectoryName(template)!);
        Open(template, "tqueen 1.0;\nprofile shop: \"A shop\"\nchunk SHOP:\n   size: COLOR\n");
        Assert.True(Codes(server.Diagnostics(Uri(template))).Contains("TQ024"), "a template's own problems: TQ024 (an unknown type)\n" + server.Log);

        // The profiles a place sees (larva/profiles) and a profile's template (larva/profile): a repository's own, and
        // larva's built-in one with its text.
        Directory.CreateDirectory(Path.Combine(world.Root, ".git"));
        string own = Path.Combine(world.Root, ".larva", "profiles", "shop", "template.tqueen");
        Directory.CreateDirectory(Path.GetDirectoryName(own)!);
        File.WriteAllText(own, "tqueen 1.0;\nprofile shop: \"A shop\"\nchunk SHOP:\n   size: INT\n");
        var seen = server.Request("larva/profiles", new JsonObject { ["uri"] = Uri(project) }) as JsonArray ?? [];
        Assert.True(seen.Any(p => (string?)p!["name"] == "project" && (string?)p["kind"] == "builtin" && p["file"] is null)
            && seen.Any(p => (string?)p!["name"] == "shop" && (string?)p["kind"] == "repository"), "larva/profiles: " + seen.ToJsonString());
        var builtIn = server.Request("larva/profile", new JsonObject { ["uri"] = Uri(project) });
        Assert.True((string?)builtIn?["name"] == "project" && builtIn?["file"] is null && ((string?)builtIn?["text"])?.Contains("chunk PROJ") == true,
            "larva/profile of project.queen: the built-in template's text");
        var shop = server.Request("larva/profile", new JsonObject { ["uri"] = Uri(project), ["name"] = "shop" });
        Assert.True((string?)shop?["file"] == Path.GetFullPath(own), "larva/profile by name: the repository's file: " + shop?.ToJsonString());
        Assert.Null(server.Request("larva/profile", new JsonObject { ["uri"] = Uri(old) }));
        server.Request("shutdown", null);
        server.Notify("exit", null);
    }

    private static string Uri(string path) => "file:///" + path.Replace('\\', '/').Replace(":", "%3A");

    /// <summary>The language server of this working copy, in the world of a <see cref="LarvaProcess"/>, driven over its standard streams.</summary>
    private sealed class Server : IDisposable
    {
        private readonly Process process;
        private readonly Stream input, output;
        private readonly StringBuilder log = new();
        private readonly System.Collections.Concurrent.BlockingCollection<JsonObject> inbox = [];
        private readonly List<JsonObject> pending = [];
        private int nextId = 1;

        public Server(LarvaProcess larva)
        {
            Assert.True(File.Exists(LarvaProcess.Dll), $"the larva command line is built: {LarvaProcess.Dll}");
            var start = new ProcessStartInfo("dotnet")
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = larva.WorkingDirectory,
            };
            start.ArgumentList.Add(LarvaProcess.Dll);
            start.ArgumentList.Add("lsp");
            start.Environment["LARVA_CONFIG"] = larva.Config;
            start.Environment["LARVA_USER_LANGUAGES"] = larva.UserLanguages;
            start.Environment.Remove("LARVA_LANGUAGES");
            process = Process.Start(start)!;
            process.ErrorDataReceived += (_, e) =>
            {
                lock (log)
                    log.AppendLine(e.Data);
            };
            process.BeginErrorReadLine();
            input = process.StandardInput.BaseStream;
            output = process.StandardOutput.BaseStream;
            new Thread(() =>
            {
                try
                {
                    while (Read() is { } message)
                        inbox.Add(message);
                }
                catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
                {
                }
                inbox.CompleteAdding();
            }) { IsBackground = true }.Start();
        }

        /// <summary>What the server wrote to its standard error.</summary>
        public string Log
        {
            get
            {
                lock (log)
                    return log.ToString();
            }
        }

        public JsonNode? Request(string method, JsonNode? parameters)
        {
            int id = nextId++;
            Send(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters?.DeepClone() });
            while (Receive() is { } message)
            {
                if (message["id"] is { } got && got.GetValue<int>() == id && message["method"] is null)
                    return message["result"];
                pending.Add(message);
            }
            return null;
        }

        public void Notify(string method, JsonNode? parameters) =>
            Send(new JsonObject { ["method"] = method, ["params"] = parameters?.DeepClone() });

        /// <summary>The next diagnostics published for <paramref name="uri"/> (waiting for them; null when none come).</summary>
        public JsonArray? Diagnostics(string uri)
        {
            for (int i = 0; i < pending.Count; i++)
            {
                if (IsDiagnostics(pending[i], uri))
                {
                    var found = pending[i]["params"]!["diagnostics"] as JsonArray;
                    pending.RemoveAt(i);
                    return found;
                }
            }
            while (Receive() is { } message)
            {
                if (IsDiagnostics(message, uri))
                    return message["params"]!["diagnostics"] as JsonArray;
                pending.Add(message);
            }
            return null;
        }

        private static bool IsDiagnostics(JsonObject message, string uri) =>
            message["method"]?.GetValue<string>() == "textDocument/publishDiagnostics"
            && string.Equals(message["params"]?["uri"]?.GetValue<string>(), uri, StringComparison.OrdinalIgnoreCase);

        private JsonObject? Receive()
        {
            try
            {
                return inbox.TryTake(out var message, TimeSpan.FromSeconds(60)) ? message : null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        private void Send(JsonObject message)
        {
            message["jsonrpc"] = "2.0";
            byte[] body = Encoding.UTF8.GetBytes(message.ToJsonString());
            byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
            try
            {
                input.Write(header);
                input.Write(body);
                input.Flush();
            }
            catch (IOException)
            {
                // The server has ended: what was asked gets no answer, and its check fails.
            }
        }

        private JsonObject? Read()
        {
            var header = new StringBuilder();
            int length = -1;
            while (true)
            {
                int b = output.ReadByte();
                if (b < 0)
                    return null;
                header.Append((char)b);
                if (header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
                {
                    foreach (string line in header.ToString().Split("\r\n"))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                            length = int.Parse(line["Content-Length:".Length..].Trim());
                    }
                    break;
                }
            }
            if (length < 0)
                return null;
            var body = new byte[length];
            for (int read = 0; read < length;)
            {
                int n = output.Read(body, read, length - read);
                if (n <= 0)
                    return null;
                read += n;
            }
            return JsonNode.Parse(body) as JsonObject;
        }

        public void Dispose()
        {
            try
            {
                input.Close();
            }
            catch (IOException)
            {
            }
            if (!process.WaitForExit(10_000))
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(10_000);
            }
            process.Dispose();
        }
    }

    // ── The message loop over bad input ──

    /// <summary>Runs <c>larva lsp</c> over <paramref name="input"/> (raw bytes: headers and bodies); the messages it sent, its exit code and standard error.</summary>
    private static (List<JsonObject> Messages, int Code, string Errors) Serve(byte[] input)
    {
        string root = TestEnvironment.TempFolder("lsp");
        Assert.True(File.Exists(LarvaProcess.Dll), $"the larva command line is built: {LarvaProcess.Dll}");
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = root,
        };
        start.ArgumentList.Add(LarvaProcess.Dll);
        start.ArgumentList.Add("lsp");
        start.Environment["LARVA_CONFIG"] = Path.Combine(root, "defaults.json");
        start.Environment["LARVA_USER_LANGUAGES"] = Path.Combine(root, "user-languages");
        start.Environment.Remove("LARVA_LANGUAGES");
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = new MemoryStream();
        var copying = process.StandardOutput.BaseStream.CopyToAsync(output);
        process.StandardInput.BaseStream.Write(input);
        process.StandardInput.Close();
        Assert.True(process.WaitForExit(60_000), "larva lsp ends with its input");
        copying.Wait();
        return (Parse(output.ToArray()), process.ExitCode, errors.Result);
    }

    private static byte[] Message(string body) => Encoding.UTF8.GetBytes($"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}");

    private static List<JsonObject> Parse(byte[] bytes)
    {
        var messages = new List<JsonObject>();
        int at = 0;
        while (at < bytes.Length)
        {
            int headerEnd = Encoding.ASCII.GetString(bytes, at, bytes.Length - at).IndexOf("\r\n\r\n", StringComparison.Ordinal);
            Assert.True(headerEnd >= 0, "every message has a header");
            string header = Encoding.ASCII.GetString(bytes, at, headerEnd);
            int length = int.Parse(header["Content-Length:".Length..].Trim());
            at += headerEnd + 4;
            messages.Add(JsonNode.Parse(bytes.AsSpan(at, length).ToArray())!.AsObject());
            at += length;
        }
        return messages;
    }

    [Fact]
    public void Bad_messages_are_logged_and_skipped_and_the_loop_goes_on()
    {
        var input = new MemoryStream();
        // A header that is not a number, then a body that is not JSON, then a JSON array, then a request without a
        // method, then an unknown method, then the normal end.
        input.Write(Encoding.ASCII.GetBytes("Content-Length: lots\r\n\r\n"));
        input.Write(Message("{ this is not json"));
        input.Write(Message("[1, 2, 3]"));
        input.Write(Message("""{"jsonrpc":"2.0","id":7}"""));
        input.Write(Message("""{"jsonrpc":"2.0","id":8,"method":"larva/nothing","params":{}}"""));
        input.Write(Message("""{"jsonrpc":"2.0","method":"larva/nothingNotified","params":{}}"""));
        input.Write(Message("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"capabilities":{}}}"""));
        input.Write(Message("""{"jsonrpc":"2.0","method":"initialized","params":{}}"""));
        input.Write(Message("""{"jsonrpc":"2.0","id":2,"method":"shutdown"}"""));
        input.Write(Message("""{"jsonrpc":"2.0","method":"exit"}"""));

        var (messages, code, errors) = Serve(input.ToArray());
        Assert.Equal(0, code);
        // Each bad message is logged to the editor and on standard error.
        var logs = messages.Where(m => (string?)m["method"] == "window/logMessage").Select(m => (string)m["params"]!["message"]!).ToList();
        Assert.Contains(logs, l => l.Contains("bad header"));
        Assert.Contains(logs, l => l.Contains("not JSON"));
        Assert.Contains(logs, l => l.Contains("not a JSON object"));
        Assert.Contains("larva lsp: bad header", errors);
        // A request without a method, an unknown method: error responses, not a crash.
        Assert.Equal(-32600, (int)messages.Single(m => (int?)m["id"] == 7)["error"]!["code"]!);
        Assert.Equal(-32601, (int)messages.Single(m => (int?)m["id"] == 8)["error"]!["code"]!);
        // The loop went on: initialize and shutdown were answered.
        Assert.NotNull(messages.Single(m => (int?)m["id"] == 1)["result"]!["capabilities"]);
        Assert.Contains(messages, m => (int?)m["id"] == 2);
    }
}
