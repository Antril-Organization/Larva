using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using Microsoft.Win32;

namespace Larva.Setup;

/// <summary>
/// What installing and removing Larva does, for the wizard and the command line alike: the files out of the embedded
/// payload, the user's PATH, the entry in Settings > Apps, and the uninstaller. Per user: no administrator rights.
/// </summary>
internal static class Installer
{
    public const string Product = "Larva";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Larva";

    /// <summary>The uninstaller's name in the installed folder (this same program: opened by that name, it uninstalls).</summary>
    public const string UninstallerName = "uninstall";

    public static string Version =>
        typeof(Installer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    /// <summary>Every folder larva makes is named in lower case: <c>%LOCALAPPDATA%\Programs\larva</c>.</summary>
    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "larva");

    public static Stream? Payload() => typeof(Installer).Assembly.GetManifestResourceStream("payload.zip");

    /// <summary>The installed size, in bytes (what the payload unpacks to).</summary>
    public static long PayloadSize()
    {
        using var payload = Payload();
        if (payload is null)
            return 0;
        using var archive = new ZipArchive(payload, ZipArchiveMode.Read);
        return archive.Entries.Sum(e => e.Length);
    }

    // ── Versions side by side ──────────────────────────
    //
    // <root>\versions\<version>\   each version complete (larva.exe, its libraries, languages, templates, icons)
    // <root>\bin\larva.exe         the launcher: runs the version a command, a project or the default asks for
    // <root>\uninstall.exe          this program (the newest one installed), which removes a version
    // <root>\default                the version chosen for everything (`larva versions default`), when one is
    //
    // The user's PATH has <root>\bin; Settings > Apps has an entry per version ("Larva 0.9.0").

    /// <summary>The launcher's name in a version's folder (copied to <c>bin\larva.exe</c>).</summary>
    public const string LauncherName = "larva-launcher.exe";

    public static string VersionFolder(string root, string version) => Larva.Launcher.Versions.Of(root, version);

    public static string BinFolder(string root) => Path.Combine(root, "bin");

    /// <summary>The versions installed in <paramref name="root"/>, the newest first.</summary>
    public static List<string> InstalledVersions(string root) => Larva.Launcher.Versions.Installed(root);

    private static string KeyOf(string version) => $"{UninstallKey} {version}";

    /// <summary>The entries of the versions in Settings > Apps (<c>Larva &lt;version&gt;</c>): version and root.</summary>
    private static List<(string Version, string Root)> RegisteredVersions()
    {
        using var uninstall = Registry.CurrentUser.OpenSubKey(Path.GetDirectoryName(UninstallKey)!);
        var found = new List<(string, string)>();
        foreach (string name in uninstall?.GetSubKeyNames() ?? [])
        {
            if (!name.StartsWith(Product + " ", StringComparison.Ordinal))
                continue;
            using var key = uninstall!.OpenSubKey(name);
            if (key?.GetValue("DisplayVersion") is string version && key.GetValue("Root") is string root)
                found.Add((version, root));
        }
        return found.OrderByDescending(f => f.Item1, Comparer<string>.Create(Larva.Launcher.Versions.Compare)).ToList();
    }

    /// <summary>Where larva is installed now (Settings > Apps knows): the root of its versions, or an older Larva's folder; or null.</summary>
    public static string? InstalledFolder()
    {
        if (RegisteredVersions() is [var newest, ..])
            return newest.Root;
        using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
        // An older Larva's `Programs\Larva` is the default folder, now in lower case (installing renames it).
        return key?.GetValue("InstallLocation") is string folder && string.Equals(Path.TrimEndingDirectorySeparator(folder), DefaultFolder, StringComparison.OrdinalIgnoreCase)
            ? DefaultFolder
            : key?.GetValue("InstallLocation") as string;
    }

    /// <summary>The newest version installed now (Settings > Apps knows), or null.</summary>
    public static string? InstalledVersion()
    {
        if (RegisteredVersions() is [var newest, ..])
            return newest.Version;
        using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
        return key?.GetValue("DisplayVersion") as string;
    }

    /// <summary>How many programs run from <paramref name="folder"/> (larva itself, or anything else there).</summary>
    public static int RunningFrom(string folder)
    {
        string inside = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        int count = 0;
        foreach (var process in Process.GetProcessesByName("larva"))
        {
            try
            {
                if (process.MainModule?.FileName is { } file && file.StartsWith(inside, StringComparison.OrdinalIgnoreCase))
                    count++;
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // Another user's process, or one that just ended: not ours.
            }
            finally
            {
                process.Dispose();
            }
        }
        return count;
    }

