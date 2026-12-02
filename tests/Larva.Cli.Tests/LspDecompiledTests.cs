using System.Text.Json.Nodes;

namespace Larva.Cli.Tests;

/// <summary>
/// <c>larva lsp</c> and the library types a program uses: go to definition into a type of System.Core (its source
/// decompiled by the language into a file of larva's data folder, opened through the <c>larva:</c> scheme), that file's
/// tokens and definitions, the workspace's symbols that are library types, and <c>larva/decompile</c>. larva's data
/// folder is the test's own (<c>LARVA_DATA</c>), so what the editor is sent can be checked against the files there.
/// </summary>
public sealed class LspDecompiledTests : IDisposable
{
    private readonly IsolatedData data = new("lsp-decompiled-data");

    public void Dispose() => data.Dispose();

    private const string Program = "import System;\n\ninto namespace App\n{\n\tMain()\n\t{\n\t\tConsole.WriteLine(\"hello\");\n\t}\n}\n";

    private const string Queen = "queen 1.0;\nchunk PROJ:\n   name: App\nchunk BUILD:\n   borrowcheck: off\n";

    /// <summary>A project with <see cref="Program"/>, a server over it, the source opened and analyzed; the source's path.</summary>
    private static (LspSession Server, string Source) Open()
    {
        var bench = new Bench("lsp-decompiled");
        string app = bench.Folder("app", ("project.queen", Queen), ("Program.ant", Program));
        string source = Path.Combine(app, "Program.ant");
        var server = new LspSession(bench.In("app"), bench.Root);
        server.Open(source, Program, "antril");
        var problems = server.Diagnostics(source);
        Assert.True(problems is { Count: 0 }, "the program has no errors: " + problems?.ToJsonString() + "\n" + server.Log);
        return (server, source);
    }

    /// <summary>The file a <c>larva:</c> URI is (the scheme's path is a file URI's).</summary>
    private static string PathOf(string uri)
    {
        Assert.StartsWith("larva:", uri);
        return new Uri("file:" + uri["larva:".Length..]).LocalPath;
    }

    /// <summary>The text of <paramref name="text"/> at a position of a location.</summary>
    private static string At(string text, JsonNode location)
    {
        int line = (int)location["range"]!["start"]!["line"]!, character = (int)location["range"]!["start"]!["character"]!;
        string[] lines = text.ReplaceLineEndings("\n").Split('\n');
        Assert.True(line < lines.Length, $"line {line} of {lines.Length}");
        return lines[line][character..];
    }

    private static JsonObject Document(string uri, int line, int character) => new()
    {
        ["textDocument"] = new JsonObject { ["uri"] = uri },
        ["position"] = new JsonObject { ["line"] = line, ["character"] = character },
    };

    [Fact]
    public void Definition_of_a_library_type_is_its_decompiled_source_in_the_data_folder()
    {
        var (server, source) = Open();
        using (server)
        {
            // `Console` of `Console.WriteLine`: the type's source, written under <data>/decompiled/<library>.
            var definition = server.At("definition", source, 6, 4);
            Assert.True(definition is not null, "a definition: " + server.Log);
            string uri = (string)definition!["uri"]!;
            string file = PathOf(uri);
            Assert.True(data.Holds(file), $"{file} is in {data.Root}");
            Assert.StartsWith(data.Of("decompiled") + Path.DirectorySeparatorChar, file, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(file), file);
            Assert.Equal(".ant", Path.GetExtension(file));
            string text = File.ReadAllText(file);
            Assert.Contains("Console", text);
            Assert.StartsWith("Console", At(text, definition));

            // `WriteLine`: a member, in the same file, at its declaration.
            var member = server.At("definition", source, 6, 12)!;
            Assert.Equal(uri, (string?)member["uri"]);
            Assert.StartsWith("WriteLine", At(File.ReadAllText(file), member));
            Assert.Single(Directory.GetFiles(data.Of("decompiled"), "*", SearchOption.AllDirectories), f => string.Equals(f, file, StringComparison.OrdinalIgnoreCase));

            // The decompiled file's tokens: five numbers each, in the editor's encoding.
            var decompiledTokens = server.Request("textDocument/semanticTokens/full", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } })!["data"]!.AsArray();
            Assert.True(decompiledTokens.Count > 0 && decompiledTokens.Count % 5 == 0, $"{decompiledTokens.Count} numbers");

