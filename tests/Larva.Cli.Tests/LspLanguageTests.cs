using System.Text;
using System.Text.Json.Nodes;

namespace Larva.Cli.Tests;

/// <summary>
/// <c>larva lsp</c> over a program of an installed language: what the editor asks about a source (hover, completion,
/// definition, signatures, the outline, tokens, the workspace's symbols) answered by its language through larva, what
/// changes on disk and in the project file do, and what the loop does with messages it cannot answer.
/// </summary>
public sealed class LspLanguageTests
{
    private const string Program = """
        import System;

        into namespace App
        {
        	/// A zebra.
        	public class Zebra
        	{
        		public i32 Stripes;
        		public Run(i32 speed) : i32 { return speed + Stripes; }
        	}

        	Main()
        	{
        		Zebra z = new Zebra();
        		Console.WriteLine(z.Run(3));
        		z.
        	}
        }

        """;

    private const string Queen = "queen 1.0;\nchunk PROJ:\n   name: App\nchunk BUILD:\n   borrowcheck: off\n";

    /// <summary>A project with one source (<see cref="Program"/>, which has an unfinished line) in a bench; the source's path.</summary>
    private static (Bench Bench, string Source) App(string queen = Queen, string program = Program)
    {
        var bench = new Bench("lsp-app");
        string app = bench.Folder("app", ("project.queen", queen), ("Program.ant", program.ReplaceLineEndings("\n")));
        return (bench, Path.Combine(app, "Program.ant"));
    }

    [Fact]
    public void A_source_s_features_are_answered_by_its_language()
    {
        var (bench, source) = App();
        using var server = new LspSession(bench.In("app"), bench.Root);
        Assert.Equal("larva", (string?)server.Initialized!["serverInfo"]!["name"]);
        Assert.NotEmpty(server.Initialized["capabilities"]!["semanticTokensProvider"]!["legend"]!["tokenTypes"]!.AsArray());
        server.Open(source, Program.ReplaceLineEndings("\n"), "antril");
        var problems = server.Diagnostics(source);
        Assert.True(problems is { Count: > 0 }, "the unfinished line is an error: " + server.Log);

        Assert.Contains("Run(i32 speed) : i32", server.Hover(source, 14, 23));
        var members = server.Labels(source, 15, 4)!;
        Assert.Contains("Stripes", members);
        Assert.Contains("Run", members);

        // A definition in the program's own source: the file, at the name.
        var definition = server.At("definition", source, 14, 23)!;
        Assert.EndsWith("/app/Program.ant", (string?)definition["uri"]);
        Assert.StartsWith("file:///", (string?)definition["uri"]);
        Assert.Equal(8, (int?)definition["range"]!["start"]!["line"]);
        Assert.Equal(9, (int?)definition["range"]!["start"]!["character"]);

        var signatures = server.At("signatureHelp", source, 14, 26)!;
        Assert.Equal("Run(i32 speed) : i32", (string?)signatures["signatures"]![0]!["label"]);
        Assert.Equal(0, (int?)signatures["activeParameter"]);

        // The outline: the namespace, its class, the class's members.
        var outline = server.Of("documentSymbol", source)!.AsArray();
        var space = outline.Single(s => (string?)s!["name"] == "App")!;
        var zebra = space["children"]!.AsArray().Single(s => (string?)s!["name"] == "Zebra")!;
        Assert.Equal(["Stripes", "Run"], zebra["children"]!.AsArray().Select(s => (string?)s!["name"]));
        Assert.Contains(space["children"]!.AsArray(), s => (string?)s!["name"] == "Main");

        // Tokens: five numbers each, the first one on the first line (`import`).
        var tokens = server.Of("semanticTokens/full", source)!["data"]!.AsArray();
        Assert.True(tokens.Count >= 50 && tokens.Count % 5 == 0, $"{tokens.Count} numbers");
        Assert.Equal(0, (int?)tokens[0]);

        // The workspace's symbols by name (none for an empty query).
        var found = server.Request("workspace/symbol", new JsonObject { ["query"] = "Zebra" })!.AsArray();
        var hit = Assert.Single(found)!;
        Assert.Equal("Zebra", (string?)hit["name"]);
        Assert.Equal("App", (string?)hit["containerName"]);
        Assert.EndsWith("/app/Program.ant", (string?)hit["location"]!["uri"]);
        Assert.Equal(5, (int?)hit["location"]!["range"]!["start"]!["line"]);
        Assert.Empty(server.Request("workspace/symbol", new JsonObject { ["query"] = "" })!.AsArray());
        Assert.Empty(server.Request("workspace/symbol", null)!.AsArray());

        // A source that is not open has no answers (and no tokens), without an error.
        string other = Path.Combine(Path.GetDirectoryName(source)!, "Other.ant");
        Assert.Null(server.Hover(other, 0, 0));
        Assert.Null(server.Labels(other, 0, 0));
        Assert.Null(server.At("definition", other, 0, 0));
        Assert.Empty(server.Of("documentSymbol", other)!.AsArray());
        Assert.Empty(server.Of("semanticTokens/full", other)!["data"]!.AsArray());
        Assert.Equal(0, server.Exit());
    }

