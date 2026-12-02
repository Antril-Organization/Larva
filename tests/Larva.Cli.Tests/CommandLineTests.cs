namespace Larva.Cli.Tests;

/// <summary>
/// The command line itself: its version and usage, the commands over modules and objects given files that are not
/// theirs, and what <c>config</c>, <c>run</c> and <c>queen</c> say when they are not given what they need.
/// </summary>
public sealed class CommandLineTests
{
    private const string UsageStart = "usage: larva new  [<template> [<Name>] [--lang <language>] [-o <folder>]]";

    [Fact]
    public void Version_is_one_line()
    {
        var larva = new Bench("version").In(".");
        string version = larva.Ok("--version");
        Assert.Matches(@"^larva \d+\.\d+\.\d+\S*\r?\n$", version);
        Assert.Equal(version, larva.Ok("version"));
    }

    [Fact]
    public void Nothing_or_a_word_that_is_no_command_shows_the_usage()
    {
        var larva = new Bench("usage").In(".");
        foreach (string[] arguments in new string[][] { [], ["frobnicate"], ["dis"], ["lib"], ["link", "a.lvo"], ["link", "-o", "out.lvm"], ["native", "-o", "out.obj", "--exe"] })
        {
            var (code, output) = larva.Run(arguments);
            Assert.True(code == 2, $"larva {string.Join(" ", arguments)} exited {code}");
            Assert.StartsWith(UsageStart, output);
            Assert.Contains("larva lsp    [--core <dir>]", output);
        }
    }

