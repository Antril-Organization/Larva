namespace Larva.Launcher;

/// <summary>
/// The versions of larva installed side by side under one root: each complete in <c>&lt;root&gt;/versions/&lt;version&gt;/</c>,
/// the launcher in <c>&lt;root&gt;/bin</c>, and the version chosen for everything (when one is) in <c>&lt;root&gt;/default</c>.
/// </summary>
internal static class Versions
{
    /// <summary>larva's file name on this system.</summary>
    public static string Executable => OperatingSystem.IsWindows() ? "larva.exe" : "larva";

    /// <summary>The project file whose <c>PROJ larva:</c> names the version a project is built with.</summary>
    public const string ProjectFile = "project.queen";

    /// <summary>
    /// The root: <c>LARVA_ROOT</c> when it is set, else the folder above the launcher's own (<c>&lt;root&gt;/bin/larva</c>).
    /// </summary>
    public static string Root(string? variable, string launcher) =>
        variable is { Length: > 0 } ? Path.GetFullPath(variable) : Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(launcher))!)!;

    public static string Folder(string root) => Path.Combine(root, "versions");

    public static string Of(string root, string version) => Path.Combine(Folder(root), version);

    /// <summary>The versions installed (a folder with larva in it), the newest first.</summary>
    public static List<string> Installed(string root)
    {
        string folder = Folder(root);
        if (!Directory.Exists(folder))
            return [];
        return Directory.EnumerateDirectories(folder)
            .Where(d => File.Exists(Path.Combine(d, Executable)))
            .Select(d => Path.GetFileName(d)!)
            .Where(IsVersion)
            .OrderByDescending(v => v, Comparer<string>.Create(Compare))
            .ToList();
    }

    /// <summary>Whether a name is a version (<c>0.9.0</c>, <c>0.9.0-beta.2</c>), not a folder of something else.</summary>
    public static bool IsVersion(string text)
    {
        var (numbers, prerelease) = Split(text);
        return numbers.Length >= 2 && numbers.All(n => n.Length > 0 && n.All(char.IsAsciiDigit))
            && (prerelease is null || prerelease.Length > 0 && prerelease.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-'));
    }

    /// <summary>A version without the <c>v</c> it may be written with (<c>v0.9.0</c>).</summary>
    public static string Normal(string version) => version.Trim().TrimStart('v', 'V');

    /// <summary>A stable release: no pre-release suffix (<c>0.9.0</c>, not <c>0.9.0-beta.1</c>).</summary>
    public static bool IsStable(string version) => Split(version).Prerelease is null;

    /// <summary>
    /// Negative when <paramref name="a"/> is older than <paramref name="b"/>, as semantic versioning orders them (as
    /// larva does): the numbers; a pre-release before its release; pre-releases by their dot-separated parts, numbers
    /// numerically and before words.
    /// </summary>
    public static int Compare(string a, string b)
    {
        var (x, xPre) = Split(a);
        var (y, yPre) = Split(b);
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            long p = i < x.Length && long.TryParse(x[i], out var px) ? px : 0;
            long q = i < y.Length && long.TryParse(y[i], out var qy) ? qy : 0;
            if (p != q)
                return p.CompareTo(q);
        }
        if (xPre is null || yPre is null)
            return (xPre is null ? 1 : 0) - (yPre is null ? 1 : 0);
        string[] xs = xPre.Split('.'), ys = yPre.Split('.');
        for (int i = 0; i < Math.Min(xs.Length, ys.Length); i++)
        {
            bool xn = long.TryParse(xs[i], out long xv), yn = long.TryParse(ys[i], out long yv);
            int order = xn && yn ? xv.CompareTo(yv) : xn != yn ? (xn ? -1 : 1) : string.CompareOrdinal(xs[i], ys[i]);
            if (order != 0)
                return order;
        }
        return xs.Length.CompareTo(ys.Length);
    }

    private static (string[] Numbers, string? Prerelease) Split(string version)
    {
        string text = Normal(version);
        if (text.IndexOf('+') is var plus && plus >= 0)
            text = text[..plus];
        int dash = text.IndexOf('-');
        return dash < 0 ? (text.Split('.'), null) : (text[..dash].Split('.'), text[(dash + 1)..]);
    }

    // ── The default ────────────────────────────────────

    private static string DefaultFile(string root) => Path.Combine(root, "default");

    /// <summary>The version chosen for everything (<c>larva versions default</c>), or null: the newest stable one.</summary>
    public static string? Default(string root)
    {
        string file = DefaultFile(root);
        return File.Exists(file) && File.ReadAllText(file).Trim() is { Length: > 0 } text ? Normal(text) : null;
    }

    /// <summary>Sets the version chosen for everything, or (null) goes back to the newest stable one.</summary>
    public static void SetDefault(string root, string? version)
    {
        string file = DefaultFile(root);
        if (version is null)
        {
            if (File.Exists(file))
                File.Delete(file);
            return;
        }
        Directory.CreateDirectory(root);
        File.WriteAllText(file, version + "\n");
    }

    // ── A project's version ────────────────────────────

    /// <summary>
    /// The version the nearest project (<c>project.queen</c> in <paramref name="start"/> or a folder above it) names in
    /// <c>PROJ larva:</c>, with that file; the version is null when the nearest project names none (a project further up
    /// is not asked: the nearest is the one being built).
    /// </summary>
    public static (string? Version, string? File) Pinned(string start)
    {
        for (var folder = new DirectoryInfo(Path.GetFullPath(start)); folder is not null; folder = folder.Parent)
        {
            string file = Path.Combine(folder.FullName, ProjectFile);
            if (File.Exists(file))
            {
                try
                {
                    return (PinnedIn(File.ReadAllText(file)), file);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    return (null, file);
                }
            }
        }
        return (null, null);
    }

    /// <summary>
    /// The <c>larva:</c> of a project file's <c>chunk PROJ</c> (<c>larva: 0.9.0-beta.1,</c>), or null. Read as text, as
    /// larva's profile writes it: one entry per line, the chunk until the next <c>chunk</c>, <c>//</c> comments.
    /// </summary>
    public static string? PinnedIn(string text)
    {
        bool inProj = false;
        foreach (string raw in text.ReplaceLineEndings("\n").Split('\n'))
        {
            string line = raw;
            int comment = line.IndexOf("//", StringComparison.Ordinal);
            if (comment >= 0)
                line = line[..comment];
            line = line.Trim();
            if (line.StartsWith("chunk ", StringComparison.Ordinal) || line.StartsWith("chunk\t", StringComparison.Ordinal))
            {
                string name = line[6..].Trim().TrimEnd(':').Split([' ', '\t', ':'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                inProj = name == "PROJ";
                continue;
            }
            if (!inProj || !line.StartsWith("larva", StringComparison.Ordinal))
                continue;
            string rest = line[5..].TrimStart();
            if (!rest.StartsWith(':'))
                continue;
            string value = rest[1..].Trim().TrimEnd(',').Trim().Trim('"');
            return value.Length > 0 ? Normal(value) : null;
        }
        return null;
    }

    // ── Which version runs ─────────────────────────────

    /// <summary>The version that runs, and why (for <c>larva versions</c>); or what is wrong.</summary>
    public sealed record Choice(string? Version, string Why, string? Error);

    /// <summary>
    /// The version that runs: <paramref name="asked"/> (<c>larva +0.9.0 …</c>); else the nearest project's
    /// <c>PROJ larva:</c>; else the default set with <c>larva versions default</c>; else the newest stable version
    /// installed (the newest of all when only pre-releases are).
    /// </summary>
    public static Choice Choose(string root, string? asked, string directory)
    {
        var installed = Installed(root);
        if (installed.Count == 0)
            return new Choice(null, "", $"no version of larva is installed in {Folder(root)}: `larva versions install stable` installs the latest");
        if (asked is not null)
        {
            string version = Normal(asked);
            return installed.Contains(version)
                ? new Choice(version, "asked with +" + version, null)
                : new Choice(null, "", NotInstalled(version, installed, "asked for"));
        }
        var (pinned, file) = Pinned(directory);
        if (pinned is not null)
        {
            return installed.Contains(pinned)
                ? new Choice(pinned, $"named by {file}", null)
                : new Choice(null, "", NotInstalled(pinned, installed, $"{file} asks for"));
        }
        if (Default(root) is { } chosen)
        {
            if (installed.Contains(chosen))
                return new Choice(chosen, "the default (`larva versions default`)", null);
            // A default that was removed: the newest stable one, as if none was set.
        }
        string newest = installed.FirstOrDefault(IsStable) ?? installed[0];
        return new Choice(newest, IsStable(newest) ? "the newest stable version" : "the newest version (no stable one is installed)", null);
    }

    private static string NotInstalled(string version, List<string> installed, string who) =>
        $"{who} larva {version}, which is not installed (installed: {string.Join(", ", installed)}): `larva versions install {version}` installs it";
}
