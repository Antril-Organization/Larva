namespace Larva.Cli.Tests;

/// <summary>
/// A corner of the shared <see cref="ProjectWorld"/> for tests that change what larva keeps for the user: its own
/// settings file (a copy of the world's, so Antril stays installed and trusted), its own Hive package cache and its own
/// tool store, and folders made in it from text.
/// </summary>
internal sealed class Bench
{
    public string Root { get; }
    public string Config { get; }
    public string Cache { get; }

    /// <summary>The tool store of this bench: tests that install tools give it to larva as <c>LARVA_TOOLS</c>.</summary>
    public string Store { get; }

    public Bench(string name)
    {
        var world = ProjectWorld.Shared;
        Root = Path.Combine(world.World.Root, name + "-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(Root);
        Config = Path.Combine(Root, "defaults.json");
        File.Copy(world.Larva.Config, Config);
        Cache = Path.Combine(Root, "hive-cache");
        Store = Path.Combine(Root, "store");
    }

    /// <summary>A folder of the bench (made when it is not there) with the files given; its path.</summary>
    public string Folder(string name, params (string File, string Text)[] files)
    {
        string folder = Path.Combine(Root, name);
        Directory.CreateDirectory(folder);
        foreach (var (file, text) in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(folder, file))!);
            File.WriteAllText(Path.Combine(folder, file), text);
        }
        return folder;
    }

    /// <summary>Runs larva in a folder of the bench, with the bench's settings and package cache.</summary>
    public LarvaProcess In(string name) =>
        new() { WorkingDirectory = Folder(name), Config = Config, UserLanguages = ProjectWorld.Shared.Larva.UserLanguages, Cache = Cache };

    /// <summary>The text after <paramref name="label"/> on its line of <paramref name="output"/> (<c>fingerprint: …</c>).</summary>
    public static string Value(string output, string label) =>
        output.ReplaceLineEndings("\n").Split('\n').Single(l => l.StartsWith(label, StringComparison.Ordinal))[label.Length..].Trim();
}