    [Fact]
    public void A_module_or_an_object_that_cannot_be_read_is_an_error_of_one_line()
    {
        var bench = new Bench("modules");
        string folder = bench.Folder("here", ("junk.lvm", "junk"), ("junk.lvo", "junk"));
        var larva = bench.In("here");
        var cases = new (string[] Arguments, string Message)[]
        {
            (["dis", "missing.lvm"], "larva: missing.lvm: Could not find file"),
            (["dis", "junk.lvm"], "larva: junk.lvm: not a Larva module (missing LRVA header)"),
            (["run", "junk.lvm", "--gc-stress", "1"], "larva: junk.lvm: not a Larva module (missing LRVA header)"),
            (["link", "-o", "out.lvm", "missing.lvo"], "larva: missing.lvo: Could not find file"),
            (["link", "-o", "out.lvm", "--entry", "start", "--library", "junk.lvo"], "larva: junk.lvo: not a Larva object (missing LRVO header)"),
            (["native", "-o", "out.obj", "--exe", "--backend", "x64", "--emit", "asm", "--no-bce", "--polly", "--polly-opt", "opt", "--polly-plugin", "p", "-O1", "junk.lvo"],
                "larva: junk.lvo: not a Larva object (missing LRVO header)"),
        };
        foreach (var (arguments, message) in cases)
        {
            var (code, output) = larva.Run(arguments);
            Assert.True(code == 1, $"larva {string.Join(" ", arguments)} exited {code}: {output}");
            Assert.Contains(message, output);
            Assert.Single(output.Trim().ReplaceLineEndings("\n").Split('\n'));
        }
        Assert.Equal(["junk.lvm", "junk.lvo"], Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Config_refuses_what_is_not_a_setting_or_not_a_value_of_it()
    {
        var bench = new Bench("config");
        var larva = bench.In(".");
        const string settings = "(gc, backend, target, optimization, cpu, reflection, borrowcheck, unsafe, generics, access.default, hive.provider, languages.provider, languages.trust)";
        string before = File.ReadAllText(bench.Config);

        var (code, output) = larva.Run("config", "nonsense");
        Assert.Equal(1, code);
        Assert.Contains($"larva config: `nonsense` is not a setting with a default {settings}", output);
        (code, output) = larva.Run("config", "--unset", "nonsense");
        Assert.Equal(1, code);
        Assert.Contains($"larva config: `nonsense` is not a setting with a default {settings}", output);
        (code, output) = larva.Run("config", "optimization", "9");
        Assert.Equal(1, code);
        Assert.Contains("larva config: `optimization` is a whole number from 0 to 3", output);
        (code, output) = larva.Run("config", "optimization", "1", "2");
        Assert.Equal(2, code);
        Assert.Contains("usage: larva config [--reset] [<key> [<value>] | --unset <key>]", output);
        Assert.Equal(before, File.ReadAllText(bench.Config));

        // A setting without a value here shows as `-`.
        Assert.Equal("-", larva.Ok("config", "optimization").Trim());
    }

    [Fact]
    public void Config_reset_starts_a_new_settings_file()
    {
        var bench = new Bench("config-reset");
        var larva = bench.In(".");
        larva.Ok("config", "optimization", "1");
        Assert.Equal("1", larva.Ok("config", "optimization").Trim());

        // A settings file that is not one is not read as if it were, nor written over: the built-in defaults apply.
        File.WriteAllText(bench.Config, "{ not json");
        var (code, output) = larva.Run("config", "optimization", "2");
        Assert.Equal(1, code);
        Assert.StartsWith("larva: ", output);
        Assert.Contains("larva config: the settings file is not written over (fix it, or `larva config --reset` to start a new one)", output);
        Assert.Equal("{ not json", File.ReadAllText(bench.Config));
        (code, output) = larva.Run("config");
        Assert.Equal(1, code);
        Assert.Contains("larva config: the built-in defaults apply (fix the file, or `larva config --reset` to start a new one)", output);

        // --reset replaces it with a new one, in which nothing is set.
        Assert.Contains($"# {bench.Config}: a new settings file", larva.Ok("config", "--reset"));
        Assert.Equal("-", larva.Ok("config", "optimization").Trim());
        Assert.Equal("-", larva.Ok("config", "languages.trust").Trim());
        File.WriteAllText(bench.Config, "{ not json");
        Assert.Contains("optimization: 2", larva.Ok("config", "--reset", "optimization", "2"));
        Assert.Equal("2", larva.Ok("config", "optimization").Trim());
    }

    [Fact]
    public void Run_says_what_is_not_a_project_and_passes_the_program_its_arguments()
    {
        var world = ProjectWorld.Shared;
        string queen = world.Project("echo", "queen 1.0;\n\nchunk PROJ:\n   name: echo,\n   type: exe\n",
            ("Program.ant", "import System;\nimport System.Collections;\n\nMain() : i32\n{\n    List<str> words = Environment.GetCommandLineArgs();\n    loop (str w in words)\n        Console.WriteLine(\"[\" + w + \"]\");\n    return words.Count;\n}\n"));
        string folder = Path.GetDirectoryName(queen)!;
        var elsewhere = world.In(world.World.Root);

        var (code, output) = elsewhere.Run("run", "one", "two");
        Assert.Equal(2, code);
        Assert.StartsWith("usage: larva run [<project.queen|folder>] [--rebuild] [build options] [-- <program arguments>...]", output);
        (code, output) = elsewhere.Run("run", "nowhere");
        Assert.Equal(1, code);
        Assert.Contains("larva run: nowhere is not a project (a .queen file, or a folder with one)", output);

        // The project named by its folder; what follows `--` is the program's, and its exit code is larva's.
        (code, output) = elsewhere.Run("run", folder, "--", "a b", "--rebuild");
        Assert.Equal(2, code);
        Assert.Contains("[a b]", output);
        Assert.Contains("[--rebuild]", output);

        // A project file with errors: they are shown, nothing runs.
        File.WriteAllText(queen, "queen 1.0;\n\nchunk PROJ:\n   name: echo,\n   type: nonsense\n");
        (code, output) = elsewhere.Run("run", queen);
        Assert.Equal(1, code);
        Assert.Contains("project.queen(5,10): error QN124", output);
        Assert.DoesNotContain("[", output.Replace(folder, ""));
    }

    [Fact]
    public void Queen_says_what_it_needs_and_what_is_not_there()
    {
        var bench = new Bench("queen-errors");
        var larva = bench.In(".");
        foreach (string[] arguments in new string[][] { ["queen"], ["queen", "frobnicate", "x.queen"], ["queen", "pack"], ["queen", "unpack"], ["queen", "new"] })
        {
            var (usageCode, usage) = larva.Run(arguments);
            Assert.True(usageCode == 2, $"larva {string.Join(" ", arguments)} exited {usageCode}");
            Assert.StartsWith("usage: larva queen read <file.queen|file.qbin>", usage);
        }
        // read answers in JSON even for a file that is not there; the others on one line.
        var (code, output) = larva.Run("queen", "read", "nothing.queen");
        Assert.Equal(1, code);
        Assert.Contains("\"code\": \"QN101\"", output);
        Assert.Contains("\"profile\": null", output);
        (code, output) = larva.Run("queen", "unpack", "nothing.qbin");
        Assert.Equal(1, code);
        Assert.Contains("nothing.qbin(1,1): error QN101: `nothing.qbin` is not there", output);
        (code, output) = larva.Run("queen", "pack", "nothing.queen");
        Assert.Equal(1, code);
        Assert.Contains("error QN101: `nothing.queen` is not there", output);
    }
}
