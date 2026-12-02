namespace Larva.Cli.Tests;

/// <summary>
/// <c>larva tool</c>: tools of a project (its TOOLS chunk) and of the user (<c>-g</c>) installed from a folder registry,
/// updated, restored, listed and taken out, and what the command says when it cannot. The tool store is the test's own
/// (<c>LARVA_TOOLS</c>), as are the settings and the package cache.
/// </summary>
public sealed class ToolCommandTests : IDisposable
{
    private static readonly Lazy<(Bench Bench, string Fingerprint)> shared = new(Publish);

    private readonly string? previousStore = Environment.GetEnvironmentVariable("LARVA_TOOLS");

    /// <summary>The larva processes of these tests inherit the store from this one.</summary>
    public ToolCommandTests() => Environment.SetEnvironmentVariable("LARVA_TOOLS", shared.Value.Bench.Store);

    public void Dispose() => Environment.SetEnvironmentVariable("LARVA_TOOLS", previousStore);

    private static Bench Shared => shared.Value.Bench;

    private static string Tool(string name, string command, string version) =>
        $"queen 1.0;\n\nchunk PROJ:\n   name: {name},\n   type: tool,\n   command: {command},\n   version: v{version},\n   author: Test\n\nchunk HIVE:\n   provider: ../registry,\n   sign: ../hive.key\n";

    private static string Main(string says) =>
        $"import System;\n\nMain() : i32\n{{\n    Console.WriteLine(\"{says}\");\n    return 3;\n}}\n";

    private const string App = "queen 1.0;\n\nchunk PROJ:\n   name: App\n\nchunk HIVE:\n   provider: ../registry\n";

    /// <summary>
    /// One registry for every test, all signed by one key: <c>Test/Greet 1.2</c> and <c>Test/Hail 1.0</c> (both the command
    /// <c>greet</c>), <c>Test/Builder</c> (a command of larva's own name) and <c>Test/Raw</c> (a library).
    /// </summary>
    private static (Bench, string) Publish()
    {
        var bench = new Bench("tools");
        bench.Folder("registry");
        string fingerprint = Bench.Value(bench.In(".").Ok("hive", "key", "-o", "hive.key"), "fingerprint:");
        bench.Folder("greet", ("project.queen", Tool("Greet", "greet", "1.2")), ("Main.ant", Main("greet 1.2")));
        bench.Folder("hail", ("project.queen", Tool("Hail", "greet", "1.0")), ("Main.ant", Main("hail 1.0")));
        bench.Folder("builder", ("project.queen", Tool("Builder", "build", "1.0")), ("Main.ant", Main("builder")));
        bench.Folder("raw", ("project.queen", Tool("Raw", "raw", "1.0").Replace("type: tool,\n   command: raw", "type: library")),
            ("raw.ant", "into namespace Raw { public Peek(i32 v) : i32 { return v; } }\n"));
        foreach (string project in new[] { "greet", "hail", "builder", "raw" })
            Assert.Contains("published Test/", bench.In(project).Ok("hive", "publish"));
        return (bench, fingerprint);
    }

    [Fact]
    public void Tool_without_a_command_it_knows_shows_its_usage()
    {
        var larva = Shared.In("usage");
        foreach (string[] arguments in new string[][] { ["tool"], ["tool", "frobnicate"] })
        {
            var (code, output) = larva.Run(arguments);
            Assert.Equal(2, code);
            Assert.StartsWith("usage: larva tool install Author/Name[@version] [-g]", output);
        }
    }

    [Fact]
    public void Each_command_says_what_it_needs_when_it_is_not_given()
    {
        // A folder without a project, and a user without tools.
        var larva = Shared.In("nowhere-" + Guid.NewGuid().ToString("N")[..6]);
        var cases = new (string[] Arguments, string Message)[]
        {
            (["install"], "larva tool: larva tool install Author/Name[@version] [-g]"),
            (["install", "Test/Greet", "Test/Hail"], "larva tool: larva tool install Author/Name[@version] [-g]"),
            (["install", "nonsense"], "larva tool: larva tool install Author/Name[@version] [-g]"),
            (["install", "Test/Greet"], "larva tool: no project.queen here"),
            (["uninstall"], "larva tool: larva tool uninstall <command|Author/Name> [-g]"),
            (["uninstall", "greet"], "larva tool: no project.queen here"),
            (["update"], "larva tool: no project.queen here"),
            (["restore"], "larva tool: no project.queen here"),
            (["run"], "larva tool: larva tool run <command> [arguments...]"),
            (["run", "nothing"], "larva tool: no tool `nothing` (installed tools: larva tool list; install one with larva tool install Author/Name)"),
        };
        foreach (var (arguments, message) in cases)
        {
            var (code, output) = larva.Run(["tool", .. arguments]);
            Assert.True(code == 1, $"larva tool {string.Join(" ", arguments)} exited {code}: {output}");
            Assert.Contains(message, output);
        }
    }

