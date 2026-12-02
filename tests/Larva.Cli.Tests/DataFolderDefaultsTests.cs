namespace Larva.Cli.Tests;

/// <summary>
/// The folders of larva's data folder that other variables override (<c>LARVA_TOOLS</c>, <c>LARVA_TEMPLATES</c>,
/// <c>HIVE_CACHE</c>, <c>LARVA_USER_LANGUAGES</c>): without them, the user's tools, templates, packages and languages are
/// in the data folder <c>LARVA_DATA</c> names (the test's own).
/// </summary>
public sealed class DataFolderDefaultsTests : IDisposable
{
    private static readonly string[] Overrides = ["LARVA_TOOLS", "LARVA_TEMPLATES", "HIVE_CACHE", "LARVA_USER_LANGUAGES"];

    private readonly Dictionary<string, string?> previous = Overrides.ToDictionary(v => v, Environment.GetEnvironmentVariable);
    private readonly IsolatedData data = new("defaults-data");
    private readonly Bench bench;

    /// <summary>The larva processes of these tests see none of the variables that would put a folder elsewhere.</summary>
    public DataFolderDefaultsTests()
    {
        bench = new Bench("defaults");
        foreach (string variable in Overrides)
            Environment.SetEnvironmentVariable(variable, null);
    }

    public void Dispose()
    {
        foreach (var (variable, value) in previous)
            Environment.SetEnvironmentVariable(variable, value);
        data.Dispose();
    }

    /// <summary>larva in a folder of the bench, with the bench's settings and no package cache or user language folder of its own.</summary>
    private LarvaProcess In(string name, string? userLanguages = null) =>
        new() { WorkingDirectory = bench.Folder(name), Config = bench.Config, UserLanguages = userLanguages ?? ProjectWorld.Shared.Larva.UserLanguages };

    [Fact]
    public void The_user_s_tools_are_listed_from_the_data_folder()
    {
        var larva = In("work");
        Assert.Equal("no tools installed (larva tool install Author/Name [-g])", larva.Ok("tool", "list", "-g").Trim());
        Directory.CreateDirectory(data.Of("tools"));
        File.WriteAllLines(data.Of("tools", "tools.txt"), ["greet Test/Greet 1.2.0 *", "not a tool line"]);
        string list = larva.Ok("tool", "list", "-g");
        Assert.Equal("larva greet            Test/Greet 1.2.0  [user]", list.Trim());
    }

    [Fact]
    public void The_package_cache_is_the_data_folder_s_hive()
    {
        var larva = In("work");
        Assert.Equal($"no packages in {data.Of("hive")}", larva.Ok("hive", "list").Trim());
        string fingerprint = new('a', 64);
        Assert.Contains("Test/Pkg may now be signed by ", larva.Ok("hive", "trust", "Test/Pkg", fingerprint));
        Assert.True(Directory.Exists(data.Of("hive")), "the trusted keys are kept in the data folder's hive");
        Assert.Contains(fingerprint, string.Concat(Directory.GetFiles(data.Of("hive"), "*", SearchOption.AllDirectories).Select(File.ReadAllText)));
    }

    [Fact]
    public void A_template_in_the_data_folder_is_listed_and_written()
    {
        string template = data.Of("templates", "Data Shop");
        Directory.CreateDirectory(Path.Combine(template, "files"));
        File.WriteAllText(Path.Combine(template, "template.json"), """{"name":"Data Shop","description":"A shop kept with the user's data","type":"profile"}""");
        File.WriteAllText(Path.Combine(template, "files", "{{name}}.txt"), "shop {{Name}}\n");
        var larva = In("work");
        Assert.Contains("  Data-Shop      A shop kept with the user's data", larva.Ok("new"));
        string output = larva.Ok("new", "Data-Shop", "Corner");
        Assert.Contains("Data Shop (corner.txt)", output);
        Assert.Equal("shop Corner\n", File.ReadAllText(Path.Combine(larva.WorkingDirectory, "Corner", "corner.txt")));
    }

    [Fact]
    public void Languages_are_installed_into_the_data_folder()
    {
        var larva = In("work", userLanguages: "");
        larva.Ok("languages", "install", "antril@0.8.0");
        Assert.True(File.Exists(data.Of("languages", "antril", "language.json")), string.Join("\n", Directory.GetFileSystemEntries(data.Root, "*", SearchOption.AllDirectories)));
        Assert.Contains("antril", larva.Ok("languages"));
        // A program of the language installed there builds.
        File.WriteAllText(Path.Combine(larva.WorkingDirectory, "Program.ant"), ProjectWorld.Program());
        Assert.Contains("no errors", larva.Ok("build", "--check", "--borrowcheck", "off", "Program.ant"));
    }
}
