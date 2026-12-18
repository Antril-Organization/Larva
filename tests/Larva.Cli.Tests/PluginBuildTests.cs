using System.Diagnostics;

namespace Larva.Cli.Tests;

/// <summary>
/// Programs that load plugins, built and run end to end: what makes a program one (Assembly.Load or TryLoad, in its own
/// code or in a library it is built with), what a plugin and its program share (the libraries' statics, with their
/// initial values), and what links on the shared runtime (the math LLVM calls).
/// </summary>
public sealed class PluginBuildTests
{
    /// <summary>The library both use: a loader (the program never names Assembly itself) and statics with initial values.</summary>
    private const string Library = """
        import System.Reflection;

        into namespace Shared
        {
        	// Every type is described: a static member without a body has nothing to call.
        	public interface IMaker<T> { static Make() : T; }

        	public static class Loader
        	{
        		public:
        			Try(str path) : bool => Assembly.TryLoad(path) != null;
        	}

        	public class Settings
        	{
        		public:
        			static i32 Max = 100;
        			static i32 Low = -7;
        			static f64 Scale = 1.5;
        			static bool On = true;
        	}
        }
        """;

    private const string Plugin = """
        import System;
        import Shared;

        into namespace Mod
        {
        	public class Change
        	{
        		public:
        			new()
        			{
        				Console.WriteLine("plugin: " + Settings.Max + " " + Settings.Low + " " + Settings.Scale + " " + Settings.On);
        				Settings.Max = 150;
        			}
        	}
        }
        """;

    private const string Program = """
        import System;
        import System.Reflection;
        import Shared;

        Main(str[] args)
        {
        	Console.WriteLine("program: " + Settings.Max + " " + Settings.Low + " " + Settings.Scale + " " + Settings.On);
        	Console.WriteLine("loaded: " + Loader.Try(args[0]));
        	str name = "Mod" + ".Change";
        	if (Type.Find(name) is Type change)
        		Activator.CreateInstance(change);
        	Console.WriteLine("after: " + Settings.Max);
        	Console.WriteLine("math: " + Math.Floor(2.7) + " " + Math.Ceiling(2.1));
        }
        """;

    [Theory]
    [InlineData("llvm")]
    [InlineData("x64")]
    public void A_library_that_loads_plugins_makes_its_program_one_and_their_statics_keep_their_initial_values(string backend)
    {
        if (!OperatingSystem.IsWindows())
            return;
        var world = ProjectWorld.Shared;
        string folder = Path.Combine(world.World.Root, "plugins-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Shared.ant"), Library);
        world.In(folder).Ok("lib", "-o", "Shared.dll", "Shared.ant");

        string mod = Path.Combine(folder, "mod");
        Directory.CreateDirectory(mod);
        File.WriteAllText(Path.Combine(mod, "project.queen"), Queen("Mod", "plugin"));
        File.WriteAllText(Path.Combine(mod, "Mod.ant"), Plugin);
        Assert.Contains("a plugin", world.In(mod).Ok("build", "--backend", backend));