    [Fact]
    public void A_project_without_tools_says_so()
    {
        string folder = "bare-" + Guid.NewGuid().ToString("N")[..6];
        Shared.Folder(folder, ("project.queen", App));
        var larva = Shared.In(folder);
        Assert.Contains("App has no tools (TOOLS)", larva.Ok("tool", "restore"));
        var (code, output) = larva.Run("tool", "update");
        Assert.Equal(1, code);
        Assert.Contains("larva tool: App has no tools (TOOLS)", output);
        (code, output) = larva.Run("tool", "update", "greet");
        Assert.Equal(1, code);
        Assert.Contains("larva tool: App has no tool `greet`", output);
        (code, output) = larva.Run("tool", "uninstall", "greet");
        Assert.Equal(1, code);
        Assert.Contains("larva tool: App has no tool `greet` (larva tool list)", output);
    }

    [Fact]
    public void A_package_that_is_not_a_tool_or_takes_a_command_of_larva_s_is_not_installed()
    {
        string folder = "refusing-" + Guid.NewGuid().ToString("N")[..6];
        string queen = Path.Combine(Shared.Folder(folder, ("project.queen", App)), "project.queen");
        var larva = Shared.In(folder);

        var (code, output) = larva.Run("tool", "install", "Test/Raw");
        Assert.Equal(1, code);
        Assert.Contains("larva tool: Test/Raw is a library, not a tool (a tool's project says `type: tool`)", output);

        (code, output) = larva.Run("tool", "install", "Test/Builder");
        Assert.Equal(1, code);
        Assert.Contains("larva tool: Test/Builder's command `build` is one of larva's own: it cannot be installed", output);

        (code, output) = larva.Run("tool", "install", "Test/Nothing");
        Assert.Equal(1, code);
        Assert.Contains("Test/Nothing", output);

        // The project is left as it was, and `larva build` is still larva's.
        Assert.Equal(App, File.ReadAllText(queen));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(queen)!, "hive.lock")));
    }

    [Fact]
    public void A_project_s_tool_is_installed_updated_restored_and_taken_out()
    {
        var bench = Shared;
        string name = "app-" + Guid.NewGuid().ToString("N")[..6];
        string folder = bench.Folder(name, ("project.queen", App));
        string queen = Path.Combine(folder, "project.queen");
        var larva = bench.In(name);
        Assert.Contains("no tools installed (larva tool install Author/Name [-g])", larva.Ok("tool", "list"));

        string installed = larva.Ok("tool", "install", "Test/Greet@1.2");
        Assert.Contains("installed Test/Greet 1.2 for App (TOOLS in project.queen): run it with `larva greet`", installed);
        Assert.Equal(App + "\nchunk TOOLS:\n   tool: Test/Greet@1.2\n", File.ReadAllText(queen));
        Assert.Contains("larva greet            Test/Greet 1.2  [App]", larva.Ok("tool", "list"));

        // Run by its command: its output and its exit code are its own.
        var (code, output) = larva.Run("tool", "run", "greet", "a");
        Assert.Equal(3, code);
        Assert.Contains("greet 1.2", output);

        // Another tool with the same command cannot come into the project.
        (code, output) = larva.Run("tool", "install", "Test/Hail");
        Assert.Equal(1, code);
        Assert.Contains("larva tool: `greet` is already Test/Greet's in this project (larva tool uninstall greet first)", output);
        Assert.DoesNotContain("Test/Hail", File.ReadAllText(queen));

        // A newer version is published: the requirement written (1.2 exactly) does not accept it; ^1.2 does.
        bench.Folder("greet", ("project.queen", Tool("Greet", "greet", "1.3")), ("Main.ant", Main("greet 1.3")));
        bench.In("greet").Ok("hive", "publish");
        Assert.Contains("  larva greet: Test/Greet 1.2", larva.Ok("tool", "update"));
        File.WriteAllText(queen, File.ReadAllText(queen).Replace("Test/Greet@1.2", "Test/Greet@^1.2"));
        (code, output) = larva.Run("tool", "update", "nothing");
        Assert.Equal(1, code);
        Assert.Contains("larva tool: App has no tool `nothing`", output);
        string updated = larva.Ok("tool", "update", "greet");
        Assert.Contains("building greet (Test/Greet 1.3)", updated);
        Assert.Contains("  larva greet: Test/Greet 1.3", updated);
        Assert.Contains("  larva greet: Test/Greet 1.3", larva.Ok("tool", "update", "Test/Greet"));
        (code, output) = larva.Run("greet");
        Assert.Equal(3, code);
        Assert.Contains("greet 1.3", output);
        Assert.DoesNotContain("building", output);

        // Without its lock the project's tool is not installed for it, until it is restored.
        File.Delete(Path.Combine(folder, "hive.lock"));
        Assert.Contains("larva ?                Test/Greet (not installed: larva tool restore)  [App]", larva.Ok("tool", "list"));
        Assert.Contains("  larva greet: Test/Greet 1.3", larva.Ok("tool", "restore"));
        Assert.Contains("\"Test/Greet\"", File.ReadAllText(Path.Combine(folder, "hive.lock")));

        // Taken out by its package's name: its entry, its chunk and its pin go.
        Assert.Contains("uninstalled Test/Greet from App", larva.Ok("tool", "uninstall", "Test/Greet"));
        Assert.Equal(App, File.ReadAllText(queen));
        Assert.DoesNotContain("Test/Greet", File.ReadAllText(Path.Combine(folder, "hive.lock")));
        (code, output) = larva.Run("tool", "run", "greet");
        Assert.Equal(1, code);
        Assert.Contains("larva tool: no tool `greet`", output);
    }

    [Fact]
    public void A_user_s_tool_is_installed_updated_and_taken_out()
    {
        var bench = Shared;
        var larva = bench.In("anywhere-" + Guid.NewGuid().ToString("N")[..6]);
        larva.Ok("config", "hive.provider", bench.Folder("registry"));
        try
        {
            var (code, output) = larva.Run("tool", "update", "-g");
            Assert.Equal(1, code);
            Assert.Contains("larva tool: no tools installed for this user", output);
            (code, output) = larva.Run("tool", "uninstall", "greet", "--global");
            Assert.Equal(1, code);
            Assert.Contains("larva tool: no tool `greet` installed for this user (larva tool list -g)", output);

            Assert.Contains("installed Test/Hail 1.0: run it with `larva greet`", larva.Ok("tool", "install", "Test/Hail", "-g"));
            Assert.Contains("larva greet            Test/Hail 1.0  [user]", larva.Ok("tool", "list", "-g"));
            Assert.Equal("greet Test/Hail 1.0 *", File.ReadAllText(Path.Combine(bench.Store, "tools.txt")).Trim());
            (code, output) = larva.Run("greet");
            Assert.Equal(3, code);
            Assert.Contains("hail 1.0", output);

            // The command is taken; larva's own commands are never a tool's.
            (code, output) = larva.Run("tool", "install", "Test/Greet", "-g");
            Assert.Equal(1, code);
            Assert.Contains("larva tool: `greet` is already Test/Hail's (larva tool uninstall greet -g first)", output);
            (code, output) = larva.Run("tool", "install", "Test/Builder", "-g");
            Assert.Equal(1, code);
            Assert.Contains("larva tool: Test/Builder's command `build` is one of larva's own: it cannot be installed", output);
            (code, output) = larva.Run("tool", "install", "Test/Raw", "-g");
            Assert.Equal(1, code);
            Assert.Contains("larva tool: Test/Raw is a library, not a tool", output);
            Assert.Equal("greet Test/Hail 1.0 *", File.ReadAllText(Path.Combine(bench.Store, "tools.txt")).Trim());

            // update: every tool of the user, or the one named (by command or by package).
            Assert.Contains("installed Test/Hail 1.0", larva.Ok("tool", "update", "-g"));
            Assert.Contains("installed Test/Hail 1.0", larva.Ok("tool", "update", "greet", "-g"));
            (code, output) = larva.Run("tool", "update", "nothing", "-g");
            Assert.Equal(1, code);
            Assert.Contains("larva tool: no tool `nothing` installed for this user", output);

            Assert.Contains("uninstalled Test/Hail (`larva greet`)", larva.Ok("tool", "uninstall", "Test/Hail", "-g"));
            Assert.Contains("no tools installed", larva.Ok("tool", "list", "-g"));
        }
        finally
        {
            larva.Run("tool", "uninstall", "greet", "-g");
            larva.Run("config", "--unset", "hive.provider");
        }
    }
}
