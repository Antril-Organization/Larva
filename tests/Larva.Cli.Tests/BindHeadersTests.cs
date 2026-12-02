namespace Larva.Cli.Tests;

/// <summary>
/// <c>larva bind</c> over headers that declare what cannot be bound, names that meet, and a native library that is the
/// project's own (a copy of one of Windows', only read): what is left out and why, what stops the binding, and what a
/// program that uses it is told.
/// </summary>
public sealed class BindHeadersTests
{
    private const string CrtHeader = "int printf(const char* format, ...);\nint puts(const char* s);\nstruct Pt { int x; int y; };\nstruct Pt make_pt(int x);\nint bad(union U u);\n__int128 big(void);\nint abs(int v);\n";

    private static string ProfileOf(string library, string header, string more = "") =>
        "import System.Bindings;\n\ninto namespace Bind\n{\n\tpublic class P : BindingProfile\n\t{\n\t\tpublic override Configure(BindingSettings settings)\n\t\t{\n"
        + $"\t\t\tsettings.Libraries.Add(\"{library}\");\n\t\t\tsettings.Headers.Add(\"{header}\");\n{more}\t\t}}\n\t}}\n}}\n";

    private static (string Folder, LarvaProcess Larva) Folder(params (string File, string Text)[] files)
    {
        var bench = new Bench("bind-headers");
        return (bench.Folder("here", files), bench.In("here"));
    }

    /// <summary>A copy of a small library of Windows' in the folder (read, never loaded): the project's own native library.</summary>
    private static void OwnLibrary(string folder, string relative)
    {
        string target = Path.Combine(folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), target);
    }

    [Fact]
    public void A_header_s_declarations_that_cannot_be_bound_are_skipped_each_with_its_reason()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var (folder, larva) = Folder(("crt.h", CrtHeader));
        string output = larva.Ok("bind", "msvcrt.dll", "crt.h", "-o", "Crt.dll", "--no-pp");
        Assert.Contains("larva: skipped printf: variadic", output);
        Assert.Contains("larva: skipped make_pt: result `struct Pt`: a struct by value (`struct Pt`)", output);
        Assert.Contains("larva: skipped bad: parameter `union U u`: a struct by value (`union U`)", output);
        Assert.Contains("larva: skipped big: result `__int128`: unknown type `__int128`", output);
        Assert.Contains("Crt.dll: Msvcrt with 2 function(s) of msvcrt.dll, 1 struct(s)", output);
        string shown = larva.Ok("show", "--lang", "hir", "--lib", "Crt.dll", "Bindings.Msvcrt");
        Assert.Contains("puts", shown);
        Assert.DoesNotContain("printf", shown);
        Assert.True(File.Exists(Path.Combine(folder, "Crt.dll")));
    }

    [Fact]
    public void A_profile_says_what_of_the_library_s_own_functions_is_left_out()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var (_, larva) = Folder(("crt.h", CrtHeader), ("crt.ant", ProfileOf("msvcrt.dll", "crt.h", "\t\t\tsettings.Class = \"Crt\";\n")));
        string dry = larva.Ok("bind", "--profile", "crt.ant", "--dry-run");
        // What the library exports and cannot be bound is named; what it does not export is only counted.
        Assert.Contains("larva: printf is left out: variadic", dry);
        Assert.DoesNotContain("larva: make_pt is left out", dry);
        Assert.Contains("declaration(s) of the headers that msvcrt.dll does not export, left out", dry);
        Assert.Contains("class Crt\n", dry.ReplaceLineEndings("\n"));
        Assert.Contains("puts(str? s) : i32", dry);
        Assert.Contains("abs(i32 v) : i32", dry);
        Assert.Contains("// 2 function(s), 1 struct(s), 0 enum(s), 0 constant(s); nothing written (--dry-run)", dry);
    }

    /// <summary>Two declarations that would be one name in the binding stop it: each pair is said, at the profile.</summary>
    [Fact]
    public void Names_that_meet_in_the_binding_are_errors_of_the_profile()
    {
        if (!OperatingSystem.IsWindows())
            return;
        const string header = "unsigned long GetFileVersionInfoSizeW(const unsigned short* name, unsigned long* handle);\n#define GetFileVersionInfoSizeW 7\nenum Thing { A, B };\nstruct Thing { int x; };\n";
        var (folder, larva) = Folder(("v.h", header), ("v.ant", ProfileOf("native/Ver.dll", "v.h")));
        OwnLibrary(folder, Path.Combine("native", "Ver.dll"));
        var (code, output) = larva.Run("bind", "--profile", "v.ant");
        Assert.Equal(1, code);
        string profile = Path.Combine(folder, "v.ant");
        Assert.Contains($"{profile}: error: the struct `Thing` and the enum `Thing` are both `Bindings.Thing`", output);
        Assert.Contains($"{profile}: error: `GetFileVersionInfoSizeW` and a constant (`GetFileVersionInfoSizeW`) are both `Bindings.Ver.GetFileVersionInfoSizeW`", output);
        Assert.False(File.Exists(Path.Combine(folder, "VerBindings.dll")));
    }

    /// <summary>A native library that is the project's (not the system's) has to travel with the program: the binding says how.</summary>
    [Fact]
    public void A_library_of_the_project_s_own_is_one_programs_must_take_with_them()
    {
        if (!OperatingSystem.IsWindows())
            return;
        const string header = "unsigned long GetFileVersionInfoSizeW(const unsigned short* name, unsigned long* handle);\n";
        var (folder, larva) = Folder(("v.h", header), ("v.ant", ProfileOf("native/Ver.dll", "v.h")),
            ("ver.bind", "library Ver.dll\nassembly Ver\nGetFileVersionInfoSizeW(u16* name, u32* handle) : u32\n"));
        OwnLibrary(folder, Path.Combine("native", "Ver.dll"));
        string output = larva.Ok("bind", "--profile", "v.ant");
        Assert.Contains($"{Path.Combine(folder, "VerBindings.dll")}: 1 function(s), 0 struct(s), 0 enum(s), 0 constant(s)", output);
        Assert.Contains("programs that use it load Ver.dll: a project copies it next to its program with `lib: native/Ver.dll` in its DEPS chunk", output);

        // A description whose assembly would have the native library's name gets one that cannot be taken for it.
        output = larva.Ok("bind", Path.Combine("native", "Ver.dll"), "ver.bind");
        Assert.Contains($"{Path.Combine(folder, "Ver.Bindings.dll")}: Ver with 1 function(s) of Ver.dll", output);
        Assert.False(File.Exists(Path.Combine(folder, "Ver.dll")));
    }

    [Fact]
    public void A_profile_in_no_installed_language_or_without_a_core_library_binds_nothing()
    {
        var (folder, larva) = Folder(("crt.h", CrtHeader), ("crt.ant", ProfileOf("msvcrt.dll", "crt.h")), ("crt.txt", "not a profile"));
        var (code, output) = larva.Run("bind", "--profile", "crt.txt");
        Assert.Equal(1, code);
        Assert.Contains("no installed language reads .txt files (installed: Antril (.ant))", output);
        (code, output) = larva.Run("bind", "--profile", "crt.ant", "--core", "nowhere");
        Assert.Equal(1, code);
        Assert.Equal("larva: System.Core not found (System.Core.dll next to larva, --core <library or folder>, or LARVA_CORE)", output.Trim());
        Assert.Empty(Directory.GetFiles(folder, "*.dll"));
    }
}
