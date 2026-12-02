namespace Larva.Cli.Tests;

/// <summary>
/// <c>larva bind</c> from the command line, over a library every Windows has (<c>kernel32.dll</c>, only read): a
/// description or a header made into a Larva library and into source, a binding decided by a profile class
/// (<c>--profile</c>), and what the command says of what it cannot use.
/// </summary>
public sealed class BindCommandTests
{
    private const string Description = "library kernel32.dll\nGetCurrentProcessId() : u32\nGetTickCount64() : u64\n";

    private const string Header = "typedef unsigned long DWORD;\n__declspec(dllimport) DWORD __stdcall GetCurrentProcessId(void);\n__declspec(dllimport) DWORD __stdcall NotThereAtAll(void);\n";

    private const string Profile = """
        import System.Bindings;

        into namespace Bind
        {
        	public class K32 : BindingProfile
        	{
        		public override Configure(BindingSettings settings)
        		{
        			settings.Libraries.Add("kernel32.dll");
        			settings.Headers.Add("api.h");
        			settings.Class = "Kernel";
        		}
        	}
        }

        """;

    /// <summary>A folder of a bench with a description and a header of two functions of the library; larva run there.</summary>
    private static (string Folder, LarvaProcess Larva) Folder(params (string File, string Text)[] more)
    {
        var bench = new Bench("bind");
        string folder = bench.Folder("here", [("api.bind", Description), ("api.h", Header), .. more]);
        return (folder, bench.In("here"));
    }

    [Fact]
    public void Bind_without_a_library_and_a_description_shows_its_usage()
    {
        var (_, larva) = Folder();
        foreach (string[] arguments in new string[][] { ["bind"], ["bind", "kernel32.dll"], ["bind", "a.dll", "b.bind", "c.bind"], ["bind", "--list"], ["bind", "--list", "a.dll", "b.dll"] })
        {
            var (code, output) = larva.Run(arguments);
            Assert.True(code == 2, $"larva {string.Join(" ", arguments)} exited {code}");
            Assert.Contains("larva bind <lib.dll|lib.so> <api.bind|api.h> [-o <Name.dll>]", output);
            Assert.Contains("larva bind --list <lib.dll|lib.so>", output);
        }
    }

    [Fact]
    public void A_description_becomes_a_library_named_after_its_class()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var (folder, larva) = Folder();
        // No -o: the assembly's name, next to where larva runs (never the native library's own name).
        string output = larva.Ok("bind", "kernel32.dll", "api.bind");
        Assert.Contains($"{Path.Combine(folder, "Kernel32Bindings.dll")}: Kernel32 with 2 function(s) of kernel32.dll", output);
        string shown = larva.Ok("show", "--lang", "hir", "--lib", "Kernel32Bindings.dll", "Bindings.Kernel32");
        Assert.Contains("static method GetCurrentProcessId() -> u32", shown);
        Assert.Contains("static method GetTickCount64() -> u64", shown);

