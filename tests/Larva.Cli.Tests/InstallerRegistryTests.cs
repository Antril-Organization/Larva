using System.Diagnostics;
using System.Runtime.Versioning;
using Larva.Setup;
using Microsoft.Win32;

namespace Larva.Cli.Tests;

/// <summary>
/// What the Windows setup writes to the user's registry (file types, the user's PATH, Settings > Apps) and what
/// uninstalling takes back, with HKEY_CURRENT_USER sent to a registry file of the test's own for as long as it runs
/// (this process only, as the setup's own <c>--types-test</c> does): this machine's registry is never read or written.
/// A test whose registry could not be redirected does not run.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class InstallerRegistryTests
{
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Larva";

    /// <summary>HKEY_CURRENT_USER as an empty registry file in a temporary folder, until disposed.</summary>
    private sealed class OwnRegistry : IDisposable
    {
        private const nint CurrentUser = unchecked((nint)(int)0x80000001);
        private readonly nint hive;

        public string Folder { get; }

        private OwnRegistry(string folder, nint hive) => (Folder, this.hive) = (folder, hive);

        public static OwnRegistry Open(string name)
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), "the setup is Windows-only");
            string folder = Path.Combine(Path.GetTempPath(), "larva-tests", name + "-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(folder);
            int loaded = Native.RegLoadAppKey(Path.Combine(folder, "registry.dat"), out nint hive, 0xF003F, 0, 0);
            Assert.SkipUnless(loaded == 0, $"no registry file of the test's own ({loaded})");
            int overridden = Native.RegOverridePredefKey(CurrentUser, hive);
            if (overridden != 0)
            {
                Native.RegCloseKey(hive);
                Assert.Skip($"HKEY_CURRENT_USER could not be redirected ({overridden})");
            }
            var own = new OwnRegistry(folder, hive);
            // The user's own registry always has these: seen here, the redirection did not take, and nothing is run.
            bool real;
            using (var environment = Registry.CurrentUser.OpenSubKey("Environment"))
            using (var software = Registry.CurrentUser.OpenSubKey("Software"))
                real = environment is not null || software is not null;
            if (real)
            {
                own.Dispose();
                Assert.Skip("HKEY_CURRENT_USER is still the user's own");
            }
            return own;
        }

        public void Dispose()
        {
            Native.RegOverridePredefKey(CurrentUser, 0);
            Native.RegCloseKey(hive);
        }
    }

    private static void Set(string key, string? name, string value)
    {
        using var made = Registry.CurrentUser.CreateSubKey(key, writable: true);
        made.SetValue(name ?? "", value);
    }

    private static string? Get(string key, string? name = null)
    {
        using var opened = Registry.CurrentUser.OpenSubKey(key);
        return opened?.GetValue(name ?? "", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
    }

    private static bool Has(string key)
    {
        using var opened = Registry.CurrentUser.OpenSubKey(key);
        return opened is not null;
    }

    private static string[] Offered(string extension)
    {
        using var opened = Registry.CurrentUser.OpenSubKey($@"Software\Classes\{extension}\OpenWithProgids");
        return opened?.GetValueNames() ?? [];
    }

    /// <summary>An installed folder as far as file types go: the icons named, and a language pack with its own.</summary>
    private static string Installed(string root, params string[] icons)
    {
        string folder = Path.Combine(root, "larva");
        Directory.CreateDirectory(Path.Combine(folder, "icons"));
        foreach (string icon in icons)
            File.WriteAllText(Path.Combine(folder, "icons", icon), "icon");
        Directory.CreateDirectory(Path.Combine(folder, "languages", "antril"));
        File.WriteAllText(Path.Combine(folder, "languages", "antril", "language.json"), """{ "name": "Antril", "icon": "ant-file.ico", "extensions": [".ant"] }""");
        File.WriteAllText(Path.Combine(folder, "languages", "antril", "ant-file.ico"), "icon");
        return folder;
    }

    /// <summary>
    /// Explorer learns larva's files: a class per kind with its icon, the extension's default where no program had taken
    /// it, larva offered where one had, and its icon lent to a class Windows made without one. Uninstalling takes back
    /// exactly that, and leaves what other programs (and another Larva) wrote.
    /// </summary>
    [Fact]
    public void File_types_are_registered_for_this_user_and_taken_back()
    {
        using var registry = OwnRegistry.Open("setup-types");
        string folder = Installed(registry.Folder, "file-lva.ico", "file-bind.ico", "file-lvm.ico", "file-queen.ico");
        string icons = Path.Combine(folder, "icons");
        // Another program's extension, with an icon of its own; one Windows gave a class without an icon; another Larva's class.
        Set(@"Software\Classes\.bind", null, "Other.Program");
        Set(@"Software\Classes\Other.Program\DefaultIcon", null, @"C:\Other\other.ico");
        Set(@"Software\Classes\.lvm", null, "lvm_auto_file");
        Set(@"Software\Classes\lvm_auto_file\shell\open\command", null, "notepad.exe %1");
        Set(@"Software\Classes\Larva.Elsewhere\DefaultIcon", null, @"""C:\Elsewhere\larva\icons\file-x.ico"",0");
        Set(@"Software\Classes\.elsewhere", null, "Larva.Elsewhere");

        Installer.RegisterFileTypes(folder);

        // An extension nobody had: larva's class is its default, with what Explorer calls it and its icon.
        Assert.Equal("Larva.Library", Get(@"Software\Classes\.lva"));
        Assert.Equal("Larva library", Get(@"Software\Classes\Larva.Library"));
        Assert.Equal($"\"{Path.Combine(icons, "file-lva.ico")}\",0", Get(@"Software\Classes\Larva.Library\DefaultIcon"));
        Assert.Equal(["Larva.Library"], Offered(".lva"));
        Assert.Equal("Larva.Project", Get(@"Software\Classes\.queen"));
        // A language pack's source files, with the pack's icon.
        Assert.Equal("Larva.Antril.ant", Get(@"Software\Classes\.ant"));
        Assert.Equal("Antril source file", Get(@"Software\Classes\Larva.Antril.ant"));
        Assert.Equal($"\"{Path.Combine(folder, "languages", "antril", "ant-file.ico")}\",0", Get(@"Software\Classes\Larva.Antril.ant\DefaultIcon"));
        // Another program's extension stays its own: larva is only offered for it.
        Assert.Equal("Other.Program", Get(@"Software\Classes\.bind"));
        Assert.Equal(@"C:\Other\other.ico", Get(@"Software\Classes\Other.Program\DefaultIcon"));
        Assert.Equal(["Larva.Binding"], Offered(".bind"));
        // A class with no icon shows larva's, and opens as it did.
        Assert.Equal("lvm_auto_file", Get(@"Software\Classes\.lvm"));
        Assert.Equal($"\"{Path.Combine(icons, "file-lvm.ico")}\",0", Get(@"Software\Classes\lvm_auto_file\DefaultIcon"));
        Assert.Equal("notepad.exe %1", Get(@"Software\Classes\lvm_auto_file\shell\open\command"));
        // A kind whose icon the folder does not have is not registered.
        Assert.False(Has(@"Software\Classes\.lvo"));
        Assert.False(Has(@"Software\Classes\Larva.Object"));

        // Registering again changes nothing.
        Installer.RegisterFileTypes(folder);
        Assert.Equal("Larva.Library", Get(@"Software\Classes\.lva"));
        Assert.Equal(["Larva.Binding"], Offered(".bind"));

        // Another folder's uninstall finds nothing of its own here.
        Installer.UnregisterFileTypes(Path.Combine(registry.Folder, "larva-2"));
        Assert.Equal("Larva.Library", Get(@"Software\Classes\.lva"));

        Installer.UnregisterFileTypes(folder);

        Assert.False(Has(@"Software\Classes\.lva"));
        Assert.False(Has(@"Software\Classes\.queen"));
        Assert.False(Has(@"Software\Classes\.ant"));
        Assert.False(Has(@"Software\Classes\Larva.Library"));
        Assert.False(Has(@"Software\Classes\Larva.Antril.ant"));
        Assert.Equal("Other.Program", Get(@"Software\Classes\.bind"));
        Assert.False(Has(@"Software\Classes\.bind\OpenWithProgids"));
        Assert.Equal(@"C:\Other\other.ico", Get(@"Software\Classes\Other.Program\DefaultIcon"));
        Assert.Equal("lvm_auto_file", Get(@"Software\Classes\.lvm"));
        Assert.False(Has(@"Software\Classes\lvm_auto_file\DefaultIcon"));
        Assert.Equal("notepad.exe %1", Get(@"Software\Classes\lvm_auto_file\shell\open\command"));
        Assert.Equal("Larva.Elsewhere", Get(@"Software\Classes\.elsewhere"));
        Assert.True(Has(@"Software\Classes\Larva.Elsewhere\DefaultIcon"));
    }

    /// <summary>The folder goes on the user's PATH once (however it is written there), after what was there; removing it leaves the rest.</summary>
    [Fact]
    public void The_users_PATH_gets_the_folder_once_and_loses_only_it()
    {
        using var registry = OwnRegistry.Open("setup-path");
        string folder = Path.Combine(registry.Folder, "larva");
        // No PATH of the user's at all: nothing to remove.
        Assert.False(Installer.RemoveFromPath(folder));

        Assert.True(Installer.AddToPath(folder));
        Assert.Equal(folder, Get("Environment", "Path"));
        using (var environment = Registry.CurrentUser.OpenSubKey("Environment")!)
            Assert.Equal(RegistryValueKind.ExpandString, environment.GetValueKind("Path"));
        Assert.False(Installer.AddToPath(folder));
        Assert.False(Installer.AddToPath(folder.ToUpperInvariant() + @"\"));
        Assert.Equal(folder, Get("Environment", "Path"));

        // What was there stays first, as it was written (its variables not expanded).
        Environment.SetEnvironmentVariable("LARVA_SETUP_TEST_HOME", registry.Folder);
        try
        {
            using (var environment = Registry.CurrentUser.CreateSubKey("Environment", writable: true))
                environment.SetValue("Path", @"%USERPROFILE%\bin;;C:\Tools\", RegistryValueKind.ExpandString);
            Assert.True(Installer.AddToPath(folder));
            Assert.Equal($@"%USERPROFILE%\bin;C:\Tools\;{folder}", Get("Environment", "Path"));
            // Named through a variable, it is the same folder.
            using (var environment = Registry.CurrentUser.CreateSubKey("Environment", writable: true))
                environment.SetValue("Path", @"C:\Tools;%LARVA_SETUP_TEST_HOME%\larva\", RegistryValueKind.ExpandString);
            Assert.False(Installer.AddToPath(folder));
            Assert.True(Installer.RemoveFromPath(folder));
            Assert.Equal(@"C:\Tools", Get("Environment", "Path"));
            Assert.False(Installer.RemoveFromPath(folder));
            Assert.Equal(@"C:\Tools", Get("Environment", "Path"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LARVA_SETUP_TEST_HOME", null);
        }
    }

    [Fact]
    public void What_is_installed_is_what_Settings_Apps_knows()
    {
        using var registry = OwnRegistry.Open("setup-installed");
        Assert.Null(Installer.InstalledFolder());
        Assert.Null(Installer.InstalledVersion());

        Set(UninstallKey, "DisplayVersion", "0.7.0");
        Set(UninstallKey, "InstallLocation", @"D:\Tools\Larva");
        Assert.Equal("0.7.0", Installer.InstalledVersion());
        Assert.Equal(@"D:\Tools\Larva", Installer.InstalledFolder());

        // An older Larva's default folder (`Programs\Larva`) is the default one, now in lower case.
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Set(UninstallKey, "InstallLocation", Path.Combine(local, "Programs", "Larva") + @"\");
        Assert.Equal(Path.Combine(local, "Programs", "larva"), Installer.InstalledFolder());
    }

    /// <summary>
    /// Uninstalling removes the files the installation listed (and the folders they leave empty), its file types, its
    /// entry in Settings > Apps and its folder from the user's PATH; what else is in the folder stays, and the folder with it.
    /// </summary>
    [Fact]
    public void Uninstall_takes_back_the_listed_files_the_file_types_the_entry_and_the_PATH()
    {
        using var registry = OwnRegistry.Open("setup-uninstall");
        string folder = Installed(registry.Folder, "file-lva.ico");
        File.WriteAllText(Path.Combine(folder, "larva.exe"), "larva");
        File.WriteAllText(Path.Combine(folder, "uninstall.exe"), "setup");
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "the user's");
        File.WriteAllLines(Path.Combine(folder, "uninstall.files"),
            ["larva.exe", @"icons\file-lva.ico", "languages/antril/language.json", @"languages\antril\ant-file.ico", "", "gone-already.dll", @"..\outside.txt", "uninstall.exe"]);
        File.WriteAllText(Path.Combine(registry.Folder, "outside.txt"), "not larva's");
        Installer.RegisterFileTypes(folder);
        Installer.AddToPath(@"C:\Tools");
        Installer.AddToPath(folder);
        Set(UninstallKey, "DisplayVersion", "0.8.0");
        Set(UninstallKey, "InstallLocation", folder);
        Assert.Equal("Larva.Library", Get(@"Software\Classes\.lva"));

        // A file another program holds stops it before anything is removed.
        using (new FileStream(Path.Combine(folder, "icons", "file-lva.ico"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal($"{Path.Combine(folder, "icons", "file-lva.ico")} is in use by another program: close it and uninstall again", Installer.Uninstall(folder, path: true, registry: true));
            Assert.True(File.Exists(Path.Combine(folder, "larva.exe")));
            Assert.Equal("0.8.0", Installer.InstalledVersion());
            Assert.Equal("Larva.Library", Get(@"Software\Classes\.lva"));
        }

        // Asked to leave Settings > Apps and the PATH as they are, it does.
        string kept = Path.Combine(registry.Folder, "kept");
        Directory.CreateDirectory(kept);
        File.WriteAllText(Path.Combine(kept, "larva.exe"), "larva");
        File.WriteAllLines(Path.Combine(kept, "uninstall.files"), ["larva.exe"]);
        Assert.Null(Installer.Uninstall(kept, path: false, registry: false));
        Assert.False(Directory.Exists(kept)); // nothing else was in it
        Assert.Equal("0.8.0", Installer.InstalledVersion());
        Assert.Equal($@"C:\Tools;{folder}", Get("Environment", "Path"));

        Assert.Null(Installer.Uninstall(folder, path: true, registry: true));

        Assert.Equal(["notes.txt"], Directory.GetFileSystemEntries(folder).Select(Path.GetFileName));
        Assert.Equal("the user's", File.ReadAllText(Path.Combine(folder, "notes.txt")));
        Assert.Equal("not larva's", File.ReadAllText(Path.Combine(registry.Folder, "outside.txt")));
        Assert.False(Has(@"Software\Classes\.lva"));
        Assert.False(Has(@"Software\Classes\Larva.Library"));
        Assert.Null(Installer.InstalledVersion());
        Assert.False(Has(UninstallKey));
        Assert.Equal(@"C:\Tools", Get("Environment", "Path"));
        // Nothing is left to uninstall.
        Assert.Equal($"no larva in {folder}", Installer.Uninstall(folder, path: true, registry: true));
    }

    /// <summary>A folder Larva 0.7.0 installed has no list of its files: what that version brought is removed, and nothing else.</summary>
    [Fact]
    public void Uninstall_of_an_installation_without_a_list_removes_what_that_version_brought()
    {
        using var registry = OwnRegistry.Open("setup-uninstall-old");
        string folder = Path.Combine(registry.Folder, "Larva");
        Directory.CreateDirectory(Path.Combine(folder, "Library", "System.Core"));
        foreach (string file in new[] { "larva.exe", "LLVM-C.dll", "System.Core.dll", "README.txt", "uninstall.exe", @"Library\System.Core\List.ant", @"Library\System.Core\String.ant" })
            File.WriteAllText(Path.Combine(folder, file), "0.7.0");
        File.WriteAllText(Path.Combine(folder, "Library", "System.Core", "notes.md"), "the user's");

        Assert.Null(Installer.Uninstall(folder, path: false, registry: false));
        Assert.Equal([Path.Combine(folder, "Library", "System.Core", "notes.md")], Directory.GetFiles(folder, "*", SearchOption.AllDirectories));

        // With nothing of the user's in it, the folder goes too.
        File.Delete(Path.Combine(folder, "Library", "System.Core", "notes.md"));
        Directory.Delete(Path.Combine(folder, "Library"), recursive: true);
        foreach (string file in new[] { "larva.exe", "libLLVMSharp.dll" })
            File.WriteAllText(Path.Combine(folder, file), "0.7.0");
        Assert.Null(Installer.Uninstall(folder, path: false, registry: false));
        Assert.False(Directory.Exists(folder));
    }
}

/// <summary>
/// <c>LarvaSetup.exe</c> as a program, in the ways that change nothing on this machine: its help, an option it does not
/// have, an uninstall where no larva is, a silent setup that carries no larva, and its own test of the file types (which
/// sends the registry to a file of the folder given).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SetupProgramTests
{
    private static string Setup => Path.Combine(AppContext.BaseDirectory, "LarvaSetup.exe");

    private static (int Code, string Output, string Error) Run(params string[] arguments)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the setup is Windows-only");
        Assert.True(File.Exists(Setup), $"the setup is built next to the tests: {Setup}");
        var start = new ProcessStartInfo(Setup) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(60_000), "the setup ends without a question");
        return (process.ExitCode, output, error.Result);
    }

    [Fact]
    public void Help_lists_the_three_ways_to_run_it_and_what_it_installs()
    {
        foreach (string option in new[] { "--help", "-h", "/?" })
        {
            var (code, output, error) = Run(option);
            Assert.Equal(0, code);
            Assert.Equal("", error);
            Assert.Contains($"Larva {Installer.Version} setup", output);
            Assert.Contains("LarvaSetup.exe [--dir <folder>] [--no-path] [--no-registry] [--no-hive] [--no-types]              the wizard", output);
            Assert.Contains("LarvaSetup.exe --silent [--dir <folder>] [--no-path] [--no-registry] [--no-hive] [--no-types]     no questions", output);
            Assert.Contains("LarvaSetup.exe --uninstall [--silent] [--dir <folder>] [--version <version>] [--no-path] [--no-registry]", output);
            Assert.Contains(@"%LOCALAPPDATA%\Programs\larva (or --dir)", output);
            Assert.Contains("larva versions", output);
        }
    }

    [Fact]
    public void An_option_it_does_not_have_is_refused_before_anything_is_done()
    {
        // `--dir` with no folder after it is not an option either.
        foreach (string[] arguments in new string[][] { ["--frobnicate"], ["--silent", "--no-path", "--Frobnicate"], ["--silent", "--dir"], ["--types-test"] })
        {
            var (code, output, error) = Run(arguments);
            Assert.True(code == 2, $"LarvaSetup {string.Join(" ", arguments)} exited {code}");
            Assert.Equal("", output);
            Assert.Equal($"LarvaSetup: unknown option `{arguments[^1]}` (--help lists them)", error.Trim());
        }
    }

    [Fact]
    public void A_silent_uninstall_where_no_larva_is_says_so_and_removes_nothing()
    {
        string folder = Path.Combine(Path.GetTempPath(), "larva-tests", "setup-nothing-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "mine");
        foreach (string[] options in new string[][] { ["--uninstall", "--silent"], ["/UNINSTALL", "/S"], ["/uninstall", "-s", "--no-path", "--no-registry"] })
        {
            var (code, output, error) = Run([.. options, "--dir", folder]);
            Assert.Equal(1, code);
            Assert.Equal("", output);
            Assert.Equal($"LarvaSetup: no larva in {folder}", error.Trim());
        }
        Assert.Equal("mine", File.ReadAllText(Path.Combine(folder, "notes.txt")));
        Directory.Delete(folder, recursive: true);
    }

    [Fact]
    public void A_silent_setup_that_carries_no_larva_installs_nothing()
    {
        Assert.SkipUnless(Installer.Payload() is null, "this setup carries a payload: installing it would touch the user's folders");
        string folder = Path.Combine(Path.GetTempPath(), "larva-tests", "setup-empty-" + Guid.NewGuid().ToString("N")[..8]);
        var (code, output, error) = Run("--silent", "--dir", folder, "--no-path", "--no-registry", "--no-hive", "--no-types");
        Assert.Equal(1, code);
        Assert.Equal($"Larva {Installer.Version} into {folder}", output.Trim());
        Assert.Contains("LarvaSetup: this setup carries no larva (build it with tools/build-installer.ps1)", error);
        Assert.Contains("Make sure Larva is not in use (an editor's language server, a build) and run the setup again.", error);
        Assert.False(Directory.Exists(folder));
    }

    /// <summary>The setup's own check of the file types, over a registry file in the folder given: what registering writes, and what is left once it is taken back.</summary>
    [Fact]
    public void Its_test_of_the_file_types_registers_and_takes_back_in_a_registry_of_its_own()
    {
        string folder = Path.Combine(Path.GetTempPath(), "larva-tests", "setup-types-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(folder, "icons"));
        foreach (string icon in new[] { "file-lva.ico", "file-bind.ico", "file-lvm.ico" })
            File.WriteAllText(Path.Combine(folder, "icons", icon), "icon");
        var (code, output, error) = Run("--types-test", folder);
        Assert.True(code == 0, error);
        string[] lines = output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        int removed = Array.IndexOf(lines, "removed:");
        Assert.Equal("registered:", lines[0]);
        Assert.True(removed > 0, output);
        string[] registered = lines[1..removed], left = lines[(removed + 1)..];
        Assert.Contains("  .lva = Larva.Library  offers Larva.Library", registered);
        Assert.Contains($"  Larva.Library = Larva library  icon \"{Path.Combine(folder, "icons", "file-lva.ico")}\",0", registered);
        Assert.Contains("  .bind = Other.Program  offers Larva.Binding", registered);
        Assert.Contains($"  lvm_auto_file =   icon \"{Path.Combine(folder, "icons", "file-lvm.ico")}\",0", registered);
        Assert.DoesNotContain(registered, l => l.Contains(".lvo") || l.Contains("Larva.Object"));
        // Taken back: the other program's extension as it was, the class Windows made without its lent icon, nothing of larva's.
        Assert.Equal(["  .bind = Other.Program", "  .lvm = lvm_auto_file", "  lvm_auto_file = "], left.Where(l => !l.StartsWith("  Other.Program", StringComparison.Ordinal)).ToArray());
        Assert.DoesNotContain(left, l => l.Contains("Larva."));
    }
}