    [Fact]
    public void A_change_at_once_before_a_workspace_request_is_analyzed_first()
    {
        var (bench, source) = App();
        using var server = new LspSession(bench.In("app"), bench.Root);
        // Opened and asked at once: the document is analyzed for the request, not after its wait.
        server.Open(source, Program.ReplaceLineEndings("\n").Replace("Zebra", "Okapi"), "antril");
        var found = server.Request("workspace/symbol", new JsonObject { ["query"] = "Okapi" })!.AsArray();
        Assert.Equal("Okapi", (string?)Assert.Single(found)!["name"]);
        Assert.Equal(0, server.Exit());
    }

    [Fact]
    public void Changes_on_disk_and_closing_publish_the_document_s_problems_again()
    {
        var (bench, source) = App();
        string queen = Path.Combine(Path.GetDirectoryName(source)!, "project.queen");
        using var server = new LspSession(bench.In("app"), bench.Root);
        server.Open(source, Program.ReplaceLineEndings("\n"), "antril");
        int errors = server.Diagnostics(source)!.Count;
        Assert.True(errors > 0);

        // A source changed on disk: the open documents are analyzed again, the projects stay as read.
        server.Notify("workspace/didChangeWatchedFiles", new JsonObject { ["changes"] = new JsonArray(new JsonObject { ["uri"] = LspSession.Uri(source), ["type"] = 2 }) });
        Assert.Equal(errors, server.Diagnostics(source)?.Count);
        // A project file changed, a file created, or nothing said: everything is read again.
        server.Notify("workspace/didChangeWatchedFiles", new JsonObject { ["changes"] = new JsonArray(new JsonObject { ["uri"] = LspSession.Uri(queen), ["type"] = 2 }) });
        Assert.Equal(errors, server.Diagnostics(source)?.Count);
        server.Notify("workspace/didChangeWatchedFiles", new JsonObject { ["changes"] = new JsonArray(new JsonObject { ["uri"] = LspSession.Uri(source), ["type"] = 1 }) });
        Assert.Equal(errors, server.Diagnostics(source)?.Count);
        server.Notify("workspace/didChangeWatchedFiles", new JsonObject());
        Assert.Equal(errors, server.Diagnostics(source)?.Count);
        // A project file saved in the editor does the same; a source saved does nothing.
        server.Notify("textDocument/didSave", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = LspSession.Uri(queen) } });
        Assert.Equal(errors, server.Diagnostics(source)?.Count);
        server.Notify("textDocument/didSave", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = LspSession.Uri(source) } });

        // The source fixed in the editor: no problems; closed: its problems are cleared, and it answers nothing.
        server.Change(source, Program.ReplaceLineEndings("\n").Replace("\t\tz.\n", ""));
        Assert.True(server.Diagnostics(source) is { Count: 0 }, server.Log);
        server.Notify("textDocument/didClose", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = LspSession.Uri(source) } });
        Assert.True(server.Diagnostics(source) is { Count: 0 });
        Assert.Null(server.Hover(source, 14, 23));
        Assert.Equal(0, server.Exit());
    }

    /// <summary>
    /// A project file open in the editor applies before it is saved: what it allows changes what its open sources may
    /// do, and they are analyzed again when it changes (not when it is edited to the same settings).
    /// </summary>
    [Fact]
    public void A_project_file_edited_in_the_editor_applies_to_its_open_sources()
    {
        const string unsafeProgram = "into namespace App { public unsafe Peek(i32 v) : i32 { i32* p = &v; return *p; } }\n";
        const string allowing = "queen 1.0;\nchunk PROJ:\n   name: App,\n   type: library\nchunk BUILD:\n   borrowcheck: off,\n   unsafe: allow\n";
        var (bench, source) = App(allowing, unsafeProgram);
        string queen = Path.Combine(Path.GetDirectoryName(source)!, "project.queen");
        using var server = new LspSession(bench.In("app"), bench.Root);
        server.Open(source, unsafeProgram, "antril");
        Assert.True(server.Diagnostics(source) is { Count: 0 }, "the project allows unsafe code: " + server.Log);

        server.Open(queen, allowing.Replace("unsafe: allow", "unsafe: deny"));
        Assert.True(server.Diagnostics(queen) is { Count: 0 });
        var denied = server.Diagnostics(source);
        Assert.True(denied is { Count: > 0 } && denied.All(d => (int?)d!["severity"] == 1), "the open project file denies it now: " + denied?.ToJsonString() + server.Log);

        server.Change(queen, allowing);
        Assert.True(server.Diagnostics(queen) is { Count: 0 });
        Assert.True(server.Diagnostics(source) is { Count: 0 }, "and allows it again");
        Assert.Equal(0, server.Exit());
    }

    [Fact]
    public void A_source_is_analyzed_with_the_libraries_its_project_names()
    {
        const string program = "import Raw;\ninto namespace App { public F() : i32 { return Box.Peek(1); } }\n";
        var (bench, source) = App(Queen + "chunk DEPS:\n   assembly: libs/Raw.lva\n", program);
        bench.Folder("raw", ("raw.ant", "into namespace Raw { public class Box { public static Peek(i32 v) : i32 { return v; } } }\n"));
        bench.In("raw").Ok("lib", "-o", Path.Combine("..", "app", "libs", "Raw.lva"), "raw.ant");
        using var server = new LspSession(bench.In("app"), bench.Root);
        server.Open(source, program, "antril");
        Assert.True(server.Diagnostics(source) is { Count: 0 }, "the library's type is known: " + server.Log);
        Assert.Contains("Peek(i32 v) : i32", server.Hover(source, 1, 53));
        Assert.Equal(0, server.Exit());
    }

    [Fact]
    public void A_core_library_that_cannot_be_found_leaves_sources_without_answers()
    {
        var (bench, source) = App();
        string empty = bench.Folder("no-core");
        using var server = new LspSession(bench.In("app"), bench.Root, "--core", empty);
        server.Open(source, Program.ReplaceLineEndings("\n"), "antril");
        Assert.Null(server.Hover(source, 14, 23));
        Assert.Empty(server.Of("semanticTokens/full", source)!["data"]!.AsArray());
        Assert.Equal(0, server.Exit());
        Assert.Contains($"larva: {empty} has no source of System.Core in an installed language (installed: Antril (.ant))", server.Log);
    }

    [Fact]
    public void A_request_that_fails_is_answered_with_an_error_and_the_loop_goes_on()
    {
        var bench = new Bench("lsp-loop");
        using var server = new LspSession(bench.In("."), bench.Root);
        // A request without what it needs: an internal error for that request, on standard error too.
        var answer = server.Answer("textDocument/didOpen", new JsonObject())!;
        Assert.Equal(-32603, (int?)answer["error"]!["code"]);
        Assert.NotEmpty((string?)answer["error"]!["message"] ?? "");
        // A notification that fails is only logged.
        server.Notify("textDocument/didChange", new JsonObject());
        // A message without its length is skipped and said; the next one is read as usual.
        server.Raw(Encoding.ASCII.GetBytes("X-Other: 1\r\n\r\n"));
        Assert.Equal("larva lsp: a message without Content-Length: skipped", server.Logged());
        Assert.Equal(-32601, (int?)server.Answer("larva/nothing", null)!["error"]!["code"]);
        // A response (the server asked nothing) is ignored.
        const string response = """{"jsonrpc":"2.0","id":9,"result":1}""";
        server.Raw(Encoding.ASCII.GetBytes($"Content-Length: {response.Length}\r\n\r\n{response}"));
        Assert.NotNull(server.Answer("shutdown", null));
        // `exit` after `shutdown`: 0.
        server.Notify("exit", null);
        Assert.Equal(0, server.Close());
        Assert.Contains("larva lsp: System.NullReferenceException", server.Log);
    }

    [Fact]
    public void Exit_without_shutdown_is_an_error_and_an_input_that_ends_mid_message_is_the_end()
    {
        var bench = new Bench("lsp-end");
        using (var server = new LspSession(bench.In("."), bench.Root))
        {
            server.Notify("exit", null);
            Assert.Equal(1, server.Close());
        }
        using (var server = new LspSession(bench.In("."), bench.Root))
        {
            // A body shorter than its header says.
            server.Raw(Encoding.ASCII.GetBytes("Content-Length: 500\r\n\r\n{\"jsonrpc\":"));
            Assert.Equal(0, server.Close());
        }
    }
}