    /// <summary>The space free on the drive of <paramref name="folder"/>, in bytes, or null.</summary>
    public static long? FreeSpace(string folder)
    {
        try
        {
            return Path.GetPathRoot(Path.GetFullPath(folder)) is { Length: > 0 } root ? new DriveInfo(root).AvailableFreeSpace : null;
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>A size as people read it: 90.4 MB, or 90,4 MB with a decimal comma.</summary>
    public static string Size(long bytes, char decimalSeparator) => Size(bytes).Replace('.', decimalSeparator);

    private static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        _ => $"{Math.Max(1, bytes / 1024)} KB",
    };

    /// <summary>The steps <see cref="Install"/> reports that are not a file being copied.</summary>
    public const string StepPath = "<path>", StepApps = "<apps>", StepHive = "<hive>", StepTypes = "<types>", StepCheck = "<check>";

    /// <summary>The package registry the setup offers as larva's default (<c>larva config hive.provider</c>).</summary>
    public const string HiveProvider = "https://www.antril.org/hive-api";

    /// <summary>
    /// larva's settings file (as larva finds it: <c>LARVA_CONFIG</c>, else <c>%APPDATA%/larva/defaults.json</c>) with
    /// <see cref="HiveProvider"/> among its registries: first, the others it names kept, and the rest of the file kept.
    /// </summary>
    public static void AddHiveProvider()
    {
        string file = Environment.GetEnvironmentVariable("LARVA_CONFIG") is { Length: > 0 } given
            ? Path.GetFullPath(given)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "larva", "defaults.json");
        var settings = new System.Text.Json.Nodes.JsonObject();
        try
        {
            if (File.Exists(file) && System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file)) is System.Text.Json.Nodes.JsonObject read)
                settings = read;
        }
        catch (System.Text.Json.JsonException)
        {
            // An unreadable file is replaced by one larva can read.
        }
        // A value that is no text (a file written by hand) is replaced: larva reads a list of addresses there.
        string written = settings["hive.provider"] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
        var providers = written.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        if (providers.Any(p => p.TrimEnd('/').EndsWith("www.antril.org/hive-api", StringComparison.OrdinalIgnoreCase)))
            return;
        providers.Insert(0, HiveProvider);
        settings["hive.provider"] = string.Join(",", providers);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        using var stream = File.Create(file);
        using (var writer = new System.Text.Json.Utf8JsonWriter(stream, new System.Text.Json.JsonWriterOptions { Indented = true }))
            settings.WriteTo(writer);
        stream.Write("\n"u8);
    }

    public sealed record Result(bool Success, string? Installed, string? Error);

    /// <summary>
    /// Installs this version into <c>&lt;root&gt;\versions\&lt;version&gt;</c>, next to the versions already there (an
    /// older Larva installed straight into <paramref name="root"/> becomes one of them); the launcher and the uninstaller
    /// are the newest version's. <paramref name="progress"/> hears each step (0 to 1, and what it is).
    /// </summary>
    public static Result Install(string root, bool path, bool registry, bool hive, bool types, Action<double, string>? progress = null)
    {
        void Step(double fraction, string what) => progress?.Invoke(fraction, what);
        try
        {
            using var payload = Payload();
            if (payload is null)
                return new Result(false, null, "this setup carries no larva (build it with tools/build-installer.ps1)");
            root = Path.GetFullPath(root);
            Directory.CreateDirectory(root);
            string folder = VersionFolder(root, Version);
            string? self = Environment.ProcessPath is { } running ? Path.GetFullPath(running) : null;
            string inside = Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar;
            using var archive = new ZipArchive(payload, ZipArchiveMode.Read);
            // Folders are not entries to extract (they are made for their files): `name/`, or `name\` as Windows
            // PowerShell's Compress-Archive writes them.
            var entries = archive.Entries.Where(e => !e.FullName.EndsWith('/') && !e.FullName.EndsWith('\\')).ToList();
            if (!entries.Any(e => e.FullName == LauncherName))
                return new Result(false, null, $"this setup carries no {LauncherName} (build it with tools/build-installer.ps1)");
            // What stands in the way is found before anything is replaced or removed: larva running from this version's
            // folder (or from an older Larva's, which moves), and a file in use that this setup must overwrite or take away.
            bool flat = File.Exists(Path.Combine(root, "larva.exe"));
            var previous = Installed(folder);
            if (RunningFrom(flat ? root : folder) > 0)
                return new Result(false, null, $"larva is running from {(flat ? root : folder)}");
            if ((InUse(folder, previous.Concat(entries.Select(e => e.FullName)), keep: self) ?? (flat ? InUse(root, Installed(root), keep: self) : null)) is { } busy)
                return new Result(false, null, $"{busy} is in use");
            // Folders in lower case: an older Larva's (`Programs\Larva`, `Languages`, `Templates`) renamed, as Windows
            // keeps a folder's case when files are written into it; the user's folders too.
            MatchCase(root);
            MatchUserCase();
            if (flat)
            {
                KeepFlat(root, path, registry, self);
                previous = Installed(folder); // the version moved in may be this one: what it had goes if not brought again
            }
            Directory.CreateDirectory(folder);
            foreach (string directory in entries.Select(e => Path.GetDirectoryName(e.FullName.Replace('\\', '/')) ?? "").Where(d => d.Length > 0).Distinct())
            {
                string so = folder;
                foreach (string part in directory.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                    MatchCase(so = Path.Combine(so, part));
            }
            var installed = new List<string>();
            long total = Math.Max(1, entries.Sum(e => e.Length)), done = 0;
            foreach (var entry in entries)
            {
                string target = Path.GetFullPath(Path.Combine(folder, entry.FullName));
                if (!target.StartsWith(inside, StringComparison.OrdinalIgnoreCase))
                    continue; // never outside the folder
                Step(0.85 * done / total, Path.Combine("versions", Version, entry.FullName.Replace('/', '\\')));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: true);
                installed.Add(Path.GetRelativePath(folder, target));
                done += entry.Length;
            }
            // What an earlier install of this version put here and this one does not bring: only its files, and only now
            // that the new ones are in place.
            RemoveFiles(folder, Stale(previous, installed), keep: self);
            // The list of what is ours: the uninstaller removes these and nothing else that shares the folder.
            File.WriteAllLines(Path.Combine(folder, ManifestName), installed);
            // The launcher and the uninstaller: the newest version's (each knows every version older than itself).
            Step(0.88, @"bin\larva.exe");
            bool newest = InstalledVersions(root).FirstOrDefault() == Version;
            string launcher = Path.Combine(BinFolder(root), "larva.exe"), uninstaller = Path.Combine(root, "uninstall.exe");
            if (newest || !File.Exists(launcher))
                Replace(Path.Combine(folder, LauncherName), launcher);
            if (self is not null && !string.Equals(self, uninstaller, StringComparison.OrdinalIgnoreCase) && (newest || !File.Exists(uninstaller)))
                Replace(self, uninstaller);
            if (path)
            {
                Step(0.92, StepPath);
                AddToPath(BinFolder(root));
            }
            if (registry)
            {
                Step(0.95, StepApps);
                Register(root, Version);
            }
            if (hive)
            {
                Step(0.96, StepHive);
                AddHiveProvider();
            }
            if (types)
            {
                Step(0.97, StepTypes);
                UnregisterFileTypes(root);
                RegisterFileTypes(VersionFolder(root, InstalledVersions(root)[0]));
            }
            Step(0.98, StepCheck);
            string? answer = Run(launcher, $"+{Version} --version");
            Step(1, "");
            return answer is { Length: > 0 }
                ? new Result(true, answer, null)
                : new Result(false, null, $"{launcher} did not run larva {Version} (`larva +{Version} --version`)");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new Result(false, null, e.Message);
        }
    }

    /// <summary>
    /// An older Larva installed straight into <paramref name="root"/> (larva.exe there) kept as one of the versions: its
    /// files moved into <c>versions\&lt;its version&gt;</c>, its entry in Settings > Apps and its PATH entry replaced by
    /// the versions'. One whose version cannot be told (larva.exe does not answer) is removed.
    /// </summary>
    private static void KeepFlat(string root, bool path, bool registry, string? self)
    {
        var files = Installed(root).Where(f => !string.Equals(Normal(f), "uninstall.exe", StringComparison.OrdinalIgnoreCase)).ToList();
        string? version = null;
        bool entry = false; // Settings > Apps' entry is this folder's (and not another Larva's)
        using (var key = Registry.CurrentUser.OpenSubKey(UninstallKey))
        {
            if (key?.GetValue("InstallLocation") is string at && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(at)), root, StringComparison.OrdinalIgnoreCase))
            {
                version = key.GetValue("DisplayVersion") as string;
                entry = true;
            }
        }
        if (version is null && Run(Path.Combine(root, "larva.exe"), "--version") is { } answer && answer.StartsWith("larva ", StringComparison.Ordinal))
            version = answer[6..].Trim();
        UnregisterFileTypes(root);
        if (version is not null && Larva.Launcher.Versions.IsVersion(version) && !Directory.Exists(VersionFolder(root, version)))
        {
            string target = VersionFolder(root, version);
            var moved = new List<string>();
            foreach (string file in files)
            {
                string from = Path.Combine(root, file), to = Path.Combine(target, file);
                if (!File.Exists(from))
                    continue;
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(from, to);
                moved.Add(file);
            }
            File.WriteAllLines(Path.Combine(target, ManifestName), moved);
            if (registry)
                Register(root, version);
        }
        RemoveFiles(root, files.Append("uninstall.exe"), keep: self);
        string manifest = Path.Combine(root, ManifestName);
        if (File.Exists(manifest))
            File.Delete(manifest);
        if (registry && entry)
            Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
        if (path)
            RemoveFromPath(root);
    }

    /// <summary>
    /// <paramref name="target"/> replaced by a copy of <paramref name="source"/>, even while it runs (the launcher of an
    /// editor's `larva lsp`): a running program can be renamed, so it is moved aside and removed when it can be.
    /// </summary>
    private static void Replace(string source, string target)
    {
        string folder = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(folder);
        foreach (string old in Directory.EnumerateFiles(folder, Path.GetFileName(target) + ".*.old"))
        {
            try { File.Delete(old); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        try
        {
            File.Copy(source, target, overwrite: true);
        }
        catch (IOException)
        {
            File.Move(target, $"{target}.{Environment.ProcessId}.old");
            File.Copy(source, target);
        }
    }

    /// <summary>What larva needs from the machine for some commands: each with whether it was found.</summary>
    public static (bool Msvc, bool Clang, bool Node) Prerequisites()
    {
        string vswhere = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Visual Studio", "Installer", "vswhere.exe");
        string? msvc = File.Exists(vswhere) ? Run(vswhere, "-latest -prerelease -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath") : null;
        bool clang = File.Exists(@"C:\Program Files\LLVM\bin\clang.exe") || OnPath("clang.exe");
        return (msvc is { Length: > 0 }, clang, OnPath("node.exe"));
    }

    private static bool OnPath(string file) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Any(d => d.Length > 0 && File.Exists(Path.Combine(d, file)));

    public static string? Run(string file, string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true })!;
            string output = process.StandardOutput.ReadToEnd().Trim();
            process.WaitForExit(30_000);
            return process.ExitCode == 0 ? output : null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    // ── The user's PATH ────────────────────────────────

    private static List<string> PathEntries(RegistryKey environment) =>
        ((environment.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string) ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();

    private static bool Same(string a, string b) =>
        string.Equals(a.Trim().TrimEnd('\\'), b.Trim().TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    public static bool AddToPath(string folder)
    {
        using var environment = Registry.CurrentUser.CreateSubKey("Environment", writable: true);
        var entries = PathEntries(environment);
        if (entries.Any(e => Same(Environment.ExpandEnvironmentVariables(e), folder)))
            return false;
        entries.Add(folder);
        environment.SetValue("Path", string.Join(';', entries), RegistryValueKind.ExpandString);
        Native.BroadcastEnvironment();
        return true;
    }

    public static bool RemoveFromPath(string folder)
    {
        using var environment = Registry.CurrentUser.OpenSubKey("Environment", writable: true);
        if (environment is null)
            return false;
        var entries = PathEntries(environment);
        int before = entries.Count;
        entries.RemoveAll(e => Same(Environment.ExpandEnvironmentVariables(e), folder));
        if (entries.Count == before)
            return false;
        environment.SetValue("Path", string.Join(';', entries), RegistryValueKind.ExpandString);
        Native.BroadcastEnvironment();
        return true;
    }

    // ── Settings > Apps ────────────────────────────────

    /// <summary>The version's entry in Settings > Apps: <c>Larva &lt;version&gt;</c>, removed by the root's uninstaller.</summary>
    public static void Register(string root, string version)
    {
        using var key = Registry.CurrentUser.CreateSubKey(KeyOf(version), writable: true);
        string folder = VersionFolder(root, version), uninstaller = Path.Combine(root, "uninstall.exe");
        long kilobytes = Directory.Exists(folder) ? new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) / 1024 : 0;
        key.SetValue("DisplayName", $"{Product} {version}");
        key.SetValue("DisplayVersion", version);
        key.SetValue("Publisher", Product);
        key.SetValue("InstallLocation", folder);
        key.SetValue("Root", root);
        key.SetValue("DisplayIcon", uninstaller);
        key.SetValue("UninstallString", $"\"{uninstaller}\" --uninstall --version {version}");
        key.SetValue("QuietUninstallString", $"\"{uninstaller}\" --uninstall --silent --version {version}");
        key.SetValue("EstimatedSize", (int)Math.Min(kilobytes, int.MaxValue), RegistryValueKind.DWord);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    // ── File types ─────────────────────────────────────

    private const string Classes = @"Software\Classes";

    /// <summary>
    /// The kinds of file larva reads, each as Explorer will know it (its extension, a name for its class, what Explorer
    /// calls it and its icon): larva's own (icons/ in the folder) and each language pack's source files (its manifest's
    /// <c>extensions</c> and <c>icon</c>).
    /// </summary>
    public static List<(string Extension, string Class, string Name, string Icon)> FileTypes(string folder)
    {
        string icons = Path.Combine(folder, "icons");
        var types = new List<(string, string, string, string)>
        {
            (".lva", "Larva.Library", "Larva library", Path.Combine(icons, "file-lva.ico")),
            (".lvo", "Larva.Object", "Larva object file", Path.Combine(icons, "file-lvo.ico")),
            (".lvm", "Larva.Module", "Larva module", Path.Combine(icons, "file-lvm.ico")),
            (".bind", "Larva.Binding", "Larva binding description", Path.Combine(icons, "file-bind.ico")),
            (".queen", "Larva.Project", "Queen file", Path.Combine(icons, "file-queen.ico")),
            (".tqueen", "Larva.ProfileTemplate", "Queen profile template", Path.Combine(icons, "file-tqueen.ico")),
            (".qbin", "Larva.QueenBinary", "Binary queen file", Path.Combine(icons, "file-qbin.ico")),
            (".hive", "Larva.Package", "Hive package", Path.Combine(icons, "file-hive.ico")),
            (".weave", "Larva.Weave", "Weave page or component", Path.Combine(icons, "file-weave.ico")),
        };
        string languages = Path.Combine(folder, "languages");
        if (!Directory.Exists(languages))
            return types;
        foreach (string manifest in Directory.EnumerateFiles(languages, "language.json", SearchOption.AllDirectories))
        {
            try
            {
                using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifest));
                var root = json.RootElement;
                string pack = Path.GetDirectoryName(manifest)!;
                string name = root.TryGetProperty("name", out var n) && n.ValueKind == System.Text.Json.JsonValueKind.String ? n.GetString()! : Path.GetFileName(pack);
                string icon = root.TryGetProperty("icon", out var i) && i.ValueKind == System.Text.Json.JsonValueKind.String
                    ? Path.Combine(pack, i.GetString()!)
                    : Path.Combine(icons, "file-lva.ico");
                if (!root.TryGetProperty("extensions", out var extensions) || extensions.ValueKind != System.Text.Json.JsonValueKind.Array)
                    continue;
                string id = new(name.Where(char.IsLetterOrDigit).ToArray());
                foreach (var extension in extensions.EnumerateArray())
                {
                    if (extension.ValueKind == System.Text.Json.JsonValueKind.String && extension.GetString() is { Length: > 1 } e && e[0] == '.')
                        types.Add((e.ToLowerInvariant(), $"Larva.{id}.{e[1..].ToLowerInvariant()}", $"{name} source file", icon));
                }
            }
            catch (Exception e) when (e is System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
            {
                // A pack larva could not load either: no file type.
            }
        }
        return types;
    }

    /// <summary>
    /// Explorer shows larva's files with their icons: a class per kind (HKCU\Software\Classes, this user only), offered
    /// for its extension, and the extension's default only where no other program has taken it.
    /// </summary>
    public static void RegisterFileTypes(string folder)
    {
        using var classes = Registry.CurrentUser.CreateSubKey(Classes, writable: true);
        foreach (var (extension, name, description, icon) in FileTypes(folder))
        {
            if (!File.Exists(icon))
                continue;
            using (var type = classes.CreateSubKey(name, writable: true))
            {
                type.SetValue("", description);
                using var defaultIcon = type.CreateSubKey("DefaultIcon", writable: true);
                defaultIcon.SetValue("", $"\"{icon}\",0");
            }
            using var key = classes.CreateSubKey(extension, writable: true);
            if (string.IsNullOrEmpty(key.GetValue("") as string))
                key.SetValue("", name);
            // A class another program made for the extension and left with no icon (Windows' `ant_auto_file`, when a
            // file was opened with a program) is what Explorer shows: it shows ours then, and opens as it did.
            else if (key.GetValue("") is string other && !other.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                using var foreign = classes.CreateSubKey(other, writable: true);
                using var foreignIcon = foreign.OpenSubKey("DefaultIcon");
                if (foreignIcon?.GetValue("") is not string { Length: > 0 })
                {
                    using var given = foreign.CreateSubKey("DefaultIcon", writable: true);
                    given.SetValue("", $"\"{icon}\",0");
                }
            }
            using var offered = key.CreateSubKey("OpenWithProgids", writable: true);
            offered.SetValue(name, Array.Empty<byte>(), RegistryValueKind.None);
        }
        Native.AssociationsChanged();
    }

    /// <summary>
    /// Takes back <see cref="RegisterFileTypes"/>: the classes whose icon is in <paramref name="folder"/>, and their
    /// extensions' references to them (an extension left with nothing is removed).
    /// </summary>
    /// <summary>The icon <see cref="RegisterFileTypes"/> gave the class <paramref name="name"/> (an icon in the folder <paramref name="inside"/>) removed.</summary>
    private static void RemoveGivenIcon(RegistryKey classes, string name, string inside)
    {
        using var foreign = classes.OpenSubKey(name, writable: true);
        if (foreign is null)
            return;
        bool given;
        using (var icon = foreign.OpenSubKey("DefaultIcon"))
            given = icon?.GetValue("") is string value && value.TrimStart('"').StartsWith(inside, StringComparison.OrdinalIgnoreCase);
        if (given)
            foreign.DeleteSubKey("DefaultIcon", throwOnMissingSubKey: false);
    }

    public static bool UnregisterFileTypes(string folder)
    {
        using var classes = Registry.CurrentUser.OpenSubKey(Classes, writable: true);
        if (classes is null)
            return false;
        string inside = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar;
        var ours = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in classes.GetSubKeyNames().Where(n => n.StartsWith("Larva.", StringComparison.OrdinalIgnoreCase)))
        {
            using var icon = classes.OpenSubKey(name + @"\DefaultIcon");
            if (icon?.GetValue("") is string value && value.TrimStart('"').StartsWith(inside, StringComparison.OrdinalIgnoreCase))
                ours.Add(name);
        }
        if (ours.Count == 0)
            return false;
        foreach (string extension in classes.GetSubKeyNames().Where(n => n.StartsWith('.')))
        {
            using var key = classes.OpenSubKey(extension, writable: true);
            if (key is null)
                continue;
            bool changed = false;
            if (key.GetValue("") is string chosen && ours.Contains(chosen))
            {
                key.DeleteValue("", throwOnMissingValue: false);
                changed = true;
            }
            // The icon given to another program's class (one it had none of) goes too.
            else if (key.GetValue("") is string other)
                RemoveGivenIcon(classes, other, inside);
            using (var offered = key.OpenSubKey("OpenWithProgids", writable: true))
            {
                if (offered is not null)
                {
                    foreach (string name in offered.GetValueNames().Where(ours.Contains).ToList())
                    {
                        offered.DeleteValue(name);
                        changed = true;
                    }
                }
                if (changed && offered is { ValueCount: 0, SubKeyCount: 0 })
                    key.DeleteSubKey("OpenWithProgids", throwOnMissingSubKey: false);
            }
            if (changed && key.ValueCount == 0 && key.SubKeyCount == 0)
                classes.DeleteSubKey(extension, throwOnMissingSubKey: false);
        }
        foreach (string name in ours)
            classes.DeleteSubKeyTree(name, throwOnMissingSubKey: false);
        Native.AssociationsChanged();
        return true;
    }

    /// <summary>
    /// <paramref name="path"/>'s folder with the case of its name: an existing one whose name differs only in case is
    /// renamed (through a name of its own, as Windows does not rename to the same name). Best effort: one that cannot be
    /// renamed now (in use) keeps its name, and larva still finds it.
    /// </summary>
    internal static void MatchCase(string path)
    {
        try
        {
            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            string? parent = Path.GetDirectoryName(path);
            if (parent is null || !Directory.Exists(parent))
                return;
            string name = Path.GetFileName(path);
            string? existing = Directory.EnumerateDirectories(parent).Select(Path.GetFileName)
                .FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
            if (existing is null || existing == name)
                return;
            string passing = Path.Combine(parent, $"{name}.{Environment.ProcessId}.case");
            Directory.Move(Path.Combine(parent, existing), passing);
            Directory.Move(passing, path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>The user's folders an older Larva made (<c>%LOCALAPPDATA%\Larva</c>, its <c>Languages</c> and <c>Templates</c>, <c>%APPDATA%\Larva</c>) in lower case.</summary>
    private static void MatchUserCase()
    {
        string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "larva");
        MatchCase(data);
        MatchCase(Path.Combine(data, "languages"));
        MatchCase(Path.Combine(data, "templates"));
        MatchCase(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "larva"));
    }

    // ── Uninstall ──────────────────────────────────────

    /// <summary>The list of the files an installation put in its folder (relative paths, one per line).</summary>
    private const string ManifestName = "uninstall.files";

    /// <summary>What Larva 0.7.0 installed, for a folder with no list of its own.</summary>
    private static readonly string[] Known =
        ["larva.exe", "LLVM-C.dll", "libLLVMSharp.dll", "System.Core.dll", "README.txt", "uninstall.exe"];

    /// <summary>
    /// The files an earlier installation put in <paramref name="folder"/> (its list, or what 0.7.0 brought), relative to
    /// it; nothing else in the folder is ever touched.
    /// </summary>
    private static List<string> Installed(string folder)
    {
        string manifest = Path.Combine(folder, ManifestName);
        return File.Exists(manifest)
            ? File.ReadAllLines(manifest).Where(l => l.Length > 0).ToList()
            : File.Exists(Path.Combine(folder, "larva.exe")) ? Known.Concat(OldLibrary(folder)).ToList() : [];
    }

    /// <summary>A relative path as the lists compare it: one separator, no leading <c>.\</c>.</summary>
    private static string Normal(string relative)
    {
        string path = relative.Replace('/', '\\').TrimStart('\\');
        return path.StartsWith(@".\", StringComparison.Ordinal) ? path[2..] : path;
    }

    /// <summary>
    /// What an earlier installation (<paramref name="previous"/>, relative paths) put in the folder and this one
    /// (<paramref name="installed"/>) does not bring: what is removed once the new files are in place.
    /// </summary>
    internal static List<string> Stale(IEnumerable<string> previous, IEnumerable<string> installed)
    {
        var brought = new HashSet<string>(installed.Select(Normal), StringComparer.OrdinalIgnoreCase);
        return previous.Where(p => p.Length > 0 && !brought.Contains(Normal(p))).ToList();
    }

    /// <summary>
    /// The first of <paramref name="files"/> (relative to <paramref name="folder"/>) that exists and cannot be replaced
    /// or removed now (open in another program, or not ours to write), or null; the file <paramref name="keep"/> is not
    /// asked. Checked before anything is changed, so a failure leaves the installation as it was.
    /// </summary>
    internal static string? InUse(string folder, IEnumerable<string> files, string? keep)
    {
        folder = Path.GetFullPath(folder);
        string inside = Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar;
        var asked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string relative in files)
        {
            if (relative.Length == 0)
                continue;
            string file = Path.GetFullPath(Path.Combine(folder, relative));
            if (!file.StartsWith(inside, StringComparison.OrdinalIgnoreCase) || string.Equals(file, keep, StringComparison.OrdinalIgnoreCase) || !asked.Add(file))
                continue;
            if (!File.Exists(file))
                continue;
            if (!Free(file))
                return file;
        }
        return null;
    }

    /// <summary>
    /// Whether <paramref name="file"/> can be replaced or removed: deleting or overwriting needs what no other open handle
    /// may share. A file only just written is often held for a moment (an antivirus scanning it, the search indexer):
    /// asked again for a few seconds before it counts as in use.
    /// </summary>
    private static bool Free(string file)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var _ = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 20)
                    return false;
                Thread.Sleep(250);
            }
        }
    }

    /// <summary>
    /// The files <paramref name="relative"/> (to <paramref name="folder"/>) removed, and the folders they were in when
    /// that leaves them empty; nothing else in the folder is touched. The file <paramref name="keep"/> (the running
    /// uninstaller) stays, and so does the folder's list of files (<see cref="ManifestName"/>): its caller writes or
    /// removes it.
    /// </summary>
    private static void RemoveFiles(string folder, IEnumerable<string> relative, string? keep)
    {
        string inside = Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar;
        var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in relative)
        {
            string file = Path.GetFullPath(Path.Combine(folder, name));
            if (!file.StartsWith(inside, StringComparison.OrdinalIgnoreCase) || string.Equals(file, keep, StringComparison.OrdinalIgnoreCase))
                continue;
            if (File.Exists(file))
                File.Delete(file);
            for (string? parent = Path.GetDirectoryName(file); parent is not null && parent.StartsWith(inside, StringComparison.OrdinalIgnoreCase); parent = Path.GetDirectoryName(parent))
                parents.Add(parent);
        }
        foreach (string parent in parents.OrderByDescending(p => p.Length))
        {
            if (Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
                Directory.Delete(parent);
        }
    }

    /// <summary>0.7.0's System.Core sources (Library/System.Core/*.ant), relative to the folder.</summary>
    private static IEnumerable<string> OldLibrary(string folder)
    {
        string library = Path.Combine(folder, "Library", "System.Core");
        return Directory.Exists(library)
            ? Directory.EnumerateFiles(library, "*.ant").Select(f => Path.GetRelativePath(folder, f)).ToList()
            : [];
    }

    /// <summary>
    /// Takes back what <see cref="Install"/> did in <paramref name="folder"/>: its files only (anything else there stays,
    /// and so does the folder then): null, or what went wrong.
    /// </summary>
    public static string? Uninstall(string folder, bool path, bool registry)
    {
        folder = Path.GetFullPath(folder);
        if (!File.Exists(Path.Combine(folder, "larva.exe")))
            return $"no larva in {folder}";
        try
        {
            string? self = Environment.ProcessPath is { } p ? Path.GetFullPath(p) : null;
            // What stands in the way is found before anything is removed: larva running from the folder, and a file in
            // use. The file types, Settings > Apps and the user's PATH go last, once the files are gone: a failure
            // leaves a Larva that still works.
            var files = Installed(folder);
            if (RunningFrom(folder) > 0)
                return $"larva is running from {folder}: close what uses it (an editor with the Larva extension runs `larva lsp`; a build, a `larva run`) and uninstall again";
            if (InUse(folder, files, keep: self) is { } busy)
                return $"{busy} is in use by another program: close it and uninstall again";
            RemoveFiles(folder, files, keep: self);
            string manifest = Path.Combine(folder, ManifestName);
            if (File.Exists(manifest))
                File.Delete(manifest);
            UnregisterFileTypes(folder);
            if (registry)
                Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
            if (path)
                RemoveFromPath(folder);
            bool running = self is not null && string.Equals(Path.GetDirectoryName(self), folder, StringComparison.OrdinalIgnoreCase);
            if (running)
                DeleteAfterExit(self!, folder);
            else if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }
    }

    /// <summary>
    /// Takes back one version installed side by side in <paramref name="root"/>: its folder's files, its entry in Settings
    /// > Apps, and the default when it was that version. The last one takes larva with it: the launcher, the user's PATH
    /// entry, the file types and the uninstaller. Null, or what went wrong.
    /// </summary>
    public static string? UninstallVersion(string root, string version, bool path, bool registry)
    {
        root = Path.GetFullPath(root);
        string folder = VersionFolder(root, version);
        if (!File.Exists(Path.Combine(folder, "larva.exe")))
            return $"no larva {version} in {root}";
        try
        {
            string? self = Environment.ProcessPath is { } p ? Path.GetFullPath(p) : null;
            // A version `larva versions install` put there has no list of its files: the whole folder is its.
            var files = File.Exists(Path.Combine(folder, ManifestName))
                ? Installed(folder)
                : Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f)).ToList();
            if (RunningFrom(folder) > 0)
                return $"larva {version} is running from {folder}: close what uses it (an editor with the Larva extension runs `larva lsp`; a build, a `larva run`) and uninstall again";
            if (InUse(folder, files, keep: self) is { } busy)
                return $"{busy} is in use by another program: close it and uninstall again";
            RemoveFiles(folder, files, keep: self);
            string manifest = Path.Combine(folder, ManifestName);
            if (File.Exists(manifest))
                File.Delete(manifest);
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder);
            if (registry && RegisteredVersions().Any(r => r.Version == version && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(r.Root)), root, StringComparison.OrdinalIgnoreCase)))
                Registry.CurrentUser.DeleteSubKeyTree(KeyOf(version), throwOnMissingSubKey: false); // this root's entry, not another's
            if (Larva.Launcher.Versions.Default(root) == version)
                Larva.Launcher.Versions.SetDefault(root, null);
            bool hadTypes = UnregisterFileTypes(folder);
            var left = InstalledVersions(root);
            if (left.Count > 0)
            {
                if (hadTypes)
                    RegisterFileTypes(VersionFolder(root, left[0]));
                return null;
            }
            // The last version: larva itself goes.
            UnregisterFileTypes(root);
            string bin = BinFolder(root);
            string? launcher = null; // running (`larva versions remove` waits for this program): removed once it has ended
            foreach (string file in Directory.Exists(bin) ? Directory.EnumerateFiles(bin, "larva.exe*").ToList() : [])
            {
                try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { launcher = file; }
            }
            DeleteIfEmpty(bin);
            DeleteIfEmpty(Larva.Launcher.Versions.Folder(root));
            Larva.Launcher.Versions.SetDefault(root, null);
            if (path)
                RemoveFromPath(bin);
            string uninstaller = Path.Combine(root, "uninstall.exe");
            if (string.Equals(self, uninstaller, StringComparison.OrdinalIgnoreCase))
                DeleteAfterExit(self!, root, launcher);
            else
            {
                if (File.Exists(uninstaller))
                    File.Delete(uninstaller);
                DeleteIfEmpty(root);
            }
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }
    }

    private static void DeleteIfEmpty(string folder)
    {
        if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
            Directory.Delete(folder);
    }

    /// <summary>
    /// The uninstaller cannot delete itself while it runs: a script of its own waits until this process has ended (its
    /// last message closed too), then deletes <paramref name="self"/>, the folder with it only if nothing else is left
    /// there (rmdir without /s), and itself.
    /// </summary>
    private static void DeleteAfterExit(string self, string folder, string? launcher = null)
    {
        string script = Path.Combine(Path.GetTempPath(), $"larva-uninstall-{Environment.ProcessId}.cmd");
        File.WriteAllText(script, DeleteAfterExitScript(Environment.ProcessId, self, folder, launcher));
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{script}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath(),
        });
    }

    /// <summary>
    /// What <see cref="DeleteAfterExit"/> runs: waits (a second at a time, ten minutes at most) until the process
    /// <paramref name="pid"/> is gone, then deletes <paramref name="self"/>, <paramref name="folder"/> if empty, and the
    /// script.
    /// </summary>
    internal static string DeleteAfterExitScript(int pid, string self, string folder, string? launcher = null) =>
        "@echo off\r\n"
        + "set n=0\r\n"
        + ":wait\r\n"
        + $"tasklist /fi \"PID eq {pid}\" 2>nul | find \"{pid}\" >nul\r\n"
        + "if errorlevel 1 goto gone\r\n"
        + "set /a n+=1\r\n"
        + "if %n% gtr 600 goto gone\r\n"
        + "ping -n 2 127.0.0.1 >nul\r\n"
        + "goto wait\r\n"
        + ":gone\r\n"
        + $"del /f /q \"{self}\"\r\n"
        // The launcher that ran this program (`larva versions remove`) ends just after it: a few tries, then its folder.
        + (launcher is null ? "" :
            "set m=0\r\n"
            + ":launcher\r\n"
            + $"del /f /q \"{launcher}\" 2>nul\r\n"
            + $"if not exist \"{launcher}\" goto bin\r\n"
            + "set /a m+=1\r\n"
            + "if %m% gtr 30 goto bin\r\n"
            + "ping -n 2 127.0.0.1 >nul\r\n"
            + "goto launcher\r\n"
            + ":bin\r\n"
            + $"rmdir \"{Path.GetDirectoryName(launcher)}\" 2>nul\r\n")
        + $"rmdir \"{folder}\"\r\n"
        + "del \"%~f0\"\r\n";
}