        // A native library that is not found: said, and the entries are taken as they are.
        output = larva.Ok("bind", "Missing.dll", "api.bind", "-o", "M.dll");
        Assert.Contains("larva: Missing.dll not found: the entries are not checked against its exports", output);
        Assert.Contains("M.dll: Kernel32 with 2 function(s) of kernel32.dll", output);
    }

    [Fact]
    public void A_header_s_functions_the_library_does_not_export_are_left_out()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var (folder, larva) = Folder();
        string output = larva.Ok("bind", "kernel32.dll", "api.h", "-o", "H.dll", "--no-pp", "--class", "Kernel", "-I", ".", "--describe", "derived.bind");
        Assert.Contains("larva: 1 declared function(s) not exported by kernel32.dll, left out: NotThereAtAll", output);
        Assert.Contains("H.dll: Kernel with 1 function(s) of kernel32.dll", output);
        // The description written is the header's (every declaration); the library has what is exported.
        string derived = File.ReadAllText(Path.Combine(folder, "derived.bind"));
        Assert.Contains("GetCurrentProcessId() : u32", derived);
        Assert.Contains("NotThereAtAll() : u32", derived);
        string shown = larva.Ok("show", "--lang", "hir", "--lib", "H.dll", "Bindings.Kernel");
        Assert.Contains("static method GetCurrentProcessId() -> u32", shown);
        Assert.DoesNotContain("NotThereAtAll", shown);
    }

    [Fact]
    public void Source_writes_the_binding_in_the_language_of_the_file()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var (folder, larva) = Folder();
        string output = larva.Ok("bind", "kernel32.dll", "api.bind", "-o", "S.dll", "--source", "K.ant");
        Assert.Contains("K.ant: Antril source", output);
        string source = File.ReadAllText(Path.Combine(folder, "K.ant"));
        Assert.Contains("public static class Kernel32", source);
        Assert.Contains("[Import(\"kernel32.dll\")]", source);
        Assert.Contains("GetTickCount64() : u64;", source);

        // A file no installed language writes: nothing is made.
        var (code, wrong) = larva.Run("bind", "kernel32.dll", "api.bind", "-o", "T.dll", "--source", "K.txt");
        Assert.Equal(1, code);
        Assert.Contains("larva: K.txt: no installed language writes .txt files (installed: Antril (.ant))", wrong);
        Assert.False(File.Exists(Path.Combine(folder, "T.dll")));
    }

    [Fact]
    public void A_description_or_a_library_that_cannot_be_read_is_an_error_of_one_line()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var (folder, larva) = Folder(("bad.bind", "library kernel32.dll\nthis is not ( a declaration\n"));
        var (code, output) = larva.Run("bind", "kernel32.dll", "bad.bind", "-o", "B.dll");
        Assert.Equal(1, code);
        Assert.Equal("larva: line 2: missing `)`", output.Trim());
        (code, output) = larva.Run("bind", "kernel32.dll", "nothing.bind", "-o", "B.dll");
        Assert.Equal(1, code);
        Assert.StartsWith("larva: Could not find file", output);
        Assert.False(File.Exists(Path.Combine(folder, "B.dll")));
        (code, output) = larva.Run("bind", "--list", "nowhere.dll");
        Assert.Equal(1, code);
        Assert.StartsWith("larva: Could not find file", output);
    }

    [Fact]
    public void Bind_makes_the_folder_of_its_output()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var (folder, larva) = Folder();
        larva.Ok("bind", "kernel32.dll", "api.bind", "-o", Path.Combine("out", "K.dll"));
        Assert.True(File.Exists(Path.Combine(folder, "out", "K.dll")));
    }

    [Fact]
    public void A_profile_class_decides_the_binding()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var (folder, larva) = Folder(("k32.ant", Profile.ReplaceLineEndings("\n")));
        // --dry-run: what would be bound (with the steps' times), nothing written.
        string dry = larva.Ok("bind", "--profile", "k32.ant", "--dry-run", "--timings");
        Assert.Contains("  configure: ", dry);
        Assert.Contains("  headers read: ", dry);
        Assert.Contains("larva: 1 declaration(s) of the headers that kernel32.dll does not export, left out", dry);
        Assert.Contains("class Kernel\n", dry.ReplaceLineEndings("\n"));
        Assert.Contains("GetCurrentProcessId() : u32", dry);
        Assert.Contains("// 1 function(s), 0 struct(s), 0 enum(s), 0 constant(s); nothing written (--dry-run)", dry);
        Assert.False(File.Exists(Path.Combine(folder, "KernelBindings.dll")));

        // Written: the library named after the class the profile chose, and its source when asked.
        string output = larva.Ok("bind", "--profile", "k32.ant", "--source", "src");
        Assert.Contains($"{Path.Combine(folder, "KernelBindings.dll")}: 1 function(s), 0 struct(s), 0 enum(s), 0 constant(s)", output);
        Assert.Contains($"{Path.Combine(folder, "src")}: 1 Antril file(s)", output);
        Assert.Contains("public static class Kernel", File.ReadAllText(Path.Combine(folder, "src", "Kernel.ant")));

        // Never with the native library's own name.
        var (code, refused) = larva.Run("bind", "--profile", "k32.ant", "-o", "kernel32.dll");
        Assert.Equal(1, code);
        Assert.Contains("larva: kernel32.dll: the bindings would have the native library's name", refused);
        Assert.False(File.Exists(Path.Combine(folder, "kernel32.dll")));
    }

    [Fact]
    public void A_profile_that_cannot_be_used_says_why()
    {
        const string header = "import System.Bindings;\ninto namespace Bind { ";
        var (folder, larva) = Folder(
            ("none.ant", header + "public class Plain { } }\n"),
            ("two.ant", header + "public class One : BindingProfile { } public class Two : BindingProfile { } }\n"),
            ("hidden.ant", header + "class Hidden : BindingProfile { } }\n"),
            ("broken.ant", header + "public class One : Nothing { } }\n"));
        var cases = new (string[] Arguments, string Message)[]
        {
            (["nothing.ant"], $"larva: {Path.Combine(folder, "nothing.ant")} not found"),
            (["none.ant"], "larva: none.ant has no class that is an IBindingProfile (derive one from System.Bindings.BindingProfile)"),
            (["two.ant"], "larva: two.ant has 2 profiles (Bind.One, Bind.Two): name one with --class"),
            (["two.ant", "--class", "Three"], "larva: two.ant has no class that is an IBindingProfile named Three (derive one from System.Bindings.BindingProfile)"),
            (["hidden.ant"], "larva: the profile Bind.Hidden is not public: larva makes it from outside its library"),
            (["broken.ant"], "broken.ant(2,"),
            (["two.ant", "--class", "Bind.Two"], "larva: no native library (the profile's `Libraries`, or a .dll/.so on the command line)"),
        };
        foreach (var (arguments, message) in cases)
        {
            var (code, output) = larva.Run(["bind", "--profile", .. arguments]);
            Assert.True(code == 1, $"larva bind --profile {string.Join(" ", arguments)} exited {code}: {output}");
            Assert.Contains(message, output);
        }
        Assert.Empty(Directory.GetFiles(folder, "*.dll"));
    }
}
