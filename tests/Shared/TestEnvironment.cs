using System.Runtime.CompilerServices;

namespace Larva.Testing;

/// <summary>
/// What every test assembly sets before its first test: larva's settings file is the tests' own (never this machine's
/// defaults; child processes inherit it), emptied at the start of the run, and so is its data folder, which is kept from
/// one run to the next (the compiled runtimes it caches), unless LARVA_DATA already names one.
/// </summary>
internal static class TestEnvironment
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        // Several processes of one test assembly run side by side (tools/test-sharded.ps1): each its own settings file.
        string shard = Environment.GetEnvironmentVariable("LARVA_TEST_SHARD") is { Length: > 0 } n ? "-shard" + n : "";
        string config = Path.Combine(Path.GetTempPath(), "larva-tests", AppDomain.CurrentDomain.FriendlyName + shard, "defaults.json");
        Directory.CreateDirectory(Path.GetDirectoryName(config)!);
        if (File.Exists(config))
            File.Delete(config);
        Environment.SetEnvironmentVariable("LARVA_CONFIG", config);
        if (Environment.GetEnvironmentVariable("LARVA_DATA") is not { Length: > 0 })
        {
            string data = Path.Combine(Path.GetTempPath(), "larva-tests", "data");
            Directory.CreateDirectory(data);
            Environment.SetEnvironmentVariable("LARVA_DATA", data);
        }
    }

    /// <summary>A new empty folder for one test, under the system's temporary folder.</summary>
    public static string TempFolder(string name)
    {
        string folder = Path.Combine(Path.GetTempPath(), "larva-tests", name + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        return folder;
    }
}
