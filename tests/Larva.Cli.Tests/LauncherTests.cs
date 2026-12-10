extern alias launcher;

using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using launcher::Larva.Launcher;

namespace Larva.Cli.Tests;

/// <summary>
/// The `larva` command when versions are installed side by side (<c>&lt;root&gt;/versions/&lt;version&gt;</c>): which
/// version runs (the one asked for with <c>+</c>, the project's <c>PROJ larva:</c>, the default, the newest stable), how
/// versions are ordered, what a release list says, and a release's archive unpacked. Roots are temporary folders.
/// </summary>
public sealed class LauncherTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "larva-tests", "launcher-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>A version "installed": its folder with a larva in it.</summary>
    private void Install(params string[] versions)
    {
        foreach (string version in versions)
        {
            string folder = Versions.Of(root, version);
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, Versions.Executable), "");
        }
    }

    private string Project(string folder, string text)
    {
        string path = Path.Combine(root, "work", folder);
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "project.queen"), text);
        return path;
    }

    [Fact]
    public void Versions_are_ordered_as_semantic_versioning_orders_them()
    {
        string[] ordered = ["0.7.0", "0.8.0-beta.1", "0.8.0-beta.2", "0.8.0-beta.10", "0.8.0-rc.1", "0.8.0", "0.8.1", "0.10.0", "1.0.0"];
        for (int i = 0; i < ordered.Length; i++)
        {
            for (int j = 0; j < ordered.Length; j++)
                Assert.Equal(Math.Sign(i.CompareTo(j)), Math.Sign(Versions.Compare(ordered[i], ordered[j])));
        }
        Assert.Equal(0, Versions.Compare("v0.8.0", "0.8.0"));
        Assert.True(Versions.IsStable("0.8.0"));
        Assert.False(Versions.IsStable("0.8.0-beta.1"));
        Assert.True(Versions.IsVersion("0.9.0-beta.2"));
        Assert.False(Versions.IsVersion("latest"));
        Assert.False(Versions.IsVersion(".0.9.0.partial"));
    }

    [Fact]
    public void The_newest_stable_version_runs_when_nothing_else_says_which()
    {
        Install("0.7.0", "0.8.0", "0.9.0-beta.1");
        Assert.Equal(["0.9.0-beta.1", "0.8.0", "0.7.0"], Versions.Installed(root));
        var choice = Versions.Choose(root, null, root);
        Assert.Equal("0.8.0", choice.Version);
        Assert.Equal("the newest stable version", choice.Why);
    }

    [Fact]
    public void With_only_pre_releases_the_newest_of_them_runs()
    {
        Install("0.9.0-beta.1", "0.9.0-beta.2");
        Assert.Equal("0.9.0-beta.2", Versions.Choose(root, null, root).Version);
    }

    [Fact]
    public void A_folder_without_larva_is_not_a_version()
    {
        Install("0.8.0");
        Directory.CreateDirectory(Versions.Of(root, "0.9.0"));
        Directory.CreateDirectory(Path.Combine(Versions.Folder(root), ".0.9.0.12.partial"));
        Assert.Equal(["0.8.0"], Versions.Installed(root));
    }

    [Fact]
    public void The_default_wins_over_the_newest_and_goes_when_it_is_removed()
    {
        Install("0.8.0", "0.9.0-beta.1");
        Versions.SetDefault(root, "0.9.0-beta.1");
        Assert.Equal("0.9.0-beta.1", Versions.Default(root));
        Assert.Equal("0.9.0-beta.1", Versions.Choose(root, null, root).Version);
        Directory.Delete(Versions.Of(root, "0.9.0-beta.1"), recursive: true);
        Assert.Equal("0.8.0", Versions.Choose(root, null, root).Version);
        Versions.SetDefault(root, null);
        Assert.Null(Versions.Default(root));
    }

    [Fact]
    public void A_project_names_its_version_and_a_command_names_one_over_it()
    {
        Install("0.7.0", "0.8.0", "0.9.0-beta.1");
        Versions.SetDefault(root, "0.7.0");
        string project = Project("App", "queen 1.0;\n\nchunk PROJ:\n   name: App,\n   larva: \"0.9.0-beta.1\" // the new borrow checker\n\nchunk BUILD:\n   larva: 0.7.0\n");
        string inside = Path.Combine(project, "src", "deep");
        Directory.CreateDirectory(inside);
        var choice = Versions.Choose(root, null, inside);
        Assert.Equal("0.9.0-beta.1", choice.Version);
        Assert.Equal($"named by {Path.Combine(project, "project.queen")}", choice.Why);
        Assert.Equal("0.8.0", Versions.Choose(root, "0.8.0", inside).Version);
        Assert.Equal("0.8.0", Versions.Choose(root, "v0.8.0", inside).Version);
        // A project that names none: the default.
        Assert.Equal("0.7.0", Versions.Choose(root, null, Project("Other", "queen 1.0;\nchunk PROJ:\n   name: Other\n")).Version);
    }

    [Fact]
    public void A_version_that_is_not_installed_is_said_with_how_to_install_it()
    {
        Install("0.8.0");
        string project = Project("App", "queen 1.0;\nchunk PROJ:\n   larva: v0.9.0\n");
        Assert.Equal(
            $"{Path.Combine(project, "project.queen")} asks for larva 0.9.0, which is not installed (installed: 0.8.0): `larva versions install 0.9.0` installs it",
            Versions.Choose(root, null, project).Error);
        Assert.Equal(
            "asked for larva 0.7.0, which is not installed (installed: 0.8.0): `larva versions install 0.7.0` installs it",
            Versions.Choose(root, "0.7.0", root).Error);
        Directory.Delete(Versions.Folder(root), recursive: true);
        Assert.StartsWith("no version of larva is installed in ", Versions.Choose(root, null, root).Error);
    }

    [Theory]
    [InlineData("chunk PROJ:\n   larva: v0.9.0\n", "0.9.0")]
    [InlineData("chunk PROJ:\n   name: A,\n   larva: 0.9.0,\n   version: v1.0\n", "0.9.0")]
    [InlineData("chunk PROJ:\r\n   larva:\"0.9.0-beta.1\"\r\n", "0.9.0-beta.1")]
    [InlineData("chunk PROJ:\n   // larva: 0.1.0\n   name: A\n", null)]
    [InlineData("chunk BUILD:\n   larva: 0.9.0\n", null)]
    [InlineData("chunk PROJ:\n   larvae: 0.9.0\n", null)]
    [InlineData("chunk PROJ:\n   name: Demo, larva: \"0.9.0-beta.1\"\n", "0.9.0-beta.1")]
    [InlineData("chunk PROJ: larva: 0.9.0\n", "0.9.0")]
    [InlineData("chunk PROJ:\n   larva: \"0.9.0-beta.1\" /* the new compiler */\n", "0.9.0-beta.1")]
    [InlineData("chunk PROJ:\n   /*\n   larva: 0.1.0\n   */\n   name: A\n", null)]
    [InlineData("chunk PROJ:\n   name: \"a, larva: 0.1.0\"\n", null)]
    public void The_project_file_is_read_for_PROJ_larva(string text, string? version) =>
        Assert.Equal(version, Versions.PinnedIn("queen 1.0;\n" + text));

    [Fact]
    public void Releases_are_read_and_picked()
    {
        const string json = """
            [
              { "tag_name": "v0.9.0-beta.1", "draft": false, "prerelease": true,
                "assets": [ { "name": "Larva-0.9.0-beta.1-win-x64.zip", "browser_download_url": "https://example/b.zip", "digest": "sha256:ABCD" } ] },
              { "tag_name": "v0.10.0", "draft": true, "prerelease": false, "assets": [] },
              { "tag_name": "v0.8.0", "draft": false, "prerelease": false,
                "assets": [ { "name": "Larva-0.8.0-linux-x64.tar.gz", "browser_download_url": "https://example/s.tgz" } ] },
              { "tag_name": "nightly", "draft": false, "prerelease": true, "assets": [] }
            ]
            """;
        var releases = Commands.ParseReleases(json);
        Assert.Equal(["0.9.0-beta.1", "0.8.0"], releases.Select(r => r.Version));
        Assert.Equal("0.8.0", Commands.Pick(releases, "stable")!.Version);
        Assert.Equal("0.9.0-beta.1", Commands.Pick(releases, "latest")!.Version);
        Assert.Equal("0.9.0-beta.1", Commands.Pick(releases, "v0.9.0-beta.1")!.Version);
        Assert.Null(Commands.Pick(releases, "0.10.0"));
        Assert.Equal("abcd", releases[0].Assets.Single().Sha256);
        Assert.Null(releases[1].Assets.Single().Sha256);
        Assert.Equal("Larva-0.8.0-linux-x64.tar.gz", Commands.AssetName("0.8.0", "linux-x64"));
        Assert.Equal("Larva-0.8.0-win-x64.zip", Commands.AssetName("0.8.0", "win-x64"));
    }

    [Fact]
    public void A_zip_is_unpacked_into_the_versions_folder()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var writer = new StreamWriter(zip.CreateEntry(Versions.Executable).Open()))
                writer.Write("larva");
            using (var writer = new StreamWriter(zip.CreateEntry("languages/antril/language.json").Open()))
                writer.Write("{}");
        }
        Commands.Unpack(buffer.ToArray(), "Larva-0.9.0-win-x64.zip", Versions.Of(root, "0.9.0"));
        Assert.True(File.Exists(Path.Combine(Versions.Of(root, "0.9.0"), "languages", "antril", "language.json")));
        Assert.Equal(["0.9.0"], Versions.Installed(root));
        Assert.Equal(["0.9.0"], Directory.GetDirectories(Versions.Folder(root)).Select(Path.GetFileName));
    }

    [Fact]
    public void A_tarball_is_unpacked_without_its_top_folder()
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip))
        {
            var entry = new PaxTarEntry(TarEntryType.RegularFile, $"Larva-0.9.0-linux-x64/{Versions.Executable}") { DataStream = new MemoryStream("larva"u8.ToArray()) };
            tar.WriteEntry(entry);
        }
        Commands.Unpack(buffer.ToArray(), "Larva-0.9.0-linux-x64.tar.gz", Versions.Of(root, "0.9.0"));
        Assert.True(File.Exists(Path.Combine(Versions.Of(root, "0.9.0"), Versions.Executable)));
    }

    [Fact]
    public void An_archive_without_larva_installs_nothing()
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            zip.CreateEntry("README.txt");
        Assert.Throws<InvalidDataException>(() => Commands.Unpack(buffer.ToArray(), "Larva-0.9.0-win-x64.zip", Versions.Of(root, "0.9.0")));
        Assert.Empty(Directory.GetFileSystemEntries(Versions.Folder(root)));
    }

    [Fact]
    public void The_launcher_runs_the_chosen_version_with_the_same_arguments()
    {
        // Two "versions" that are the launcher's own test double: a script that prints its version and arguments.
        string launcherPath = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "larva-launcher.exe" : "larva-launcher");
        if (!File.Exists(launcherPath))
            return; // built as a library reference only
        foreach (string version in new[] { "0.8.0", "0.9.0-beta.1" })
        {
            string folder = Versions.Of(root, version);
            Directory.CreateDirectory(folder);
            if (OperatingSystem.IsWindows())
            {
                // larva.exe here is a copy of cmd: `larva /c echo …` shows what it was given.
                File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), Path.Combine(folder, "larva.exe"));
            }
            else
            {
                File.WriteAllText(Path.Combine(folder, "larva"), $"#!/bin/sh\necho \"{version} $*\"\n");
                File.SetUnixFileMode(Path.Combine(folder, "larva"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        string Run(params string[] args)
        {
            var start = new ProcessStartInfo(launcherPath) { RedirectStandardOutput = true, UseShellExecute = false, WorkingDirectory = root };
            start.Environment["LARVA_ROOT"] = root;
            foreach (string arg in args)
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return output.Trim();
        }
        if (OperatingSystem.IsWindows())
            Assert.Equal("hello \"big world\"", Run("/c", "echo", "hello", "big world")); // cmd echoes its command line as written
        else
        {
            Assert.Equal("0.8.0 build -o out", Run("build", "-o", "out"));
            Assert.Equal("0.9.0-beta.1 --version", Run("+0.9.0-beta.1", "--version"));
        }
        Assert.StartsWith(Path.Combine(Versions.Of(root, "0.8.0"), Versions.Executable) + "  (0.8.0: the newest stable version)", Run("versions", "which"));
        Assert.StartsWith(Path.Combine(Versions.Of(root, "0.9.0-beta.1"), Versions.Executable), Run("+0.9.0-beta.1", "versions", "which"));
        string list = Run("versions");
        Assert.Contains("* 0.8.0  (default: the newest stable)", list);
        Assert.Contains("0.9.0-beta.1  (pre-release)", list);
        Assert.Contains("* runs here: the newest stable version.", list);
    }
}