            // A name in the decompiled file leads to its own type's decompiled source (`str` of a parameter, say), and a
            // place without a name leads nowhere.
            string[] lines = text.ReplaceLineEndings("\n").Split('\n');
            int line = Array.FindIndex(lines, l => l.Contains("WriteLine(str", StringComparison.Ordinal));
            Assert.True(line >= 0, "WriteLine(str in:\n" + text);
            int character = lines[line].IndexOf("WriteLine(str", StringComparison.Ordinal) + "WriteLine(".Length + 1;
            var inside = server.Request("textDocument/definition", Document(uri, line, character));
            Assert.True(inside is not null, "a definition from the decompiled file: " + server.Log);
            string target = PathOf((string)inside!["uri"]!);
            Assert.True(data.Holds(target) && File.Exists(target), target);
            Assert.Null(server.Request("textDocument/definition", Document(uri, 0, 0)));
            Assert.Equal(0, server.Exit());
        }
    }

    [Fact]
    public void Decompile_writes_the_type_s_source_and_answers_its_text_and_uri()
    {
        var (server, _) = Open();
        using (server)
        {
            var answer = server.Request("larva/decompile", new JsonObject { ["type"] = "System.Console" });
            Assert.True(answer is not null, "an answer: " + server.Log);
            string text = (string)answer!["text"]!;
            string file = PathOf((string)answer["uri"]!);
            Assert.True(data.Holds(file), $"{file} is in {data.Root}");
            Assert.Equal(text, File.ReadAllText(file));
            Assert.Contains("Console", text);

            // Declarations only: the same file, its text without bodies.
            var declarations = server.Request("larva/decompile", new JsonObject { ["type"] = "System.Console", ["bodies"] = false, ["language"] = "antril" })!;
            Assert.Equal(file, PathOf((string)declarations["uri"]!));
            Assert.Equal((string)declarations["text"]!, File.ReadAllText(file));
            Assert.True(((string)declarations["text"]!).Length <= text.Length);
            Assert.Equal(0, server.Exit());
        }
    }

    /// <summary>
    /// A type of a compiled library the project names (built with <c>larva lib</c>: its sources are not where it says): the
    /// workspace's symbols find it in its decompiled file, at the file's start; a type of the program, in its source.
    /// </summary>
    [Fact]
    public void Workspace_symbols_that_are_library_types_are_their_decompiled_files()
    {
        var bench = new Bench("lsp-decompiled-symbols");
        const string program = "import Raw;\ninto namespace App { public class Okapi { } public F() : i32 { return Zebu.Peek(1); } }\n";
        string app = bench.Folder("app", ("project.queen", Queen + "chunk DEPS:\n   assembly: libs/Raw.lva\n"), ("Program.ant", program));
        string source = Path.Combine(app, "Program.ant");
        bench.Folder("raw", ("raw.ant", "into namespace Raw { public class Zebu { public static Peek(i32 v) : i32 { return v; } } }\n"));
        bench.In("raw").Ok("lib", "-o", Path.Combine("..", "app", "libs", "Raw.lva"), "raw.ant");
        Directory.Delete(Path.Combine(bench.Root, "raw"), recursive: true);
        using var server = new LspSession(bench.In("app"), bench.Root);
        server.Open(source, program, "antril");
        Assert.True(server.Diagnostics(source) is { Count: 0 }, "the library's type is known: " + server.Log);

        var found = server.Request("workspace/symbol", new JsonObject { ["query"] = "Zebu" })!.AsArray();
        var hit = found.FirstOrDefault(h => (string?)h!["name"] == "Zebu");
        Assert.True(hit is not null, "the library's type: " + found.ToJsonString());
        Assert.Equal("Raw", (string?)hit!["containerName"]);
        string file = PathOf((string)hit["location"]!["uri"]!);
        Assert.Equal(data.Of("decompiled", "Raw", "Raw.Zebu.ant"), file, ignoreCase: true);
        Assert.Contains("class Zebu", File.ReadAllText(file));
        Assert.Equal(0, (int?)hit["location"]!["range"]!["start"]!["line"]);

        var own = Assert.Single(server.Request("workspace/symbol", new JsonObject { ["query"] = "Okapi" })!.AsArray())!;
        Assert.StartsWith("file:///", (string?)own["location"]!["uri"]);
        Assert.Equal(0, server.Exit());
    }

    /// <summary>
    /// A decompiled file the editor opens again after the server started anew (its names are not known any more): the type
    /// is decompiled again by the file's name, from the library its folder names, so its tokens and definitions are there.
    /// </summary>
    [Fact]
    public void A_decompiled_file_opened_by_a_new_server_is_decompiled_again()
    {
        var bench = new Bench("lsp-decompiled-again");
        string app = bench.Folder("app", ("project.queen", Queen), ("Program.ant", Program));
        string source = Path.Combine(app, "Program.ant");
        string uri;
        using (var first = new LspSession(bench.In("app"), bench.Root))
        {
            first.Open(source, Program, "antril");
            first.Diagnostics(source);
            uri = (string)first.At("definition", source, 6, 4)!["uri"]!;
            Assert.Equal(0, first.Exit());
        }
        string file = PathOf(uri);
        string text = File.ReadAllText(file);
        using var second = new LspSession(bench.In("app"), bench.Root);
        second.Open(source, Program, "antril");
        second.Diagnostics(source);
        var tokens = second.Request("textDocument/semanticTokens/full", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } })!["data"]!.AsArray();
        Assert.True(tokens.Count > 0 && tokens.Count % 5 == 0, $"{tokens.Count} numbers: " + second.Log);
        Assert.Equal(text, File.ReadAllText(file));

        // A decompiled file of a type that is not there: no tokens, no definitions.
        string missing = uri.Replace("System.Console", "System.Nothing", StringComparison.Ordinal);
        Assert.Empty(second.Request("textDocument/semanticTokens/full", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = missing } })!["data"]!.AsArray());
        Assert.Null(second.Request("textDocument/definition", Document(missing, 0, 0)));
        Assert.Equal(0, second.Exit());
    }
}
