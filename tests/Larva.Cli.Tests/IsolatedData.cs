namespace Larva.Cli.Tests;

/// <summary>
/// larva's data folder of one test (<c>LARVA_DATA</c>: its caches, hive, tools, languages, templates, decompiled sources
/// and toolchain): a new folder under the system's temporary folder, set in this process's environment so the larva
/// processes the test starts inherit it, and the variable as it was put back at the end. Made before anything runs larva,
/// so nothing a test does reaches the user's own data folder.
/// </summary>
internal sealed class IsolatedData : IDisposable
{
    private readonly string? previous = Environment.GetEnvironmentVariable("LARVA_DATA");

    /// <summary>The data folder (not made: larva makes what it keeps there).</summary>
    public string Root { get; }

    public IsolatedData(string name)
    {
        Root = Path.Combine(TestEnvironment.TempFolder(name), "larva-data");
        Environment.SetEnvironmentVariable("LARVA_DATA", Root);
    }

    /// <summary>A path in the data folder (<c>cache</c>, <c>decompiled/System.Core</c>…).</summary>
    public string Of(params string[] parts) => Path.Combine([Root, .. parts]);

    /// <summary>The files under a folder of the data folder, by their names (none when it is not there).</summary>
    public string[] Files(params string[] parts)
    {
        string folder = Of(parts);
        return Directory.Exists(folder) ? [.. Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal)!] : [];
    }

    /// <summary>Whether <paramref name="path"/> is in the data folder.</summary>
    public bool Holds(string path) =>
        Path.GetFullPath(path).StartsWith(Path.GetFullPath(Root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public void Dispose() => Environment.SetEnvironmentVariable("LARVA_DATA", previous);
}
