using Larva.IR;

namespace Larva.Build.Tests;

/// <summary>
/// A project file (<c>project.queen</c>) as a contract: every key of every chunk the project reader understands is
/// read into the project, and every problem that needs the disk or other projects (QN100 to QN110, QN130 to QN133,
/// QN140) or a value the profile rejects (QN124…) is reported with its exact message and position. Projects are made
/// in a temporary folder.
/// </summary>
public sealed class QueenProjectFormatTests : IDisposable
{
    private readonly string root = TestEnvironment.TempFolder("queen-project");

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string At(string relative) => Path.GetFullPath(Path.Combine(root, relative));

    private string Write(string relative, string text = "")
    {
        string path = At(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>A project whose file is <c>queen 1.0;</c> and <paramref name="body"/> (which starts at line 2), loaded.</summary>
    private (QueenProject? Project, List<QueenDiagnostic> Diagnostics) Load(string folder, string body, QueenEvaluator? evaluator = null, QueenPackageResolver? packages = null)
    {
        string file = Write($"{folder}/project.queen", "queen 1.0;\n" + body);
        var diagnostics = new List<QueenDiagnostic>();
        var project = QueenProject.Load(file, evaluator, diagnostics, packages);
        return (project, diagnostics);
    }

    /// <summary>The project loads and is told nothing.</summary>
    private QueenProject Loaded(string folder, string body, QueenEvaluator? evaluator = null, QueenPackageResolver? packages = null)
    {
        var (project, diagnostics) = Load(folder, body, evaluator, packages);
        Told.Exactly(diagnostics);
        return project!;
    }

    /// <summary>The project does not load: what it is told.</summary>
    private string[] Rejected(string folder, string body, QueenEvaluator? evaluator = null, QueenPackageResolver? packages = null)
    {
        var (project, diagnostics) = Load(folder, body, evaluator, packages);
        Assert.Null(project);
        Assert.Contains(diagnostics, d => d.IsError);
        return Told.Show(diagnostics);
    }

    private string Relative(string folder, string path) => Path.GetRelativePath(At(folder), path).Replace('\\', '/');

    private const string Library = "chunk PROJ:\n   type: library\nchunk BUILD:\n   stdlib: none\n";

    // ── PROJ ──

    [Fact]
    public void PROJ_says_what_the_project_is()
    {
        var project = Loaded("App", "chunk PROJ:\n   name: Geo.Shapes,\n   type: library,\n   version: v1.4.2,\n   author: Antril Organization,\n   description: Shapes and their areas\n");
        Assert.Equal("Geo.Shapes", project.Name);
        Assert.Equal(ProjectKind.Library, project.Kind);
        Assert.Equal([1u, 4u, 2u], project.Version!);
        Assert.Equal("Antril Organization", project.Author);
        Assert.Equal("Shapes and their areas", project.Description);
        Assert.Null(project.Command);
        Assert.Equal(At("App/project.queen"), project.File);
        Assert.Equal(At("App"), project.Folder);
        Assert.Equal("project", project.Profile!.Name);
        Assert.Same(project.Document.Named("PROJ").Single(), project.Document.Chunks[0]);
    }

    [Fact]
    public void PROJ_names_the_larva_it_is_built_with()
    {
        // The `larva` command reads it (it runs that version in the project); larva itself only accepts it.
        Loaded("Stable", "chunk PROJ:\n   larva: v0.9.0\n");
        Loaded("Plain", "chunk PROJ:\n   larva: 0.9.0\n");
        Loaded("Beta", "chunk PROJ:\n   larva: \"0.9.0-beta.1\"\n");
        Assert.NotEmpty(Rejected("Soon", "chunk PROJ:\n   larva: soon\n"));
    }

    [Fact]
    public void A_project_says_nothing_more_than_it_must()
    {
        var project = Loaded("Plain", "chunk PROJ:\n");
        // Its folder's name, a program, no version.
        Assert.Equal("Plain", project.Name);
        Assert.Equal(ProjectKind.Exe, project.Kind);
        Assert.Null(project.Version);
        Assert.Null(project.Author);
        Assert.Null(project.Description);
        Assert.Null(project.Command);
        // What a BUILD chunk would say by default (the borrow checker is off unless this machine or the project turns it on).
        Assert.Equal(GcConfig.Default, project.Gc);
        Assert.False(project.CustomGc);
        Assert.Null(project.GcCollector);
        Assert.Equal(ProjectBackend.Vm, project.Backend);
        Assert.Equal(ProjectTarget.Native, project.Target);
        Assert.Null(project.Platform);
        Assert.Equal(2, project.Optimization);
        Assert.Null(project.Cpu);
        Assert.Equal(ReflectionLevel.Layout, project.Reflection);
        Assert.Equal(BorrowCheckMode.Off, project.BorrowCheck);
        Assert.True(project.AllowUnsafe);
        Assert.Equal(GenericsMode.Shared, project.Generics);
        Assert.Null(project.Output);
        Assert.Null(project.DefaultAccess);
        Assert.Empty(project.Ignore);
        Assert.Empty(project.Dependencies);
        Assert.Empty(project.Libraries);
        Assert.Empty(project.NativeLibraries);
        Assert.Empty(project.Packages);
        Assert.Empty(project.Tools);
        Assert.Empty(project.CopiedFiles);
        Assert.Empty(project.Resources);
        Assert.Empty(project.Sources);
        // HIVE's defaults: the registry of projects that name none, signatures required, published compiled.
        Assert.Equal([HiveSettings.DefaultProvider], project.Hive.Providers);
        Assert.True(project.Hive.RequireSignatures);
        Assert.False(project.Hive.PublishSources);
        Assert.False(project.Hive.Private);
        Assert.Null(project.Hive.Package);
        Assert.Null(project.Hive.License);
        Assert.Null(project.Hive.SigningKey);
        Assert.Null(project.Hive.Cache);
    }

    [Theory]
    [InlineData("exe", ProjectKind.Exe)]
    [InlineData("library", ProjectKind.Library)]
    [InlineData("tool", ProjectKind.Tool)]
    [InlineData("plugin", ProjectKind.Plugin)]
    [InlineData("profile", ProjectKind.Profile)]
    public void PROJ_type_is_the_kind_of_project(string type, ProjectKind kind)
    {
        Assert.Equal(kind, Loaded("Kind", $"chunk PROJ:\n   type: {type}\n").Kind);
    }

    [Fact]
    public void A_name_is_written_as_any_single_value()
    {
        Assert.Equal("My App", Loaded("N1", "chunk PROJ:\n   name: My App\n").Name);
        Assert.Equal("v2", Loaded("N2", "chunk PROJ:\n   name: v2\n").Name);
        Assert.Equal("1.50", Loaded("N3", "chunk PROJ:\n   name: 1.50\n").Name);
        // Empty: the folder's.
        Assert.Equal("N4", Loaded("N4", "chunk PROJ:\n   name: \"\"\n").Name);
    }

    [Fact]
    public void A_version_is_written_with_v_or_as_a_plain_number()
    {
        Assert.Equal([2u, 0u, 0u, 7u], Loaded("V1", "chunk PROJ:\n   version: v2.0.0.7\n").Version!);
        Assert.Equal([1u, 2u], Loaded("V2", "chunk PROJ:\n   version: 1.2\n").Version!);
        Assert.Equal([3u], Loaded("V3", "chunk PROJ:\n   version: 3\n").Version!);
        Assert.Equal(["QN124 3:13 `version` is a version (`v1.0`, `v2.3.11`), not `latest`"], Rejected("V4", "chunk PROJ:\n   version: latest\n"));
        Assert.Equal(["QN124 3:13 `version` is a version (`v1.0`, `v2.3.11`), not `-1`"], Rejected("V5", "chunk PROJ:\n   version: -1\n"));
    }

    [Fact]
    public void A_tool_has_a_command_and_other_projects_none()
    {
        Assert.Equal("nest-db", Loaded("T1", "chunk PROJ:\n   name: Nest,\n   type: tool,\n   command: nest-db\n").Command);
        Assert.Equal("nest", Loaded("T2", "chunk PROJ:\n   name: Nest,\n   type: tool\n").Command);
        var (library, diagnostics) = Load("T3", "chunk PROJ:\n   name: Nest,\n   type: library,\n   command: nest\n");
        Told.Exactly(diagnostics, "QN126? 5:13 `command` is for when type == tool: here it does nothing");
        Assert.Null(library!.Command);
        Assert.Equal(["QN124 4:13 `command` is text that matches `^[a-z][a-z0-9-]{0,63}$`, not `Nest DB`"], Rejected("T4", "chunk PROJ:\n   type: tool,\n   command: Nest DB\n"));
    }

    [Fact]
    public void A_command_is_lower_case_letters_digits_and_dashes()
    {
        Assert.True(QueenProject.IsCommandName("nest"));
        Assert.True(QueenProject.IsCommandName("nest-db2"));
        Assert.True(QueenProject.IsCommandName("a"));
        Assert.True(QueenProject.IsCommandName(new string('a', 64)));
        Assert.False(QueenProject.IsCommandName(new string('a', 65)));
        Assert.False(QueenProject.IsCommandName(""));
        Assert.False(QueenProject.IsCommandName("Nest"));
        Assert.False(QueenProject.IsCommandName("2nest"));
        Assert.False(QueenProject.IsCommandName("-nest"));
        Assert.False(QueenProject.IsCommandName("nest_db"));
        Assert.False(QueenProject.IsCommandName("nest db"));
        Assert.False(QueenProject.IsCommandName("nést"));
    }

    [Fact]
    public void A_file_without_PROJ_is_not_a_project()
    {
        Assert.Equal(["QN120 1:1 a `project` file has a `chunk PROJ:`"], Rejected("NoProj", "chunk BUILD:\n   stdlib: none\n"));
    }

    [Fact]
    public void Chunks_the_reader_does_not_know_are_kept_for_tools()
    {
        var project = Loaded("Free", "chunk PROJ:\nchunk NOTES:\n   reviewed: true,\n   by: [ana, luis]\n");
        Assert.Equal("[ana, luis]", project.Document.Named("NOTES").Single()["by"]!.Value.Display);
    }

    [Fact]
    public void Keys_a_chunk_does_not_have_are_warned_of_and_do_nothing()
    {
        var (project, diagnostics) = Load("Unknown", "chunk PROJ:\n   colour: red\nchunk BUILD:\n   speed: fast\nchunk HIVE:\n   mirror: x\nchunk TOOLS:\n   other: Acme/X\n");
        Assert.NotNull(project);
        Assert.Equal(["QN121", "QN121", "QN121", "QN121"], diagnostics.Select(d => d.Code));
        Assert.All(diagnostics, d => Assert.False(d.IsError));
        Assert.Equal((3, 12), (diagnostics[0].Line, diagnostics[0].Column));
        Assert.StartsWith("`colour` is not a PROJ key (name, type, command, version, author, description, larva)", diagnostics[0].Message, StringComparison.Ordinal);
        Assert.Empty(project!.Tools);
    }

    // ── BUILD ──

    [Fact]
    public void BUILD_says_how_the_project_is_compiled()
    {
        var project = Loaded("Build", "chunk PROJ:\n   name: Build\nchunk BUILD:\n   gc: refcount,\n   backend: llvm,\n   target: linux-arm64,\n   optimization: 3,\n   cpu: x86-64-v3,\n   stdlib: ../Std,\n   output: out/build.bin,\n"
            + "   ignore: [drafts, \"old/*.ant\"],\n   reflection: full,\n   borrowcheck: warn,\n   unsafe: deny,\n   generics: specialize,\n   access.default: internal\n");
        Assert.Equal(GcConfig.RefCount, project.Gc);
        Assert.False(project.CustomGc);
        Assert.Equal(ProjectBackend.Llvm, project.Backend);
        Assert.Equal(ProjectTarget.Native, project.Target);
        Assert.Equal("linux-arm64", project.Platform);
        Assert.Equal(3, project.Optimization);
        Assert.Equal("x86-64-v3", project.Cpu);
        Assert.Equal(At("Std"), project.Stdlib);
        Assert.Equal(At("Build/out/build.bin"), project.Output);
        Assert.Equal(["drafts", "old/*.ant"], project.Ignore);
        Assert.Equal(ReflectionLevel.Full, project.Reflection);
        Assert.Equal(BorrowCheckMode.Warn, project.BorrowCheck);
        Assert.False(project.AllowUnsafe);
        Assert.Equal(GenericsMode.Specialize, project.Generics);
        Assert.Equal("internal", project.DefaultAccess);

        // What the compiler is given.
        var options = project.Compilation;
        Assert.Equal(GcConfig.RefCount, options.Gc);
        Assert.Equal(ReflectionLevel.Full, options.Reflection);
        Assert.Equal(BorrowCheckMode.Warn, options.BorrowCheck);
        Assert.Equal(GenericsMode.Specialize, options.Generics);
        Assert.True(options.Optimize);
        // `output` is where every build goes.
        Assert.Equal(At("Build/out/build.bin"), project.DefaultOutput(native: true));
        Assert.Equal(At("Build/out/build.bin"), project.DefaultOutput(native: false));
    }

    [Fact]
    public void BUILD_gc_is_one_of_the_collectors()
    {
        GcConfig Gc(string written) => Loaded("Gc", $"chunk PROJ:\nchunk BUILD:\n   gc: {written}\n").Gc;
        Assert.Equal(GcConfig.Default, Gc("default"));
        Assert.Equal(GcConfig.Default, Gc("tracing"));
        Assert.Equal(GcConfig.Manual, Gc("manual"));
        Assert.Equal(GcConfig.RefCount, Gc("refcount"));
        Assert.Equal(GcConfig.Arena, Gc("arena"));
        Assert.Equal(["QN124 4:8 `gc` is `default`, `tracing`, `manual`, `refcount`, `arena` or `custom`, not `generational`"], Rejected("Gc", "chunk PROJ:\nchunk BUILD:\n   gc: generational\n"));
    }

    [Fact]
    public void BUILD_gc_custom_names_the_projects_own_collector()
    {
        var project = Loaded("Custom", "chunk PROJ:\nchunk BUILD:\n   gc: custom,\n   gc.collector: MyApp.Memory.Collector\n");
        Assert.True(project.CustomGc);
        Assert.Equal("MyApp.Memory.Collector", project.GcCollector);
        // Compiled as with the default collector's barriers.
        Assert.Equal(GcConfig.Default, project.Gc);

        Assert.Equal(["QN125 3:1 gc == custom: BUILD needs `gc.collector` (a type of the program that implements `System.Runtime.IGarbageCollector`)"],
            Rejected("Custom", "chunk PROJ:\nchunk BUILD:\n   gc: custom\n"));
        var (plain, diagnostics) = Load("Custom", "chunk PROJ:\nchunk BUILD:\n   gc.collector: MyApp.Collector\n");
        Told.Exactly(diagnostics, "QN126? 4:18 `gc.collector` is for when gc == custom: here it does nothing");
        Assert.False(plain!.CustomGc);
        Assert.Equal(["QN124 5:18 `gc.collector` is a type of the program that implements `System.Runtime.IGarbageCollector`, not `my collector`"],
            Rejected("Custom", "chunk PROJ:\nchunk BUILD:\n   gc: custom,\n   gc.collector: my collector\n"));
    }

    [Fact]
    public void BUILD_backend_target_and_optimization()
    {
        QueenProject Build(string entry) => Loaded("Back", $"chunk PROJ:\nchunk BUILD:\n   {entry}\n");
        Assert.Equal(ProjectBackend.Vm, Build("backend: vm").Backend);
        Assert.Equal(ProjectBackend.Llvm, Build("backend: llvm").Backend);
        Assert.Equal(ProjectBackend.X64, Build("backend: x64").Backend);
        Assert.Equal(["QN124 4:13 `backend` is `vm`, `llvm` or `x64`, not `jit`"], Rejected("Back", "chunk PROJ:\nchunk BUILD:\n   backend: jit\n"));

        var native = Build("target: native");
        Assert.Equal((ProjectTarget.Native, null), (native.Target, native.Platform));
        var wasm = Build("target: wasm");
        Assert.Equal((ProjectTarget.Wasm, null), (wasm.Target, wasm.Platform));
        foreach (string platform in QueenProject.Platforms)
        {
            var cross = Build($"target: {platform}");
            Assert.Equal((ProjectTarget.Native, platform), (cross.Target, cross.Platform));
        }
        Assert.Equal(["windows-x64", "linux-x64", "linux-arm64", "macos-x64", "macos-arm64"], QueenProject.Platforms);
        Assert.Equal(["QN124 4:12 `target` is `native`, `wasm`, `windows-x64`, `linux-x64`, `linux-arm64`, `macos-x64` or `macos-arm64`, not `mars`"],
            Rejected("Back", "chunk PROJ:\nchunk BUILD:\n   target: mars\n"));

        Assert.Equal(0, Build("optimization: 0").Optimization);
        Assert.False(Build("optimization: 0").Compilation.Optimize);
        Assert.Equal(1, Build("optimization: 1").Optimization);
        Assert.True(Build("optimization: 1").Compilation.Optimize);
        Assert.Equal(["QN124 4:18 `optimization` is a whole number from 0 to 3, not `4`"], Rejected("Back", "chunk PROJ:\nchunk BUILD:\n   optimization: 4\n"));
        Assert.Equal(["QN124 4:18 `optimization` is a whole number from 0 to 3, not `fast`"], Rejected("Back", "chunk PROJ:\nchunk BUILD:\n   optimization: fast\n"));
        Assert.Equal(["QN124 4:18 `optimization` is a whole number from 0 to 3, not `1.5`"], Rejected("Back", "chunk PROJ:\nchunk BUILD:\n   optimization: 1.5\n"));
    }

    [Fact]
    public void BUILD_cpu_is_a_processor_name()
    {
        QueenProject Build(string entry) => Loaded("Cpu", $"chunk PROJ:\nchunk BUILD:\n   {entry}\n");
        Assert.Equal("generic", Build("cpu: generic").Cpu);
        Assert.Equal("native", Build("cpu: native").Cpu);
        Assert.Equal("znver3", Build("cpu: znver3").Cpu);
        Assert.Equal(["QN124 4:9 `cpu` is `generic`, `native`, `x86-64-v2`, `x86-64-v3` or `x86-64-v4`, or text that matches `^[A-Za-z0-9._-]+$`, not `two words`"],
            Rejected("Cpu", "chunk PROJ:\nchunk BUILD:\n   cpu: two words\n"));
    }

    [Fact]
    public void BUILD_reflection_borrowcheck_unsafe_generics_and_access()
    {
        QueenProject Build(string entry) => Loaded("Lang", $"chunk PROJ:\nchunk BUILD:\n   {entry}\n");
        Assert.Equal(ReflectionLevel.None, Build("reflection: none").Reflection);
        Assert.Equal(ReflectionLevel.Layout, Build("reflection: layout").Reflection);
        Assert.Equal(ReflectionLevel.Full, Build("reflection: full").Reflection);
        Assert.Equal(["QN124 4:16 `reflection` is `none`, `layout` or `full`, not `some`"], Rejected("Lang", "chunk PROJ:\nchunk BUILD:\n   reflection: some\n"));

        Assert.Equal(BorrowCheckMode.Enforce, Build("borrowcheck: enforce").BorrowCheck);
        Assert.Equal(BorrowCheckMode.Warn, Build("borrowcheck: warn").BorrowCheck);
        Assert.Equal(BorrowCheckMode.Off, Build("borrowcheck: off").BorrowCheck);
        Assert.Equal(["QN124 4:17 `borrowcheck` is `enforce`, `warn` or `off`, not `maybe`"], Rejected("Lang", "chunk PROJ:\nchunk BUILD:\n   borrowcheck: maybe\n"));

        Assert.True(Build("unsafe: allow").AllowUnsafe);
        Assert.False(Build("unsafe: deny").AllowUnsafe);
        Assert.Equal(["QN124 4:12 `unsafe` is `allow` or `deny`, not `true`"], Rejected("Lang", "chunk PROJ:\nchunk BUILD:\n   unsafe: true\n"));

        Assert.Equal(GenericsMode.Shared, Build("generics: shared").Generics);
        Assert.Equal(GenericsMode.Specialize, Build("generics: specialize").Generics);
        Assert.Equal(["QN124 4:14 `generics` is `shared` or `specialize`, not `erased`"], Rejected("Lang", "chunk PROJ:\nchunk BUILD:\n   generics: erased\n"));

        foreach (string access in new[] { "public", "private", "internal", "friendly", "inherited", "file" })
            Assert.Equal(access, Build($"access.default: {access}").DefaultAccess);
        Assert.Equal(["QN124 4:20 `access.default` is `public`, `private`, `internal`, `friendly`, `inherited` or `file`, not `secret`"],
            Rejected("Lang", "chunk PROJ:\nchunk BUILD:\n   access.default: secret\n"));
    }

    [Fact]
    public void BUILD_stdlib_output_and_ignore_are_paths_of_the_project()
    {
        var project = Loaded("Paths", "chunk PROJ:\nchunk BUILD:\n   stdlib: none,\n   ignore: drafts\n");
        Assert.Null(project.Stdlib);
        Assert.Equal(["drafts"], project.Ignore);
        string absolute = At("Elsewhere/Std").Replace('\\', '/');
        Assert.Equal(At("Elsewhere/Std"), Loaded("Paths", $"chunk PROJ:\nchunk BUILD:\n   stdlib: \"{absolute}\"\n").Stdlib);
        Assert.Equal(At("Paths/None"), Loaded("Paths", "chunk PROJ:\nchunk BUILD:\n   stdlib: \"None\"\n").Stdlib);
        Assert.Equal(["QN124 4:12 `stdlib` is `none`, or a path, not `[a, b]`"], Rejected("Paths", "chunk PROJ:\nchunk BUILD:\n   stdlib: [a, b]\n"));
        Assert.Equal(["QN124 4:12 `output` is a path, not `[a, b]`"], Rejected("Paths", "chunk PROJ:\nchunk BUILD:\n   output: [a, b]\n"));
    }

    [Fact]
    public void A_build_goes_to_bin_under_the_name_its_kind_and_target_give()
    {
        string Output(string proj, string build, bool native) =>
            Relative("Out", Loaded("Out", $"chunk PROJ:\n   name: Geo{proj}\nchunk BUILD:\n   stdlib: none{build}\n").DefaultOutput(native));
        string exe = OperatingSystem.IsWindows() ? "bin/Geo.exe" : "bin/Geo";
        Assert.Equal(exe, Output("", "", native: true));
        Assert.Equal("bin/Geo.lvo", Output("", "", native: false));
        Assert.Equal(exe, Output(",\n   type: tool", "", native: true));
        Assert.Equal("bin/Geo.lvo", Output(",\n   type: library", "", native: true));
        Assert.Equal("bin/Geo.dll", Output(",\n   type: plugin", "", native: true));
        Assert.Equal("bin/Geo.lvo", Output(",\n   type: plugin", "", native: false));
        Assert.Equal("bin/Geo.wasm", Output("", ",\n   target: wasm", native: true));
        Assert.Equal("bin/Geo.exe", Output("", ",\n   target: windows-x64", native: true));
        Assert.Equal("bin/Geo", Output("", ",\n   target: linux-x64", native: true));
        Assert.Equal("bin/Geo", Output("", ",\n   target: macos-arm64", native: true));
    }

    [Fact]
    public void A_project_knows_which_BUILD_keys_it_sets_itself()
    {
        var project = Loaded("Sets", "chunk PROJ:\nchunk BUILD:\n   gc: arena,\n   stdlib: none\n");
        Assert.True(project.Sets("gc"));
        Assert.True(project.Sets("stdlib"));
        Assert.False(project.Sets("backend"));
        Assert.False(project.Sets("borrowcheck"));
        // What it is built with: this machine's defaults, then its own entries as written.
        Assert.Equal([("borrowcheck", "off"), ("gc", "arena"), ("stdlib", "none")], project.EffectiveBuild().Select(s => (s.Key, s.Value)));
    }

    [Fact]
    public void The_frontend_is_told_the_access_the_borrows_and_the_files_that_may_not_be_unsafe()
    {
        Write("Safe/Main.ant");
        Write("Safe/Sub/Other.ant");
        var safe = Loaded("Safe", "chunk PROJ:\nchunk BUILD:\n   stdlib: none,\n   unsafe: deny,\n   borrowcheck: enforce,\n   access.default: file\n");
        var options = safe.FrontendOptions();
        Assert.True((bool)options["borrows"]!);
        Assert.Equal("file", (string)options["access"]!);
        Assert.False((bool)options["unsafe"]!);
        Assert.Equal([At("Safe/Main.ant"), At("Safe/Sub/Other.ant")], options["safe"]!.AsArray().Select(n => (string)n!));

        var plain = Loaded("Plain", "chunk PROJ:\nchunk BUILD:\n   stdlib: none\n");
        Assert.Equal("{\"borrows\":false}", plain.FrontendOptions().ToJsonString());
        // `unsafe: deny` with no source of its own denies nothing.
        var empty = Loaded("Empty", "chunk PROJ:\nchunk BUILD:\n   stdlib: none,\n   unsafe: deny,\n   borrowcheck: warn\n");
        Assert.Equal("{\"borrows\":true}", empty.FrontendOptions().ToJsonString());
    }

    [Fact]
    public void A_dependency_keeps_what_its_own_project_allows()
    {
        Write("Strict/Strict.ant");
        Write("Strict/project.queen", "queen 1.0;\nchunk PROJ:\n   type: library\nchunk BUILD:\n   stdlib: none,\n   unsafe: deny\n");
        Write("Loose/Loose.ant");
        Write("Loose/project.queen", "queen 1.0;\n" + Library);
        Write("App/Main.ant");
        var app = Loaded("App", "chunk PROJ:\nchunk BUILD:\n   stdlib: none\nchunk DEPS:\n   proj: ../Strict,\n   proj: ../Loose\n");
        Assert.Equal([At("Strict/Strict.ant")], app.SafeSources());
        // A project met twice is asked once.
        app.Dependencies.Add(app.Dependencies[0]);
        Assert.Equal([At("Strict/Strict.ant")], app.SafeSources());
    }

    // ── HIVE and TOOLS ──

    [Fact]
    public void HIVE_says_where_packages_come_from_and_how_the_project_is_published()
    {
        var project = Loaded("Hive", "chunk PROJ:\nchunk HIVE:\n   provider: ../registry,\n   provider: [antril.org/hive, \"https://mirror.example/hive\"],\n   package: Acme/Json.Net,\n   license: MIT,\n   publish: source,\n"
            + "   sign: keys/hive.key,\n   verify: hashes,\n   cache: .hive,\n   private: true\n");
        var hive = project.Hive;
        Assert.Equal(["../registry", "antril.org/hive", "https://mirror.example/hive"], hive.Providers);
        Assert.Equal("Acme/Json.Net", hive.Package!.Id);
        Assert.Null(hive.Package.Version);
        Assert.Equal((6, 13), (hive.Package.Line, hive.Package.Column));
        Assert.Equal("MIT", hive.License);
        Assert.True(hive.PublishSources);
        Assert.Equal(At("Hive/keys/hive.key"), hive.SigningKey);
        Assert.False(hive.RequireSignatures);
        Assert.Equal(At("Hive/.hive"), hive.Cache);
        Assert.True(hive.Private);
    }

    [Fact]
    public void HIVE_publish_verify_and_private_take_their_own_words()
    {
        HiveSettings Hive(string entry) => Loaded("HiveWords", $"chunk PROJ:\nchunk HIVE:\n   {entry}\n").Hive;
        Assert.False(Hive("publish: compiled").PublishSources);
        Assert.True(Hive("publish: source").PublishSources);
        Assert.True(Hive("verify: strict").RequireSignatures);
        Assert.False(Hive("verify: hashes").RequireSignatures);
        Assert.False(Hive("private: false").Private);
        Assert.True(Hive("private: true").Private);
        Assert.Equal(["QN124 4:13 `publish` is `compiled` or `source`, not `both`"], Rejected("HiveWords", "chunk PROJ:\nchunk HIVE:\n   publish: both\n"));
        Assert.Equal(["QN124 4:12 `verify` is `strict` or `hashes`, not `none`"], Rejected("HiveWords", "chunk PROJ:\nchunk HIVE:\n   verify: none\n"));
        Assert.Equal(["QN124 4:13 `private` is `true` or `false`, not `yes`"], Rejected("HiveWords", "chunk PROJ:\nchunk HIVE:\n   private: yes\n"));
    }

    [Fact]
    public void HIVE_package_is_a_name_without_a_version()
    {
        const string message = "`package` is `Author/Name` (no version: PROJ's `version` is the one published), not ";
        Assert.Equal([$"QN124 4:13 {message}`Acme/Json@1.2`"], Rejected("HivePackage", "chunk PROJ:\nchunk HIVE:\n   package: Acme/Json@1.2\n"));
        Assert.Equal([$"QN124 4:13 {message}`Json`"], Rejected("HivePackage", "chunk PROJ:\nchunk HIVE:\n   package: Json\n"));
        Assert.Equal([$"QN124 4:13 {message}`Acme/Json/Net`"], Rejected("HivePackage", "chunk PROJ:\nchunk HIVE:\n   package: Acme/Json/Net\n"));
        Assert.Equal([$"QN124 4:13 {message}`../Json`"], Rejected("HivePackage", "chunk PROJ:\nchunk HIVE:\n   package: ../Json\n"));
    }

    [Fact]
    public void TOOLS_names_the_tools_the_project_uses()
    {
        var project = Loaded("Tools", "chunk PROJ:\nchunk TOOLS:\n   tool: Acme/Nest@^1.2,\n   tool: [Acme/Lint, Acme/Fmt@>=2.0.1]\n");
        Assert.Equal(["Acme/Nest@^1.2", "Acme/Lint", "Acme/Fmt@>=2.0.1"], project.Tools.Select(t => t.ToString()));
        Assert.Equal([(4, 10), (5, 11), (5, 22)], project.Tools.Select(t => (t.Line, t.Column)));
        Assert.Equal(["QN104 5:22 `tool` is `Author/Name`, optionally with a version (`Author/Name@1.2`, `@^1.2`), not `nope`"],
            Rejected("Tools", "chunk PROJ:\nchunk TOOLS:\n   tool: Acme/Nest,\n   tool: [Acme/Lint, nope]\n"));
    }

    // ── DEPS ──

    [Fact]
    public void DEPS_names_projects_by_folder_or_by_file_under_any_key()
    {
        Write("Lib/Area.ant");
        Write("Lib/project.queen", "queen 1.0;\nchunk PROJ:\n   name: MathLib,\n   type: library\nchunk BUILD:\n   stdlib: none\n");
        Write("Other/Other.ant");
        Write("Other/project.queen", "queen 1.0;\n" + Library);
        Write("Profiles/project.queen", "queen 1.0;\nchunk PROJ:\n   type: profile\n");
        Write("App/Main.ant");
        var app = Loaded("App", "chunk PROJ:\nchunk BUILD:\n   stdlib: none\nchunk DEPS:\n   proj: ../Lib,\n   local: ../Other/project.queen,\n   Shapes: ../Lib/project.queen,\n   Again: ../Lib/,\n   proj: ../Profiles\n");
        // Each project once, however it is named.
        Assert.Equal(["MathLib", "Other", "Profiles"], app.Dependencies.Select(d => d.Name));
        Assert.Equal([ProjectKind.Library, ProjectKind.Library, ProjectKind.Profile], app.Dependencies.Select(d => d.Kind));
        // Compiled together: the dependencies' sources first.
        Assert.Equal(["Lib/Area.ant", "Other/Other.ant", "App/Main.ant"], app.AllSources().Select(s => Relative(".", s)));
        Assert.Equal(["Main.ant"], app.Sources.Select(s => Relative("App", s)));
    }

    [Fact]
    public void A_dependency_that_is_not_there_is_QN102()
    {
        Write("Objects/readme.txt");
        Assert.Equal([
                "QN102 6:10 `proj` names a `.queen` file or a folder with one, not `../Gone`",
                "QN102 7:12 dependency `Shapes`: no project at `../Gone/project.queen` (a .queen file, a folder with one, or compiled .lvo libraries)",
                "QN102 8:11 dependency `local`: no project at `../Objects` (a .queen file, a folder with one, or compiled .lvo libraries)",
            ],
            Rejected("App", "chunk PROJ:\nchunk BUILD:\n   stdlib: none\nchunk DEPS:\n   proj: ../Gone,\n   Shapes: ../Gone/project.queen,\n   local: ../Objects\n"));
    }

    [Fact]
    public void A_project_depends_on_libraries_not_on_programs()
    {
        Write("Program/project.queen", "queen 1.0;\nchunk PROJ:\n   name: Program\nchunk BUILD:\n   stdlib: none\n");
        Write("Nest/project.queen", "queen 1.0;\nchunk PROJ:\n   name: Nest,\n   type: tool\nchunk BUILD:\n   stdlib: none\n");
        Assert.Equal([
                "QN103 6:10 dependency `proj` is `type: exe`: a project depends on libraries (or profiles)",
                "QN103 7:10 dependency `Tool` is `type: tool`: a project depends on libraries (or profiles)",
            ],
            Rejected("App", "chunk PROJ:\nchunk BUILD:\n   stdlib: none\nchunk DEPS:\n   proj: ../Program,\n   Tool: ../Nest\n"));
    }

    [Fact]
    public void Projects_that_depend_on_each_other_are_QN100()
    {
        Write("B/project.queen", "queen 1.0;\n" + Library + "chunk DEPS:\n   proj: ../C\n");
        Write("C/project.queen", "queen 1.0;\n" + Library + "chunk DEPS:\n   proj: ../A\n");
        var (project, diagnostics) = Load("A", Library + "chunk DEPS:\n   proj: ../B\n");
        Assert.Null(project);
        Told.Exactly(diagnostics, "QN100 1:1 projects depend on each other in a cycle: project.queen -> project.queen -> project.queen -> project.queen");
        Assert.Equal(At("A/project.queen"), diagnostics[0].File);

        // On itself.
        Assert.Equal(["QN100 1:1 projects depend on each other in a cycle: project.queen -> project.queen"], Rejected("Self", Library + "chunk DEPS:\n   proj: .\n"));
    }

    [Fact]
    public void A_dependencys_problems_are_reported_in_its_own_file()
    {
        Write("Broken/project.queen", "queen 1.0;\nchunk PROJ:\n   type: library\nchunk BUILD:\n   gc: bogus\n");
        var (project, diagnostics) = Load("App", "chunk PROJ:\nchunk BUILD:\n   stdlib: none\nchunk DEPS:\n   proj: ../Broken\n");
        Assert.Null(project);
        Told.Exactly(diagnostics, "QN124 5:8 `gc` is `default`, `tracing`, `manual`, `refcount`, `arena` or `custom`, not `bogus`");
        Assert.Equal(At("Broken/project.queen"), diagnostics[0].File);
    }

    [Fact]
    public void DEPS_names_compiled_objects_assemblies_and_native_libraries()
    {
        Write("App/libs/Geo.lvo", "object");
        Write("App/libs/More.lvo", "object");
        Write("App/single/One.lvo", "object");
        Write("App/bindings/SDL3.lva", "assembly");
        File.WriteAllBytes(Write("App/bindings/Carrier.dll"), [.. "MZ"u8, .. new byte[100], .. ".lva\0\0\0\0"u8, .. new byte[50]]);
        Write("App/native/zlib.dll", "native code");
        Write("App/Main.ant");
        var app = Loaded("App", "chunk PROJ:\nchunk BUILD:\n   stdlib: none\nchunk DEPS:\n   larvaobj: libs,\n   larvaobj: single/One.lvo,\n   assembly: bindings/SDL3.lva,\n   assembly: bindings/Carrier.dll,\n"
            + "   lib: native/zlib.dll,\n   Geometry: libs,\n   local: single/One.lvo\n");
        // A compiled library under any other key too (`Name: path`, `local:`): linked, not compiled again. Each as written.
        Assert.Equal(["libs", "single/One.lvo", "bindings/SDL3.lva", "bindings/Carrier.dll", "libs", "single/One.lvo"], app.Libraries.Select(l => Relative("App", l)));
        Assert.Equal(["native/zlib.dll"], app.NativeLibraries.Select(l => Relative("App", l)));
        Assert.Empty(app.Dependencies);
        // Each once for the link.
        Assert.Equal(["libs", "single/One.lvo", "bindings/SDL3.lva", "bindings/Carrier.dll"], app.AllLibraries().Select(l => Relative("App", l)));
        Assert.Equal(["native/zlib.dll"], app.AllNativeLibraries().Select(l => Relative("App", l)));
    }

    [Fact]
    public void The_libraries_of_dependencies_are_linked_with_the_projects_each_once()
    {
        Write("Shared/objs/Core.lvo", "object");
        Write("Shared/native/zlib.dll", "native");
        Write("Lib/objs/Geo.lvo", "object");
        Write("Lib/native/png.dll", "native");
        Write("Lib/project.queen", "queen 1.0;\n" + Library + "chunk DEPS:\n   larvaobj: objs,\n   larvaobj: ../Shared/objs,\n   lib: native/png.dll,\n   lib: ../Shared/native/zlib.dll\n");
        Write("App/objs/App.lvo", "object");
        var app = Loaded("App", "chunk PROJ:\nchunk BUILD:\n   stdlib: none\nchunk DEPS:\n   proj: ../Lib,\n   larvaobj: ../Shared/objs,\n   larvaobj: objs,\n   lib: ../Shared/native/zlib.dll\n");
        // The dependencies' first, then the project's own that they did not bring.
        Assert.Equal(["Lib/objs", "Shared/objs", "App/objs"], app.AllLibraries().Select(l => Relative(".", l)));
        Assert.Equal(["Lib/native/png.dll", "Shared/native/zlib.dll"], app.AllNativeLibraries().Select(l => Relative(".", l)));
        Assert.Equal(["Shared/objs", "App/objs"], app.Libraries.Select(l => Relative(".", l)));
    }

    [Fact]
    public void DEPS_entries_that_do_not_name_what_their_key_says_are_reported()
    {
        Write("App/empty/readme.txt");
        Write("App/native.dll", "MZ and nothing of Larva's");
        Write("App/notes.txt");
        Write("App/libs/Geo.lvo", "object");
        Assert.Equal([
                "QN107 6:14 `larvaobj` names a `.lvo` file or a folder of them, not `empty`",
                "QN107 7:14 `larvaobj` names a `.lvo` file or a folder of them, not `gone/Geo.lvo`",
                "QN107 8:14 `larvaobj` names a `.lvo` file or a folder of them, not `notes.txt`",
                // Why, when it can tell: a native DLL (what a `type: library` project builds), or no file at all.
                "QN108 9:14 `assembly`: `native.dll` is a native DLL, not a Larva library: build it with `larva lib`, or name its project with `proj:` (a `type: library` project builds a DLL for other languages)",
                "QN108 10:14 `assembly`: `gone.lva` not found (a Larva library, `.dll` or `.lva`, as `larva lib` writes)",
                "QN108 11:14 `assembly` names a Larva library (`.dll` or `.lva`), not `notes.txt`",
                "QN106 12:9 native library `native/gone.dll` not found",
                "QN106 13:9 native library `libs` not found",
                // `proj` is a project, whatever else is there.
                "QN102 14:10 `proj` names a `.queen` file or a folder with one, not `libs`",
            ],
            Rejected("App", "chunk PROJ:\nchunk BUILD:\n   stdlib: none\nchunk DEPS:\n   larvaobj: empty,\n   larvaobj: gone/Geo.lvo,\n   larvaobj: notes.txt,\n   assembly: native.dll,\n   assembly: gone.lva,\n   assembly: notes.txt,\n"
                + "   lib: native/gone.dll,\n   lib: libs,\n   proj: libs\n"));
    }

    [Fact]
    public void A_Larva_library_is_a_lva_or_a_dll_that_carries_one()
    {
        Assert.True(QueenProject.IsAssembly("anything/at/all.lva"));
        Assert.True(QueenProject.IsAssembly("UPPER.LVA"));
        Assert.False(QueenProject.IsAssembly(At("gone.dll")));
        Assert.False(QueenProject.IsAssembly(Write("text.txt", "MZ .lva\0\0\0\0")));
        string carrier = Write("carrier.dll");
        File.WriteAllBytes(carrier, [.. "MZ"u8, .. new byte[500], .. ".lva\0\0\0\0"u8]);
        Assert.True(QueenProject.IsAssembly(carrier));
        // The section's name is in the first 1024 bytes; a native DLL has none; nor has a file that is not a PE image.
        File.WriteAllBytes(Write("late.dll"), [.. "MZ"u8, .. new byte[1024], .. ".lva\0\0\0\0"u8]);
        Assert.False(QueenProject.IsAssembly(At("late.dll")));
        Assert.False(QueenProject.IsAssembly(Write("native.dll", "MZ" + new string('x', 300))));
        File.WriteAllBytes(Write("notpe.dll"), [.. "ZM"u8, .. ".lva\0\0\0\0"u8]);
        Assert.False(QueenProject.IsAssembly(At("notpe.dll")));
        Assert.False(QueenProject.IsAssembly(Write("empty.dll")));
        Assert.False(QueenProject.IsAssembly(Write("tiny.dll", "MZ")));

        // A file another process holds: not one that can be read, so not a library (and not an exception).
        using (new FileStream(carrier, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.False(QueenProject.IsAssembly(carrier));
    }

    [Fact]
    public void Compiled_is_an_object_file_a_library_or_a_folder_of_objects()
    {
        Assert.True(QueenProject.IsCompiled(Write("c/Geo.lvo", "x")));
        Assert.True(QueenProject.IsCompiled(At("c")));
        Assert.True(QueenProject.IsCompiled(Write("c/Lib.lva", "x")));
        Assert.False(QueenProject.IsCompiled(Write("d/notes.txt", "x")));
        Assert.False(QueenProject.IsCompiled(At("d")));
        Assert.False(QueenProject.IsCompiled(At("gone.lvo")));
        Assert.False(QueenProject.IsCompiled(At("gone")));
    }

    // ── packages ──

    [Fact]
    public void DEPS_packages_are_references_for_Hive()
    {
        var (project, diagnostics) = Load("Pkg", "chunk PROJ:\nchunk BUILD:\n   stdlib: none\nchunk DEPS:\n   package: Acme/Json,\n   package: Acme/Xml@^1.2,\n   package:   Acme/Csv@>=2.0.1\n");
        // Without Hive: read, and skipped with a warning each.
        Told.Exactly(diagnostics,
            "QN105? 6:13 package `Acme/Json`: only tools that use Hive resolve packages; it is skipped",
            "QN105? 7:13 package `Acme/Xml@^1.2`: only tools that use Hive resolve packages; it is skipped",
            "QN105? 8:15 package `Acme/Csv@>=2.0.1`: only tools that use Hive resolve packages; it is skipped");
        Assert.Equal(["Acme/Json", "Acme/Xml@^1.2", "Acme/Csv@>=2.0.1"], project!.Packages.Select(p => p.ToString()));
        Assert.Empty(project.Dependencies);
    }

    [Fact]
    public void A_package_that_is_not_a_reference_is_QN104()
    {
        const string message = "`package` is `Author/Name`, optionally with a version (`Author/Name@1.2`, `@^1.2`, `@>=1.2`), not ";
        Assert.Equal([$"QN104 6:13 {message}`Json`", $"QN104 7:13 {message}`Acme/Json@latest`", $"QN104 8:13 {message}`Acme/../Json`", $"QN104 9:13 {message}`Acme/Json@`"],
            Rejected("BadPkg", "chunk PROJ:\nchunk BUILD:\n   stdlib: none\nchunk DEPS:\n   package: Json,\n   package: Acme/Json@latest,\n   package: Acme/../Json,\n   package: Acme/Json@\n"));
    }

    [Fact]
    public void What_Hive_resolves_a_package_to_becomes_a_dependency_a_library_or_a_native_library()
    {
        Write("Installed/Json/Json.ant");
        Write("Installed/Json/package.queen", "queen 1.0;\nchunk PROJ:\n   name: Json,\n   type: library\nchunk BUILD:\n   stdlib: none\n");
        // A package may be a program's project (a tool): it is not a dependency `DEPS` named a project by.
        Write("Installed/Tool/package.queen", "queen 1.0;\nchunk PROJ:\n   name: Tool,\n   type: tool\nchunk BUILD:\n   stdlib: none\n");
        Write("Installed/Objects/Geo.lvo", "object");
        Write("Installed/zlib.dll", "native");
        Write("App/Main.ant");
        var asked = new List<string>();
        QueenProject? asking = null;
        IReadOnlyList<string> Resolve(QueenProject project, IReadOnlyList<PackageReference> packages, List<QueenDiagnostic> diagnostics)
        {
            asking ??= project;
            asked.AddRange(packages.Select(p => $"{p} at {p.Line}:{p.Column}"));
            return [At("Installed/Json"), At("Installed/Tool/package.queen"), At("Installed/Objects"), At("Installed/zlib.dll"), At("Installed/gone"), At("Installed/Json/package.queen")];
        }
        var app = Loaded("App", "chunk PROJ:\nchunk BUILD:\n   stdlib: none\nchunk DEPS:\n   package: Acme/Json@^1.0,\n   package: Acme/Geo\n", packages: Resolve);
        Assert.Same(app, asking);
        Assert.Equal(["Acme/Json@^1.0 at 6:13", "Acme/Geo at 7:13"], asked);
        Assert.Equal(["Json", "Tool"], app.Dependencies.Select(d => d.Name));
        Assert.Equal([At("Installed/Objects")], app.Libraries);
        Assert.Equal([At("Installed/zlib.dll")], app.NativeLibraries);
        Assert.Equal(["Installed/Json/Json.ant", "App/Main.ant"], app.AllSources().Select(s => Relative(".", s)));
    }

    [Fact]
    public void A_resolvers_problems_keep_the_project_from_loading()
    {
        IReadOnlyList<string> Resolve(QueenProject project, IReadOnlyList<PackageReference> packages, List<QueenDiagnostic> diagnostics)
        {
            diagnostics.Add(new QueenDiagnostic("QN108", $"package {packages[0]} is not installed", project.File, packages[0].Line, packages[0].Column));
            return [];
        }
        Assert.Equal(["QN108 6:13 package Acme/Json is not installed"], Rejected("App", "chunk PROJ:\nchunk BUILD:\n   stdlib: none\nchunk DEPS:\n   package: Acme/Json\n", packages: Resolve));
    }

    // ── loading ──

    [Fact]
    public void A_file_that_is_not_there_is_QN101()
    {
        var diagnostics = new List<QueenDiagnostic>();
        Assert.Null(QueenProject.Load(At("Gone/project.queen"), null, diagnostics));
        var problem = Assert.Single(diagnostics);
        Assert.Equal(("QN101", 1, 1, At("Gone/project.queen")), (problem.Code, problem.Line, problem.Column, problem.File));
        Assert.StartsWith("cannot read the project: ", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_queen_file_that_is_not_project_queen_is_QN140()
    {
        string file = Write("App/app.queen", "queen 1.0;\nchunk PROJ:\n   name: App\n");
        var diagnostics = new List<QueenDiagnostic>();
        Assert.Null(QueenProject.Load(file, null, diagnostics));
        Told.Exactly(diagnostics, "QN140 1:1 `app.queen` is not a project file: a project is `project.queen` (rename it; `PROJ name` keeps the project's name)");
        // A package's project is one.
        diagnostics.Clear();
        var package = QueenProject.Load(Write("Pkg/package.queen", "queen 1.0;\nchunk PROJ:\n   type: library\n"), null, diagnostics);
        Told.Exactly(diagnostics);
        Assert.Equal("package", package!.Profile!.Name);
        Assert.Equal("project.queen", QueenProject.ProjectFile);
        Assert.Equal(".queen", QueenProject.Extension);
    }

    [Fact]
    public void A_file_that_is_not_queen_text_is_not_loaded()
    {
        var diagnostics = new List<QueenDiagnostic>();
        Assert.Null(QueenProject.Load(Write("Bad/project.queen", "chunk PROJ:\n   name: A\n"), null, diagnostics));
        Told.Exactly(diagnostics, "QN001 1:1 a .queen file starts with `queen <version>;` (as in `queen 1.0;`)");
        // Problems of the format keep it from loading, whatever else it says.
        Assert.Equal(["QN010 3:9 expected `:` after `name`"], Rejected("Bad2", "chunk PROJ:\n   name A\n"));
    }

    [Fact]
    public void A_buffer_not_saved_yet_is_read_as_its_file()
    {
        Write("Lib/project.queen", "queen 1.0;\n" + Library);
        string file = Write("App/project.queen", "queen 1.0;\nchunk PROJ:\n   name: Saved\n");
        var diagnostics = new List<QueenDiagnostic>();
        var project = QueenProject.LoadText(file, "queen 1.0;\nchunk PROJ:\n   name: Typed\nchunk BUILD:\n   stdlib: none\nchunk DEPS:\n   proj: ../Lib\n", diagnostics);
        Told.Exactly(diagnostics);
        Assert.Equal("Typed", project!.Name);
        // Its dependencies are read from disk.
        Assert.Equal(["Lib"], project.Dependencies.Select(d => d.Name));
        // A file that is not there yet.
        project = QueenProject.LoadText(At("New/project.queen"), "queen 1.0;\nchunk PROJ:\n", diagnostics);
        Assert.Equal("New", project!.Name);
        // The buffer is this call's only: the file is read from disk afterwards.
        Assert.Equal("Saved", QueenProject.Load(file, null, diagnostics)!.Name);
    }

    // ── $[…] ──

    [Fact]
    public void Expressions_need_a_frontend_to_run()
    {
        Assert.Equal([
                "QN110 3:13 `$[…]` needs a frontend to run (only `larva` evaluates it)",
                "QN110 4:14 `$[…]` needs a frontend to run (only `larva` evaluates it)",
                "QN110 6:13 `$[…]` needs a frontend to run (only `larva` evaluates it)",
                "QN110 6:21 `$[…]` needs a frontend to run (only `larva` evaluates it)",
            ],
            Rejected("Expr", "chunk PROJ:\n   name: Lib$[Suffix()],\n   version: v$[Major()].0\nchunk BUILD:\n   ignore: [$[A()], $[B()]]\n"));
    }

    [Fact]
    public void Expressions_are_evaluated_in_one_run_and_their_results_read_as_written_text()
    {
        Write("Expr/stdlib/readme.txt");
        var runs = new List<(string[] Sources, string? Stdlib, string File)>();
        string?[] Evaluate(IReadOnlyList<QueenExpression> expressions, string? stdlib, string file, List<QueenDiagnostic> diagnostics)
        {
            runs.Add(([.. expressions.Select(e => e.Source)], stdlib, file));
            return [.. expressions.Select(e => e.Source switch
            {
                "Suffix()" => "Core",
                "Major()" => "3",
                "Level()" => "1",
                "Kind()" => "library",
                "A()" => "drafts",
                "B()" => "old",
                _ => null,
            })];
        }
        var project = Loaded("Expr", "chunk PROJ:\n   name: Lib$[Suffix()],\n   type: $[Kind()],\n   version: v$[Major()].0,\n   author: $[Nobody()],\n   description: by $[Nobody()] and others\nchunk BUILD:\n   stdlib: stdlib,\n"
            + "   optimization: $[Level()],\n   ignore: [$[A()], x$[B()], plain]\n", Evaluate);
        var run = Assert.Single(runs);
        Assert.Equal(["Suffix()", "Kind()", "Major()", "Nobody()", "Nobody()", "Level()", "A()", "B()"], run.Sources);
        // The standard library the BUILD chunk names, when it is written as plain text.
        Assert.Equal(At("Expr/stdlib"), run.Stdlib);
        Assert.Equal(At("Expr/project.queen"), run.File);

        Assert.Equal("LibCore", project.Name);
        Assert.Equal(ProjectKind.Library, project.Kind);
        Assert.Equal([3u, 0u], project.Version!);
        Assert.Equal(1, project.Optimization);
        Assert.Equal(["drafts", "xold", "plain"], project.Ignore);
        // An expression that gives nothing is empty text; among text, nothing.
        Assert.Equal("", project.Author);
        Assert.Equal("by  and others", project.Description);
        // The document holds the results, each of the kind it reads as, where the expression was.
        var proj = project.Document.Named("PROJ").Single();
        Assert.Equal(new QueenIdentifier("LibCore", 3, 10), proj["name"]!.Value);
        Assert.Equal(new QueenIdentifier("library", 4, 10), proj["type"]!.Value);
        Assert.IsType<QueenVersion>(proj["version"]!.Value);
        Assert.Equal(new QueenNumber(1m, "1", 10, 18), project.Document.Named("BUILD").Single()["optimization"]!.Value);
    }

    [Fact]
    public void The_result_of_an_expression_is_checked_like_what_is_written()
    {
        string?[] Evaluate(IReadOnlyList<QueenExpression> expressions, string? stdlib, string file, List<QueenDiagnostic> diagnostics) => [.. expressions.Select(e => e.Source)];
        Assert.Equal(["QN124 5:18 `optimization` is a whole number from 0 to 3, not `9`"], Rejected("ExprBad", "chunk PROJ:\nchunk BUILD:\n   stdlib: none,\n   optimization: $[9]\n", Evaluate));
        Assert.Equal(["QN124 5:8 `gc` is `default`, `tracing`, `manual`, `refcount`, `arena` or `custom`, not `refcounted`"], Rejected("ExprBad", "chunk PROJ:\nchunk BUILD:\n   stdlib: none,\n   gc: ref$[counted]\n", Evaluate));
    }

    [Fact]
    public void An_evaluators_problems_keep_the_project_from_loading()
    {
        string?[] Evaluate(IReadOnlyList<QueenExpression> expressions, string? stdlib, string file, List<QueenDiagnostic> diagnostics)
        {
            foreach (var expression in expressions)
                diagnostics.Add(new QueenDiagnostic("QN111", $"`{expression.Source}` does not compile", file, expression.Line, expression.Column));
            return new string?[expressions.Count];
        }
        Assert.Equal(["QN111 3:10 `Broken(` does not compile"], Rejected("ExprFail", "chunk PROJ:\n   name: $[Broken(]\nchunk BUILD:\n   stdlib: none\n", Evaluate));
    }

    [Fact]
    public void Expressions_run_with_the_standard_library_the_project_names()
    {
        string? seen = "unset";
        string?[] Evaluate(IReadOnlyList<QueenExpression> expressions, string? stdlib, string file, List<QueenDiagnostic> diagnostics)
        {
            seen = stdlib;
            return [.. expressions.Select(_ => "x")];
        }
        Loaded("Std1", "chunk PROJ:\n   author: $[A()]\nchunk BUILD:\n   stdlib: none\n", Evaluate);
        Assert.Null(seen);
        Loaded("Std2", "chunk PROJ:\n   author: $[A()]\nchunk BUILD:\n   stdlib: ../Lib/Std\n", Evaluate);
        Assert.Equal(At("Lib/Std"), seen);

        // Not written as plain text (or not written): LARVA_STDLIB's.
        string? before = Environment.GetEnvironmentVariable("LARVA_STDLIB");
        try
        {
            Environment.SetEnvironmentVariable("LARVA_STDLIB", At("FromEnvironment"));
            var computed = Loaded("Std3", "chunk PROJ:\n   author: $[A()]\nchunk BUILD:\n   stdlib: ../$[Where()]\n", Evaluate);
            Assert.Equal(At("FromEnvironment"), seen);
            Assert.Equal(At("x"), computed.Stdlib);
            var silent = Loaded("Std4", "chunk PROJ:\n   author: $[A()]\n", Evaluate);
            Assert.Equal(At("FromEnvironment"), seen);
            // …which is also the project's when it names none.
            Assert.Equal(At("FromEnvironment"), silent.Stdlib);
            Environment.SetEnvironmentVariable("LARVA_STDLIB", null);
            Assert.Null(Loaded("Std4", "chunk PROJ:\n   author: $[A()]\n", Evaluate).Stdlib);
            Assert.Null(seen);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LARVA_STDLIB", before);
        }
    }

    // ── SOURCES ──

    [Fact]
    public void SOURCES_adds_files_leaves_files_out_and_may_turn_the_search_off()
    {
        Write("App/Main.ant");
        Write("App/Draft.ant");
        Write("App/sub/Deep.ant");
        Write("App/sub/notes.txt");
        Write("App/tests/Test.ant");
        Write("App/Nested/Inner.ant");
        Write("App/Nested/project.queen", "queen 1.0;\n" + Library);
        Write("App/.hidden/Secret.ant");
        Write("App/bin/Built.ant");
        Write("App/obj/Temp.ant");
        Write("App/node_modules/Dep.ant");
        Write("Shared/Util.ant");
        Write("Shared/More.ant");
        Write("Shared/data.txt");
        string[] Sources(string body) => [.. Loaded("App", "chunk PROJ:\nchunk BUILD:\n   stdlib: none\n" + body).Sources.Select(s => Relative(".", s))];

        // Every source under the folder: not hidden folders, build output, packages, or a folder with its own project.
        Assert.Equal(["App/Draft.ant", "App/Main.ant", "App/sub/Deep.ant", "App/tests/Test.ant"], Sources(""));
        Assert.Equal(["App/Main.ant", "App/sub/Deep.ant"], Sources("chunk SOURCES:\n   exclude: [Draft.ant, tests]\n"));
        Assert.Equal(["App/Main.ant", "App/tests/Test.ant"], Sources("chunk SOURCES:\n   exclude: \"*/Deep.ant\",\n   exclude: draft.ant\n"));
        Assert.Equal(["App/Draft.ant", "App/Main.ant"], Sources("chunk SOURCES:\n   exclude: \"**/*e*.ant\"\n"));
        // More files, also from outside (each once); what is not a source is not one.
        Assert.Equal(["App/Draft.ant", "App/Main.ant", "App/sub/Deep.ant", "App/tests/Test.ant", "Shared/More.ant", "Shared/Util.ant"],
            Sources("chunk SOURCES:\n   include: ../Shared,\n   include: [\"../Shared/*.ant\", Main.ant]\n"));
        // Only what `include` names.
        Assert.Equal(["Shared/Util.ant", "App/sub/Deep.ant"], Sources("chunk SOURCES:\n   scan: false,\n   include: ../Shared/Util.ant,\n   include: \"sub/**\"\n"));
        Assert.Empty(Sources("chunk SOURCES:\n   scan: false\n"));
        // `exclude` leaves out what `include` would add.
        Assert.Equal(["Shared/More.ant"], Sources("chunk SOURCES:\n   scan: false,\n   include: ../Shared,\n   exclude: ../Shared/Util.ant\n"));
    }

    [Fact]
    public void An_include_that_names_no_source_is_a_QN130_warning()
    {
        Write("App/Main.ant");
        Write("App/data/notes.txt");
        var (project, diagnostics) = Load("App", "chunk PROJ:\nchunk BUILD:\n   stdlib: none\nchunk SOURCES:\n   include: \"gone/*.ant\",\n   include: [data, Main.ant]\n");
        Told.Exactly(diagnostics,
            "QN130? 6:13 `include: gone/*.ant` names no source file (.ant)",
            "QN130? 7:14 `include: data` names no source file (.ant)");
        Assert.Equal(["Main.ant"], project!.Sources.Select(s => Relative("App", s)));
    }

    [Fact]
    public void A_source_is_a_file_of_an_installed_language()
    {
        Assert.Equal([".ant"], QueenProject.SourceExtensions);
        Assert.True(QueenProject.IsSource("a/Main.ant"));
        Assert.True(QueenProject.IsSource("MAIN.ANT"));
        Assert.False(QueenProject.IsSource("Main.ant.txt"));
        Assert.False(QueenProject.IsSource("ant"));
    }

    // ── FILES ──

    [Fact]
    public void FILES_copies_files_to_their_place_under_the_build()
    {
        Write("App/assets/app.cfg");
        Write("App/assets/img/logo.png");
        Write("App/readme.md");
        Write("Outside/licence.txt");
        var project = Loaded("App", "chunk PROJ:\nchunk BUILD:\n   stdlib: none\nchunk FILES:\n   copy: assets,\n   copy: [readme.md, \"assets/*.cfg\"],\n   copy: ../Outside/licence.txt\n");
        // A file keeps its place under the project; one from outside goes to the top; each target once.
        Assert.Equal([("App/assets/app.cfg", "assets/app.cfg"), ("App/assets/img/logo.png", "assets/img/logo.png"), ("App/readme.md", "readme.md"), ("Outside/licence.txt", "licence.txt")],
            project.CopiedFiles.Select(f => (Relative(".", f.Source), f.Target)));

        project = Loaded("App", "chunk PROJ:\nchunk BUILD:\n   stdlib: none\nchunk FILES:\n   into: data\\conf\\,\n   copy: readme.md,\n   copy: ../Outside\n");
        Assert.Equal(["data/conf/readme.md", "data/conf/licence.txt"], project.CopiedFiles.Select(f => f.Target));
    }

    [Fact]
    public void A_copy_that_names_no_file_is_a_QN130_warning()
    {
        Write("App/readme.md");
        var (project, diagnostics) = Load("App", "chunk PROJ:\nchunk BUILD:\n   stdlib: none\nchunk FILES:\n   copy: [gone.cfg, readme.md],\n   copy: \"none/**\"\n");
        Told.Exactly(diagnostics, "QN130? 6:11 `copy: gone.cfg` names no file", "QN130? 7:10 `copy: none/**` names no file");
        Assert.Equal(["readme.md"], project!.CopiedFiles.Select(f => f.Target));
    }

    [Theory]
    [InlineData("../out")]
    [InlineData("data/../../out")]
    [InlineData("\"/abs\"")]
    [InlineData("\"C:/abs\"")]
    [InlineData("\"C:abs\"")]
    [InlineData("\"\\\\\\\\server\\\\share\"")]
    [InlineData("..")]
    [InlineData("data/..")]
    public void FILES_into_stays_under_the_builds_folder(string into)
    {
        Write("App/readme.md");
        Assert.Equal(["QN131 6:10 `into` is a folder under the build's: it cannot climb out with `..` or be an absolute path"],
            Rejected("App", $"chunk PROJ:\nchunk BUILD:\n   stdlib: none\nchunk FILES:\n   into: {into},\n   copy: readme.md\n"));
    }

    // ── RESOURCES ──

    [Fact]
    public void RESOURCES_builds_files_in_by_their_path_or_under_a_name()
    {
        Write("App/images/logo.png");
        Write("App/images/icons/a.ico");
        Write("App/text/about.txt");
        Write("Outside/licence.txt");
        var project = Loaded("App", "chunk PROJ:\nchunk BUILD:\n   stdlib: none\nchunk RESOURCES:\n   embed: images,\n   embed: [\"text/*.txt\", ../Outside/licence.txt],\n   about: text/about.txt,\n   Logo: images/logo.png\n");
        // `embed`: named by its path under the project (its file name, from outside); `name: file`: by that name.
        Assert.Equal([("images/icons/a.ico", "App/images/icons/a.ico"), ("images/logo.png", "App/images/logo.png"), ("text/about.txt", "App/text/about.txt"), ("licence.txt", "Outside/licence.txt"), ("about", "App/text/about.txt"), ("Logo", "App/images/logo.png")],
            project.Resources.Select(r => (r.Name, Relative(".", r.File))));
    }

    [Fact]
    public void A_resource_that_names_no_file_or_more_than_one_or_a_name_twice_is_an_error()
    {
        Write("App/images/a.png");
        Write("App/images/b.png");
        Write("App/other/a.png");
        Assert.Equal([
                "QN130 6:11 `embed: gone.png` names no file",
                "QN130 7:10 `logo: gone/*.png` names no file",
                "QN132 8:11 a named resource (`icons: …`) is one file; `embed:` takes patterns",
                "QN133 10:11 two resources are named `images/a.png`",
                "QN133 12:9 two resources are named `One`",
                "QN132 13:9 a named resource (`two: …`) is one file; `embed:` takes patterns",
            ],
            Rejected("App", "chunk PROJ:\nchunk BUILD:\n   stdlib: none\nchunk RESOURCES:\n   embed: gone.png,\n   logo: \"gone/*.png\",\n   icons: images,\n   embed: images/a.png,\n   embed: \"images/a.*\",\n   One: images/a.png,\n   One: images/b.png,\n   two: images\n"));
    }

    [Fact]
    public void The_resources_of_dependencies_come_with_the_project_whose_own_names_win()
    {
        Write("Lib/data/unit.txt");
        Write("Lib/data/shared.txt", "the library's");
        Write("Lib/project.queen", "queen 1.0;\n" + Library + "chunk RESOURCES:\n   embed: data,\n   mark: data/unit.txt\n");
        Write("App/data/shared.txt", "the program's");
        var app = Loaded("App", "chunk PROJ:\nchunk BUILD:\n   stdlib: none\nchunk DEPS:\n   proj: ../Lib\nchunk RESOURCES:\n   embed: data/shared.txt\n");
        Assert.Equal([("data/shared.txt", "App/data/shared.txt"), ("data/unit.txt", "Lib/data/unit.txt"), ("mark", "Lib/data/unit.txt")], app.AllResources().Select(r => (r.Name, Relative(".", r.File))));
    }

    // ── patterns ──

    [Fact]
    public void A_pattern_names_a_file_a_folder_or_files_by_wildcards()
    {
        Write("P/a.txt");
        Write("P/b.md");
        Write("P/sub/c.txt");
        Write("P/sub/deep/d.txt");
        Write("P/sub/deep/e1.txt");
        Write("P/.git/config");
        Write("P/sub/.hidden.txt");
        Write("P/bin/out.txt");
        Write("P/sub/obj/tmp.txt");
        Write("P/node_modules/pkg/index.txt");
        string[] Expand(string pattern) => [.. QueenProject.Expand(At("P"), pattern).Select(f => Relative("P", f))];

        Assert.Equal(["a.txt"], Expand("a.txt"));
        Assert.Equal(["a.txt"], Expand("  .\\a.txt  "));
        // A folder: every file under it, sorted; not hidden files or folders, build output or packages.
        Assert.Equal(["a.txt", "b.md", "sub/c.txt", "sub/deep/d.txt", "sub/deep/e1.txt"], Expand("."));
        Assert.Equal(["sub/c.txt", "sub/deep/d.txt", "sub/deep/e1.txt"], Expand("sub"));
        // `*` and `?` stay within a folder; `**` crosses folders.
        Assert.Equal(["a.txt"], Expand("*.txt"));
        Assert.Equal(["a.txt", "b.md"], Expand("*"));
        Assert.Equal(["sub/c.txt"], Expand("sub/?.txt"));
        Assert.Equal(["sub/c.txt"], Expand("*/c.txt"));
        Assert.Equal(["a.txt", "sub/c.txt", "sub/deep/d.txt", "sub/deep/e1.txt"], Expand("**/*.txt"));
        Assert.Equal(["sub/deep/d.txt", "sub/deep/e1.txt"], Expand("sub/**/d*/*.txt"));
        Assert.Equal(["sub/c.txt", "sub/deep/d.txt", "sub/deep/e1.txt"], Expand("sub/**"));
        Assert.Equal(["sub/deep/d.txt"], Expand("**/?.TXT").Where(f => f.Contains("deep", StringComparison.Ordinal)));
        // Packages only when the pattern names them; a file named itself, whatever it is.
        Assert.Equal(["node_modules/pkg/index.txt"], Expand("node_modules/**"));
        Assert.Equal(["node_modules/pkg/index.txt"], Expand("node_modules"));
        Assert.Equal([".git/config"], Expand(".git/config"));
        Assert.Equal(["bin/out.txt"], Expand("bin/out.txt"));
        // Nothing: no pattern, nothing of that name, wildcards under a folder that is not there.
        Assert.Empty(Expand(""));
        Assert.Empty(Expand("   "));
        Assert.Empty(Expand("gone.txt"));
        Assert.Empty(Expand("gone/*.txt"));
        Assert.Empty(Expand("*.none"));
        // An absolute path is itself.
        Assert.Equal(["a.txt"], Expand(At("P/a.txt")));
    }

    // ── hostile files ──

    [Fact]
    public void A_path_with_a_NUL_character_is_a_diagnostic_not_an_exception()
    {
        foreach (string body in new[]
                 {
                     "chunk PROJ:\nchunk BUILD:\n   output: \"a\0b\"\n",
                     "chunk PROJ:\nchunk BUILD:\n   stdlib: \"a\0b\"\n",
                     "chunk PROJ:\nchunk DEPS:\n   proj: \"a\0b\"\n",
                     "chunk PROJ:\nchunk HIVE:\n   cache: \"a\0b\"\n",
                     "chunk PROJ:\nchunk SOURCES:\n   include: \"a\0b\"\n",
                 })
        {
            var (_, diagnostics) = Load("Hostile", body);
            Assert.NotNull(diagnostics);
        }
    }
}
