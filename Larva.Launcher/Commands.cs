using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Larva.Launcher;

/// <summary>`larva versions`: the versions installed side by side, listed, installed, removed, and the default.</summary>
internal static class Commands
{
    /// <summary>Where releases are published (GitHub Releases of the Larva repository): <c>LARVA_RELEASES</c> replaces it (tests, a mirror).</summary>
    private const string Releases = "https://api.github.com/repos/Antril-Organization/Larva/releases?per_page=100";

    public static int Run(string root, string[] args, string? asked)
    {
        string command = args.Length > 0 ? args[0] : "list";
        string? argument = args.Length > 1 ? args[1] : null;
        try
        {
            return command switch
            {
                "list" or "ls" when args.Length <= 1 => List(root, asked),
                "which" when args.Length <= 1 => Which(root, asked),
                "default" when args.Length <= 2 => Default(root, argument),
                "install" or "add" when argument is not null && args.Length == 2 => Install(root, argument),
                "remove" or "rm" or "uninstall" when argument is not null && args.Length == 2 => Remove(root, argument),
                "help" or "--help" or "-h" => Help(),
                _ => Usage(),
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or HttpRequestException or InvalidDataException or JsonException or TaskCanceledException
            or InvalidOperationException) // a release list that is not a list
        {
            Console.Error.WriteLine($"larva versions: {e.Message}");
            return 1;
        }
    }

    private static int Usage()
    {
        Console.Error.WriteLine("larva versions: unknown command (larva versions help lists them)");
        return 2;
    }

    private static int Help()
    {
        Console.WriteLine("""
            larva versions                              the versions of larva installed, and the one that runs here
            larva versions which                        the larva that runs here, and why
            larva versions install <version|stable|latest>
                                                        downloads and installs a version (stable: the newest stable
                                                        release; latest: the newest release, a beta included)
            larva versions remove <version>             removes a version
            larva versions default <version>            the version that runs when nothing else says which
            larva versions default stable               back to the newest stable version installed (the default)

            Which version runs: `larva +<version> <command>` for one command; else the nearest project.queen's
            `PROJ larva: <version>`; else `larva versions default`; else the newest stable version installed.
            """);
        return 0;
    }

    private static int List(string root, string? asked)
    {
        var installed = Versions.Installed(root);
        if (installed.Count == 0)
        {
            Console.WriteLine($"No version of larva is installed in {Versions.Folder(root)}: `larva versions install stable` installs the latest.");
            return 0;
        }
        var choice = Versions.Choose(root, asked, Directory.GetCurrentDirectory());
        string? chosenDefault = Versions.Default(root);
        string? newestStable = installed.FirstOrDefault(Versions.IsStable);
        foreach (string version in installed)
        {
            var notes = new List<string>();
            if (!Versions.IsStable(version))
                notes.Add("pre-release");
            if (version == chosenDefault)
                notes.Add("default");
            else if (chosenDefault is null && version == newestStable)
                notes.Add("default: the newest stable");
            Console.WriteLine($"{(version == choice.Version ? "*" : " ")} {version}{(notes.Count > 0 ? $"  ({string.Join(", ", notes)})" : "")}");
        }
        if (choice.Error is not null)
            Console.WriteLine($"\n{choice.Error}");
        else
            Console.WriteLine($"\n* runs here: {choice.Why}.");
        return 0;
    }

    private static int Which(string root, string? asked)
    {
        var choice = Versions.Choose(root, asked, Directory.GetCurrentDirectory());
        if (choice.Error is not null)
        {
            Console.Error.WriteLine($"larva: {choice.Error}");
            return 1;
        }
        Console.WriteLine($"{Path.Combine(Versions.Of(root, choice.Version!), Versions.Executable)}  ({choice.Version}: {choice.Why})");
        return 0;
    }

    private static int Default(string root, string? version)
    {
        if (version is null)
        {
            var installed = Versions.Installed(root);
            string? chosen = Versions.Default(root);
            if (chosen is not null && installed.Contains(chosen))
                Console.WriteLine(chosen);
            else if (installed.FirstOrDefault(Versions.IsStable) is { } stable)
                Console.WriteLine($"{stable} (the newest stable version installed)");
            else if (installed.Count > 0)
                Console.WriteLine($"{installed[0]} (the newest version installed: no stable one is)");
            else
                Console.WriteLine("No version of larva is installed.");
            return 0;
        }
        if (version is "stable" or "none" or "reset")
        {
            Versions.SetDefault(root, null);
            Console.WriteLine("larva runs the newest stable version installed, unless a project or `+<version>` asks for another.");
            return 0;
        }
        version = Versions.Normal(version);
        if (!Versions.Installed(root).Contains(version))
        {
            Console.Error.WriteLine($"larva versions: {version} is not installed (`larva versions install {version}` installs it)");
            return 1;
        }
        Versions.SetDefault(root, version);
        Console.WriteLine($"larva runs {version} unless a project or `+<version>` asks for another.");
        return 0;
    }

    // ── Install ────────────────────────────────────────

    /// <summary>This machine's builds of larva, as releases name them: <c>Larva-&lt;version&gt;-&lt;rid&gt;.zip</c> or <c>.tar.gz</c>.</summary>
    internal static string? Rid() => RuntimeInformation.OSArchitecture switch
    {
        Architecture.X64 when OperatingSystem.IsWindows() => "win-x64",
        Architecture.X64 when OperatingSystem.IsLinux() => "linux-x64",
        Architecture.Arm64 when OperatingSystem.IsMacOS() => "osx-arm64",
        _ => null,
    };

    internal static string AssetName(string version, string rid) =>
        $"Larva-{version}-{rid}{(rid.StartsWith("win", StringComparison.Ordinal) ? ".zip" : ".tar.gz")}";

    /// <summary>A release as the list gives it: its version (the tag without its <c>v</c>), whether it is a pre-release, and its files.</summary>
    internal sealed record Release(string Version, bool Prerelease, List<(string Name, string Url, string? Sha256)> Assets);

    /// <summary>The releases in GitHub's answer (drafts left out).</summary>
    internal static List<Release> ParseReleases(string json)
    {
        using var document = JsonDocument.Parse(json);
        var releases = new List<Release>();
        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True)
                continue;
            if (!release.TryGetProperty("tag_name", out var tag) || tag.GetString() is not { } name || !Versions.IsVersion(Versions.Normal(name)))
                continue;
            var assets = new List<(string, string, string?)>();
            if (release.TryGetProperty("assets", out var list))
            {
                foreach (var asset in list.EnumerateArray())
                {
                    if (asset.TryGetProperty("name", out var n) && n.GetString() is { } file
                        && asset.TryGetProperty("browser_download_url", out var u) && u.GetString() is { } url)
                    {
                        string? digest = asset.TryGetProperty("digest", out var d) && d.GetString() is { } text
                            && text.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? text[7..].ToLowerInvariant() : null;
                        assets.Add((file, url, digest));
                    }
                }
            }
            bool pre = release.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True;
            releases.Add(new Release(Versions.Normal(name), pre || !Versions.IsStable(name), assets));
        }
        return releases;
    }

    /// <summary>The release <paramref name="wanted"/> names: <c>stable</c> (the newest stable), <c>latest</c> (the newest), or a version.</summary>
    internal static Release? Pick(List<Release> releases, string wanted)
    {
        var newest = releases.OrderByDescending(r => r.Version, Comparer<string>.Create(Versions.Compare));
        return wanted switch
        {
            "stable" => newest.FirstOrDefault(r => !r.Prerelease),
            "latest" or "beta" => newest.FirstOrDefault(),
            _ => releases.FirstOrDefault(r => r.Version == Versions.Normal(wanted)),
        };
    }

    private static HttpClient Client()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("larva-versions");
        if (Environment.GetEnvironmentVariable("GITHUB_TOKEN") is { Length: > 0 } token)
            client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static int Install(string root, string wanted)
    {
        string? rid = Rid();
        if (rid is null)
        {
            Console.Error.WriteLine($"larva versions: no build of larva is published for this system ({RuntimeInformation.OSDescription}, {RuntimeInformation.OSArchitecture})");
            return 1;
        }
        using var client = Client();
        string source = Environment.GetEnvironmentVariable("LARVA_RELEASES") is { Length: > 0 } other ? other : Releases;
        var releases = ParseReleases(client.GetStringAsync(source).GetAwaiter().GetResult());
        var release = Pick(releases, wanted);
        if (release is null)
        {
            var known = releases.Select(r => r.Version).OrderByDescending(v => v, Comparer<string>.Create(Versions.Compare)).Take(8);
            Console.Error.WriteLine($"larva versions: no release {wanted} (published: {string.Join(", ", known)})");
            return 1;
        }
        string version = release.Version;
        string target = Versions.Of(root, version);
        if (File.Exists(Path.Combine(target, Versions.Executable)))
        {
            Console.WriteLine($"larva {version} is already installed ({target}).");
            return 0;
        }
        string name = AssetName(version, rid);
        var asset = release.Assets.FirstOrDefault(a => a.Name == name);
        if (asset.Url is null)
        {
            Console.Error.WriteLine($"larva versions: larva {version} has no {name}");
            return 1;
        }
        Console.WriteLine($"Downloading {name}…");
        byte[] bytes = client.GetByteArrayAsync(asset.Url).GetAwaiter().GetResult();
        if (asset.Sha256 is null)
            Console.WriteLine($"The release gives no SHA-256 for {name}: it is installed unchecked.");
        if (asset.Sha256 is { } expected && Convert.ToHexStringLower(SHA256.HashData(bytes)) != expected)
        {
            Console.Error.WriteLine($"larva versions: {name} does not match its SHA-256 ({expected}): nothing was installed");
            return 1;
        }
        Unpack(bytes, name, target);
        Console.WriteLine($"Installed larva {version} in {target}.");
        if (Registered(root, version, add: true) == Helper.Failed)
            Console.Error.WriteLine($"larva versions: larva {version} is installed, but Settings > Apps does not list it (uninstall.exe --add-version {version} adds it)");
        if (!Versions.IsStable(version))
            Console.WriteLine($"It is a pre-release: `larva +{version} …` or `PROJ larva: {version}` uses it (`larva versions default {version}` for everything).");
        return 0;
    }

    /// <summary>
    /// A release's archive unpacked into <paramref name="target"/>: whole or not at all (unpacked beside it, then moved
    /// in). A <c>.tar.gz</c> holds one folder (<c>Larva-&lt;version&gt;-&lt;rid&gt;/</c>), whose contents are larva's.
    /// </summary>
    internal static void Unpack(byte[] archive, string name, string target)
    {
        string versions = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(versions);
        string partial = Path.Combine(versions, $".{Path.GetFileName(target)}.{Environment.ProcessId}.partial");
        if (Directory.Exists(partial))
            Directory.Delete(partial, recursive: true);
        Directory.CreateDirectory(partial);
        try
        {
            using var stream = new MemoryStream(archive);
            if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                ZipFile.ExtractToDirectory(stream, partial);
            else
            {
                using var gzip = new GZipStream(stream, CompressionMode.Decompress);
                TarFile.ExtractToDirectory(gzip, partial, overwriteFiles: false);
            }
            // One folder and nothing else: the archive's top folder, not larva's.
            string contents = partial;
            if (!File.Exists(Path.Combine(partial, Versions.Executable)) && Directory.GetFiles(partial).Length == 0
                && Directory.GetDirectories(partial) is [var only])
                contents = only;
            if (!File.Exists(Path.Combine(contents, Versions.Executable)))
                throw new InvalidDataException($"{name} has no {Versions.Executable}");
            if (Directory.Exists(target))
                Directory.Delete(target, recursive: true);
            Directory.Move(contents, target);
        }
        finally
        {
            if (Directory.Exists(partial))
                Directory.Delete(partial, recursive: true);
        }
    }

    // ── Remove ─────────────────────────────────────────

    private static int Remove(string root, string version)
    {
        version = Versions.Normal(version);
        if (!Versions.IsVersion(version) || !Versions.Installed(root).Contains(version))
        {
            Console.Error.WriteLine($"larva versions: {version} is not installed (larva versions lists them)");
            return 1;
        }
        string target = Versions.Of(root, version);
        if (string.Equals(Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"larva versions: this larva runs from {target}");
            return 1;
        }
        // On Windows the setup's uninstaller takes it back (its files, its entry in Settings > Apps, the file types); when
        // it refuses (the version is in use), nothing is deleted here either. Without one, the folder is larva's own.
        switch (Registered(root, version, add: false))
        {
            case Helper.None:
                Directory.Delete(target, recursive: true);
                break;
            case Helper.Failed:
                Console.Error.WriteLine($"larva versions: larva {version} was not removed (close what uses it: an editor's `larva lsp`, a build)");
                return 1;
        }
        if (File.Exists(Path.Combine(target, Versions.Executable)))
        {
            Console.Error.WriteLine($"larva versions: {target} was not removed");
            return 1;
        }
        if (Versions.Default(root) == version)
            Versions.SetDefault(root, null);
        var left = Versions.Installed(root);
        Console.WriteLine($"Removed larva {version}." + (left.Count == 0 ? " No version is left: `larva versions install stable` installs the latest." : ""));
        return 0;
    }

    private enum Helper { None, Done, Failed }

    /// <summary>
    /// On Windows, where the setup installed larva (its uninstaller in the root), the version is entered in or taken out of
    /// Settings > Apps by it (on removal: its files too). None where there is no uninstaller (Linux, macOS, a zip).
    /// </summary>
    private static Helper Registered(string root, string version, bool add)
    {
        string uninstaller = Path.Combine(root, "uninstall.exe");
        if (!OperatingSystem.IsWindows() || !File.Exists(uninstaller))
            return Helper.None;
        var start = new ProcessStartInfo(uninstaller) { UseShellExecute = false };
        foreach (string arg in add ? new[] { "--add-version", version } : ["--uninstall", "--silent", "--version", version])
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        process.WaitForExit();
        return process.ExitCode == 0 ? Helper.Done : Helper.Failed;
    }
}
