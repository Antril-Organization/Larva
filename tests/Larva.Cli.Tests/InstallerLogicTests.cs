using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Larva.Setup;

namespace Larva.Cli.Tests;

/// <summary>
/// What the Windows setup works out before it changes anything, and the one change it makes outside the registry
/// (larva's settings file, named by <c>LARVA_CONFIG</c>): its version and sizes, the file types it would register, the
/// programs it looks for, and what it answers when there is nothing to install or to remove. Nothing of this machine's
/// is written: folders are temporary ones.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class InstallerLogicTests
{
    private static string Folder(string name)
    {
        string folder = Path.Combine(Path.GetTempPath(), "larva-tests", name + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        return folder;
    }

    [Fact]
    public void Version_is_the_products_without_build_metadata()
    {
        Assert.Matches(@"^\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?$", Installer.Version);
        Assert.Equal("Larva", Installer.Product);
        Assert.Equal("uninstall", Installer.UninstallerName);
    }

    /// <summary>Every folder larva makes is in lower case, and the default one is the user's own (no administrator rights).</summary>
    [Fact]
    public void DefaultFolder_is_the_users_programs_folder_in_lower_case()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Assert.Equal(Path.Combine(local, "Programs", "larva"), Installer.DefaultFolder);
    }

    [Fact]
    public void Size_is_written_as_people_read_it()
    {
        var culture = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture; // the setup itself runs with the invariant culture
        try
        {
            Assert.Equal("1 KB", Installer.Size(0, '.'));
            Assert.Equal("1 KB", Installer.Size(500, '.'));
            Assert.Equal("2 KB", Installer.Size(2048, '.'));
            Assert.Equal("1023 KB", Installer.Size((1L << 20) - 1, '.'));
            Assert.Equal("1.0 MB", Installer.Size(1L << 20, '.'));
            Assert.Equal("90.4 MB", Installer.Size(94_800_000, '.'));
            Assert.Equal("90,4 MB", Installer.Size(94_800_000, ','));
            Assert.Equal("1.0 GB", Installer.Size(1L << 30, '.'));
            Assert.Equal("2,5 GB", Installer.Size(5L << 29, ','));
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    [Fact]
    public void FreeSpace_is_the_drives_or_nothing_when_there_is_no_such_drive()
    {
        string folder = Folder("free-space");
        Assert.True(Installer.FreeSpace(folder) > 0);
        // A folder that is not there yet is asked about its drive.
        Assert.Equal(Installer.FreeSpace(folder) > 0, Installer.FreeSpace(Path.Combine(folder, "not", "made", "yet")) > 0);
        Assert.Null(Installer.FreeSpace("not\0a path"));
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        if ("ZYXWVUTSRQ".FirstOrDefault(letter => !used.Contains(letter)) is var free and not '\0')
            Assert.Null(Installer.FreeSpace($@"{free}:\larva"));
        Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public void RunningFrom_counts_no_larva_in_a_folder_nothing_runs_from()
    {
        string folder = Folder("running");
        Assert.Equal(0, Installer.RunningFrom(folder));
        Assert.Equal(0, Installer.RunningFrom(folder + Path.DirectorySeparatorChar));
        Directory.Delete(folder);
    }

    /// <summary>A program's answer is what it wrote when it ended well; one that fails, or is not there, answers nothing.</summary>
    [Fact]
    public void Run_gives_what_a_program_wrote_or_nothing_when_it_failed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the setup is Windows-only");
        Assert.Equal("larva 1.2.3", Installer.Run("cmd.exe", "/c echo larva 1.2.3"));
        Assert.Null(Installer.Run("cmd.exe", "/c echo no & exit 3"));
        Assert.Null(Installer.Run(Path.Combine(Path.GetTempPath(), "larva-tests", "no-such-program-" + Guid.NewGuid().ToString("N") + ".exe"), "--version"));
    }

    [Fact]
    public void Prerequisites_say_what_is_on_this_machine()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the setup is Windows-only");
        bool OnPath(string file) => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator).Any(d => d.Length > 0 && File.Exists(Path.Combine(d, file)));
        var (msvc, clang, node) = Installer.Prerequisites();
        Assert.Equal(OnPath("node.exe"), node);
        Assert.Equal(File.Exists(@"C:\Program Files\LLVM\bin\clang.exe") || OnPath("clang.exe"), clang);
        // Without Visual Studio's installer there are no build tools to find.
        string vswhere = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (!File.Exists(vswhere))
            Assert.False(msvc);
    }

    /// <summary>A setup built without its payload (a working copy's) installs nothing, and says how one is built.</summary>
    [Fact]
    public void Install_without_a_payload_changes_nothing_and_says_so()
    {
        Assert.SkipUnless(Installer.Payload() is null, "this setup carries a payload: installing it would touch the user's folders");
        Assert.Equal(0, Installer.PayloadSize());
        string folder = Path.Combine(Path.GetTempPath(), "larva-tests", "no-payload-" + Guid.NewGuid().ToString("N")[..8]);
        var steps = new List<string>();
        var result = Installer.Install(folder, path: true, registry: true, hive: true, types: true, (_, what) => steps.Add(what));
        Assert.False(result.Success);
        Assert.Null(result.Installed);
        Assert.Equal("this setup carries no larva (build it with tools/build-installer.ps1)", result.Error);
        Assert.Empty(steps);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void Uninstall_of_a_folder_without_larva_removes_nothing()
    {
        string folder = Folder("not-installed");
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "mine");
        File.WriteAllLines(Path.Combine(folder, "uninstall.files"), ["notes.txt"]);
        Assert.Equal($"no larva in {folder}", Installer.Uninstall(folder, path: true, registry: true));
        Assert.Equal($"no larva in {folder}{Path.DirectorySeparatorChar}", Installer.Uninstall(folder + Path.DirectorySeparatorChar, path: false, registry: false));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(folder, "notes.txt")));
        Assert.True(File.Exists(Path.Combine(folder, "uninstall.files")));
        Directory.Delete(folder, recursive: true);
    }

    /// <summary>larva's own kinds of file, each with its icon in the folder's <c>icons</c>.</summary>
    [Fact]
    public void FileTypes_are_larvas_own_when_no_language_is_installed_with_it()
    {
        string folder = Folder("types-own");
        var types = Installer.FileTypes(folder);
        Assert.Equal([".lva", ".lvo", ".lvm", ".bind", ".queen", ".tqueen", ".qbin", ".hive", ".weave"], types.Select(t => t.Extension));
        Assert.Equal(["Larva.Library", "Larva.Object", "Larva.Module", "Larva.Binding", "Larva.Project", "Larva.ProfileTemplate", "Larva.QueenBinary", "Larva.Package", "Larva.Weave"], types.Select(t => t.Class));
        Assert.Contains((".queen", "Larva.Project", "Queen file", Path.Combine(folder, "icons", "file-queen.ico")), types);
        Assert.Contains((".hive", "Larva.Package", "Hive package", Path.Combine(folder, "icons", "file-hive.ico")), types);
        Assert.All(types, t => Assert.Equal(Path.Combine(folder, "icons"), Path.GetDirectoryName(t.Icon)));
        Directory.Delete(folder);
    }

    /// <summary>
    /// Each language pack installed with larva gives its source files: the extensions its manifest names (in lower case),
    /// called after the language, with the pack's icon (larva's when it has none). A manifest that cannot be read, or
    /// names no extensions, gives none.
    /// </summary>
    [Fact]
    public void FileTypes_include_the_source_files_of_the_language_packs()
    {
        string folder = Folder("types-packs");
        void Pack(string name, string manifest)
        {
            Directory.CreateDirectory(Path.Combine(folder, "languages", name));
            File.WriteAllText(Path.Combine(folder, "languages", name, "language.json"), manifest);
        }
        Pack("antril", """{ "name": "Antril", "icon": "ant-file.ico", "extensions": [".ANT", "noDot", 5, ".", ".Anth"] }""");
        Pack("my lang", """{ "extensions": [".ml"] }""");
        Pack("c-sharp", """{ "name": "C# 14!", "icon": 7, "extensions": [".cs"] }""");
        Pack("none", """{ "name": "None" }""");
        Pack("not-a-list", """{ "name": "NotAList", "extensions": ".x" }""");
        Pack("broken", "{ not json");
        var types = Installer.FileTypes(folder);
        Assert.Equal(9 + 4, types.Count);
        string own = Path.Combine(folder, "icons", "file-lva.ico");
        Assert.Contains((".ant", "Larva.Antril.ant", "Antril source file", Path.Combine(folder, "languages", "antril", "ant-file.ico")), types);
        Assert.Contains((".anth", "Larva.Antril.anth", "Antril source file", Path.Combine(folder, "languages", "antril", "ant-file.ico")), types);
        // No name: the pack's folder; no icon: larva's.
        Assert.Contains((".ml", "Larva.mylang.ml", "my lang source file", own), types);
        Assert.Contains((".cs", "Larva.C14.cs", "C# 14! source file", own), types);
        Directory.Delete(folder, recursive: true);
    }

    /// <summary>
    /// The setup makes larva's default package registry the first of those larva asks: the others the user named stay
    /// after it, and so does every other setting of the file.
    /// </summary>
    [Fact]
    public void AddHiveProvider_puts_the_registry_first_and_keeps_the_rest_of_the_settings()
    {
        string folder = Folder("hive-provider");
        string config = Path.Combine(folder, "settings", "defaults.json");
        string? before = Environment.GetEnvironmentVariable("LARVA_CONFIG");
        Environment.SetEnvironmentVariable("LARVA_CONFIG", config);
        try
        {
            // No settings yet: the file (and its folder) is made.
            Installer.AddHiveProvider();
            string written = File.ReadAllText(config);
            Assert.EndsWith("}\n", written);
            Assert.Contains("\n  \"hive.provider\"", written); // indented, as larva writes it
            var settings = JsonNode.Parse(written)!.AsObject();
            Assert.Equal("https://www.antril.org/hive-api", (string?)settings["hive.provider"]);
            Assert.Single(settings);

            // Already there: the file is not written again.
            File.WriteAllText(config, """{"hive.provider":" https://example.org/hive , HTTPS://WWW.ANTRIL.ORG/hive-api/ ","gc":"arc"}""");
            Installer.AddHiveProvider();
            Assert.Equal("""{"hive.provider":" https://example.org/hive , HTTPS://WWW.ANTRIL.ORG/hive-api/ ","gc":"arc"}""", File.ReadAllText(config));

            // Other registries, and other settings (those larva does not know too): kept.
            File.WriteAllText(config, """{ "gc": "arc", "hive.provider": "https://example.org/hive, file:C:/packages", "future": { "a": [1, 2] } }""");
            Installer.AddHiveProvider();
            settings = JsonNode.Parse(File.ReadAllText(config))!.AsObject();
            Assert.Equal("https://www.antril.org/hive-api,https://example.org/hive,file:C:/packages", (string?)settings["hive.provider"]);
            Assert.Equal("arc", (string?)settings["gc"]);
            Assert.Equal(2, settings["future"]!["a"]!.AsArray().Count);

            // A file larva could not read either (not JSON, or not an object) is replaced by one it can.
            foreach (string unreadable in new[] { "{ not json", "[1, 2]", "" })
            {
                File.WriteAllText(config, unreadable);
                Installer.AddHiveProvider();
                settings = JsonNode.Parse(File.ReadAllText(config))!.AsObject();
                Assert.Equal("https://www.antril.org/hive-api", (string?)settings["hive.provider"]);
                Assert.Single(settings);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("LARVA_CONFIG", before);
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>A settings file whose <c>hive.provider</c> is not text is one larva refuses too: the setup replaces the value.</summary>
    [Fact]
    public void AddHiveProvider_replaces_a_provider_that_is_not_text()
    {
        string folder = Folder("hive-provider-number");
        string config = Path.Combine(folder, "defaults.json");
        string? before = Environment.GetEnvironmentVariable("LARVA_CONFIG");
        Environment.SetEnvironmentVariable("LARVA_CONFIG", config);
        try
        {
            File.WriteAllText(config, """{ "hive.provider": 5, "gc": "arc" }""");
            Installer.AddHiveProvider();
            var settings = JsonNode.Parse(File.ReadAllText(config))!.AsObject();
            Assert.Equal("https://www.antril.org/hive-api", (string?)settings["hive.provider"]);
            Assert.Equal("arc", (string?)settings["gc"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LARVA_CONFIG", before);
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Texts_take_the_version_the_folder_and_the_reason()
    {
        var texts = Texts.Current;
        Assert.Equal('.', texts.Decimal);
        Assert.Equal("Larva 0.8.0 Setup", string.Format(texts.Window, "0.8.0"));
        Assert.Equal("Larva 0.8.0", string.Format(texts.Brand, "0.8.0"));
        string confirm = string.Format(texts.UninstallConfirm, "0.8.0", @"C:\Programs\larva");
        Assert.Contains("0.8.0", confirm);
        Assert.Contains(@"C:\Programs\larva", confirm);
        Assert.Contains("it is in use", string.Format(texts.UninstallFailed, "it is in use"));
        Assert.NotEqual("", texts.UninstallDone);
        // Every text is there (none left for the wizard to show empty).
        foreach (var field in typeof(Texts).GetFields().Where(f => f.FieldType == typeof(string)))
            Assert.False(string.IsNullOrWhiteSpace((string?)field.GetValue(texts)), field.Name);
    }
}