        string app = Path.Combine(folder, "app");
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "project.queen"), Queen("App", "exe"));
        File.WriteAllText(Path.Combine(app, "Program.ant"), Program);
        // Only the library names Assembly (TryLoad): the program is built to load plugins all the same, and Type.Find of a
        // computed name (every type described, Math's floor among them) links on the shared runtime.
        Assert.Contains("loads plugins", world.In(app).Ok("build", "--backend", backend));

        var (code, output) = Execute(Path.Combine(app, "bin", "App.exe"), Path.Combine(mod, "bin", "Mod.dll"));
        Assert.True(code == 0, $"App.exe exited {code}:\n{output}");
        Assert.Equal(
            ["program: 100 -7 1.5 true", "loaded: true", "plugin: 100 -7 1.5 true", "after: 150", "math: 2 3"],
            output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    [Fact]
    public void A_plugin_s_own_library_statics_keep_their_initial_values()
    {
        var world = ProjectWorld.Shared;
        string folder = Path.Combine(world.World.Root, "plugin-own-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "Shared.ant"), Library);
        world.In(folder).Ok("lib", "-o", "Shared.dll", "Shared.ant");
        // A library only the plugin is built with: the program has no cell for its statics, the plugin keeps its own.
        File.WriteAllText(Path.Combine(folder, "Own.ant"), "into namespace Own\n{\n\tpublic class Data\n\t{\n\t\tpublic:\n\t\t\tstatic i32 K = 42;\n\t\t\tstatic f64 F = -2.25;\n\t}\n}\n");
        world.In(folder).Ok("lib", "-o", "Own.dll", "Own.ant");

        string mod = Path.Combine(folder, "mod");
        Directory.CreateDirectory(mod);
        File.WriteAllText(Path.Combine(mod, "project.queen"), Queen("Mod", "plugin", "../Own.dll"));
        File.WriteAllText(Path.Combine(mod, "Mod.ant"), """
            import System;
            import System.Reflection;
            import Own;

            into namespace Mod
            {
                public class Change
                {
                    public:
                        new()
                        {
                            Console.WriteLine("own: " + Data.K + " " + Data.F);
                            if (typeof(Data).Assembly is Assembly assembly)
                                Console.WriteLine("origin: " + assembly.Name);
                        }
                }
            }
            """);
        bool native = OperatingSystem.IsWindows();
        world.In(mod).Ok(native ? ["build"] : ["build", "--check"]);

        string app = Path.Combine(folder, "app");
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "project.queen"), Queen("App", "exe"));
        File.WriteAllText(Path.Combine(app, "Program.ant"), Program.Replace(
            """str name = "Mod" + ".Change";""", """
            str own = "Own" + ".Data";
            if (Type.Find(own) is Type data)
                Console.WriteLine("found: " + data.FullName);
            i32 shared = 0;
            loop (Assembly assembly in Assembly.Loaded)
            {
                if (assembly.Name == "Shared")
                    shared += 1;
            }
            Console.WriteLine("shared assemblies: " + shared);
            str name = "Mod" + ".Change";
            """));
        world.In(app).Ok(native ? ["build"] : ["build", "--check"]);
        if (!native)
            return;

        var (code, output) = Execute(Path.Combine(app, "bin", "App.exe"), Path.Combine(mod, "bin", "Mod.dll"));
        Assert.True(code == 0, $"App.exe exited {code}:\n{output}");
        Assert.Contains("own: 42 -2.25", output);
        Assert.Contains("origin: Own", output);
        Assert.Contains("found: Own.Data", output);
        Assert.Contains("shared assemblies: 1", output);
    }

    [Fact]
    public void An_assembly_dependency_that_is_missing_or_native_says_which()
    {
        var world = ProjectWorld.Shared;
        string queen = world.Project("assemblies", """
            queen 1.0;

            chunk PROJ:
               name: App,
               type: exe,
               version: v1.0

            chunk DEPS:
               assembly: Missing.dll,
               assembly: Native.dll
            """, ("Program.ant", ProjectWorld.Program()));
        string folder = Path.GetDirectoryName(queen)!;
        File.WriteAllBytes(Path.Combine(folder, "Native.dll"), [(byte)'M', (byte)'Z', 0x90, 0, 3, 0, 0, 0]);
        string output = world.In(folder).Fails("build", "--check");
        Assert.Contains("`assembly`: `Missing.dll` not found", output);
        Assert.Contains("`assembly`: `Native.dll` is a native DLL, not a Larva library: build it with `larva lib`", output);
    }

    private static string Queen(string name, string type, params string[] more) =>
        $"queen 1.0;\n\nchunk PROJ:\n   name: {name},\n   type: {type},\n   version: v0.1\n\nchunk DEPS:\n   assembly: ../Shared.dll"
        + string.Concat(more.Select(m => $",\n   assembly: {m}")) + "\n";

    private static (int Code, string Output) Execute(string exe, params string[] arguments)
    {
        var start = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(exe)! };
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output + error.Result);
    }
}
