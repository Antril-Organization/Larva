namespace Larva.Build
{
    /// <summary>
    /// Where larva keeps what is the user's, every folder named in lower case: its data (<c>%LOCALAPPDATA%\larva</c>:
    /// <c>cache</c>, <c>hive</c>, <c>tools</c>, <c>languages</c>, <c>templates</c>, <c>decompiled</c>) and its settings
    /// (<c>%APPDATA%\larva</c>), and what it finds next to itself (<c>languages</c>, <c>templates</c>, <c>profiles</c>).
    /// Where the file system tells case apart and only the folder an older larva made (<c>Larva</c>) is there, that one.
    /// </summary>
    public static class LarvaFolders
    {
        public const string Name = "larva";

        /// <summary>
        /// The user's data: <c>%LOCALAPPDATA%\larva</c> (<c>~/.local/share/larva</c>), or the folder <c>LARVA_DATA</c> names
        /// (a larva of its own, for tests and for trying something without touching what is installed).
        /// </summary>
        public static string Data => Environment.GetEnvironmentVariable("LARVA_DATA") is { Length: > 0 } given
            ? Path.GetFullPath(given)
            : In(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

        /// <summary>A folder of the user's data: <c>%LOCALAPPDATA%\larva\&lt;parts&gt;</c>.</summary>
        public static string DataOf(params string[] parts) => Path.Combine([Data, .. parts]);

        /// <summary>The user's settings: <c>%APPDATA%\larva</c> (<c>~/.config/larva</c>).</summary>
        public static string Settings => In(OperatingSystem.IsWindows()
            ? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)
            : Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } xdg ? xdg : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"));

        /// <summary>A folder next to larva itself (<c>languages</c>, <c>templates</c>, <c>profiles</c>).</summary>
        public static string Beside(string name) => Older(AppContext.BaseDirectory, name);

        private static string In(string root) => Older(root, Name);

        /// <summary><paramref name="root"/>/<paramref name="name"/> (lower case), or the capitalized one an older larva made when only that one is there.</summary>
        private static string Older(string root, string name)
        {
            string lower = Path.Combine(root, name);
            if (OperatingSystem.IsWindows() || Directory.Exists(lower))
                return lower;
            string capital = Path.Combine(root, char.ToUpperInvariant(name[0]) + name[1..]);
            return Directory.Exists(capital) ? capital : lower;
        }
    }
}
