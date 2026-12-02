using System.Text.Json.Nodes;

namespace Larva.Cli.Tests;

/// <summary>
/// <c>LARVA_DATA</c> keeps larva away from the user's own data folder (<c>%LOCALAPPDATA%\larva</c>): a build and a language
/// server session that write caches and decompiled sources write them in the folder it names, and leave the user's as it
/// was. The user's folder is only listed (names and write times), never written.
/// </summary>
public sealed class DataIsolationTests : IDisposable
{
    private readonly IsolatedData data = new("isolation-data");

    public void Dispose() => data.Dispose();

    /// <summary>The user's data folder as larva finds it without <c>LARVA_DATA</c>.</summary>
    private static string UserData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "larva");

    /// <summary>
    /// What a folder holds, for comparing: its entries by name, and everything under its folders <c>cache</c>,
    /// <c>decompiled</c> and <c>toolchain</c> with their write times.
    /// </summary>
    private static List<string> Snapshot(string root)
    {
        var seen = new List<string>();
        foreach (string entry in Directory.EnumerateFileSystemEntries(root))
            seen.Add(Path.GetFileName(entry));
        foreach (string folder in new[] { "cache", "decompiled", "toolchain" })
        {
            string path = Path.Combine(root, folder);
            if (!Directory.Exists(path))
                continue;
            seen.Add($"{folder}/ {Directory.GetLastWriteTimeUtc(path).Ticks}");
            foreach (string entry in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories))
                seen.Add($"{Path.GetRelativePath(root, entry)} {(File.Exists(entry) ? File.GetLastWriteTimeUtc(entry) : Directory.GetLastWriteTimeUtc(entry)).Ticks}");
        }
        seen.Sort(StringComparer.Ordinal);
        return seen;
    }

    [Fact]
    public void A_build_and_a_language_server_leave_the_user_s_data_folder_as_it_was()
    {
        Assert.SkipUnless(Directory.Exists(UserData), $"no {UserData} on this machine");
        var before = Snapshot(UserData);

        // Names of this test's own: a System.Core of its own text (a new cache key) and a library of its own name (a new
        // folder of decompiled sources), so whatever reached the user's folder would be new there.
        string unique = "Iso" + Guid.NewGuid().ToString("N")[..10];
        var bench = new Bench("isolation");
        string core = bench.Folder("core");
        foreach (string file in Directory.GetFiles(Path.Combine(LarvaProcess.Repository, "Library", "System.Core")))
            File.Copy(file, Path.Combine(core, Path.GetFileName(file)));
        File.AppendAllText(Path.Combine(core, "Console.ant"), $"\n// {unique}\n");
        bench.Folder(unique, ("lib.ant", $"into namespace {unique} {{ public class Zebu {{ public static Peek(i32 v) : i32 {{ return v; }} }} }}\n"));
        bench.In(unique).Ok("lib", "-o", Path.Combine("..", "app", "libs", unique + ".lva"), "--core", core, "lib.ant");
        Directory.Delete(Path.Combine(bench.Root, unique), recursive: true);
        string program = $"import System;\nimport {unique};\n\ninto namespace App\n{{\n\tMain()\n\t{{\n\t\tConsole.WriteLine(Zebu.Peek(1));\n\t}}\n}}\n";
        string app = bench.Folder("app",
            ("project.queen", $"queen 1.0;\nchunk PROJ:\n   name: App\nchunk BUILD:\n   borrowcheck: off\nchunk DEPS:\n   assembly: libs/{unique}.lva\n"),
            ("Program.ant", program));
        var larva = bench.In("app");
        Assert.Contains("no errors", larva.Ok("build", "--check", "--core", core, "project.queen"));

        string source = Path.Combine(app, "Program.ant");
        using (var server = new LspSession(larva, bench.Root, "--core", core))
        {
            server.Open(source, program, "antril");
            Assert.True(server.Diagnostics(source) is { Count: 0 }, server.Log);
            var definition = server.At("definition", source, 7, 21);
            Assert.True(definition is not null, "a definition into the library: " + server.Log);
            Assert.StartsWith("larva:", (string?)definition!["uri"]);
            Assert.NotEmpty(server.Request("workspace/symbol", new JsonObject { ["query"] = "Zebu" })!.AsArray());
            Assert.Equal(0, server.Exit());
        }

        // All of it is in the test's data folder…
        Assert.Contains(data.Files("cache"), f => f.StartsWith("System.Core-", StringComparison.Ordinal));
        Assert.Contains("Zebu", string.Concat(data.Files("decompiled", unique)));
        // …and nothing of it in the user's.
        Assert.False(Directory.Exists(Path.Combine(UserData, "decompiled", unique)));
        Assert.Equal(before, Snapshot(UserData));
    }
}
