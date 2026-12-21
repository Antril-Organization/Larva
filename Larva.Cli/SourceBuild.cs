using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Larva.Driver;
using Larva.Hir;
using H = Larva.Hir;
using Larva.Hir.Encoding;
using Larva.Hir.Linking;
using Larva.Hir.Lowering;
using Larva.IR;
using Larva.IR.Linking;

/// <summary>
/// Source in an installed language to Larva HIR assemblies and executables (the language's pack compiles the source to
/// HIR; larva links, lowers and compiles the rest):
/// <list type="bullet">
/// <item><c>larva lib -o Name.dll files…</c>: a library, compiled once and referenced as metadata.</item>
/// <item><c>larva build -o app.exe files…</c>: a program against System.Core (precompiled into the cache the first
/// time, again only when its source or the compiler changes), linked with it, lowered, compiled to native code.</item>
/// </list>
/// </summary>
internal static class SourceBuild
{
    /// <summary>The core library's assembly name (its origin in a linked program).</summary>
    private const string CoreAssemblyName = "System.Core";

    private sealed class Timings
    {
        private readonly Stopwatch watch = Stopwatch.StartNew();
        private readonly List<(string Phase, long Ms)> phases = [];
        private long last;

        public void Mark(string phase)
        {
            long now = watch.ElapsedMilliseconds;
            phases.Add((phase, now - last));
            last = now;
        }

        public override string ToString() =>
            string.Join(", ", phases.Select(p => $"{p.Phase} {p.Ms} ms")) + $"; total {watch.ElapsedMilliseconds} ms";
    }

    /// <summary>`--borrowcheck enforce|warn|off`: the mode named, or null (reported).</summary>
    private static BorrowCheckMode? BorrowMode(string word)
    {
        switch (word)
        {
            case "enforce": return BorrowCheckMode.Enforce;
            case "warn": return BorrowCheckMode.Warn;
            case "off": return BorrowCheckMode.Off;
            default:
                Console.Error.WriteLine($"larva: --borrowcheck is enforce, warn or off (not {word})");
                return null;
        }
    }

    /// <summary>
    /// <c>larva lib</c>. <paramref name="projectOptions"/>: what the frontend is told when a project is being compiled
    /// (<see cref="Larva.Build.QueenProject.FrontendOptions"/>: its BUILD chunk merged with this machine's defaults, as
    /// <c>larva build</c> does); without one, this machine's defaults alone.
    /// </summary>
    public static int Lib(string[] args, JsonObject? projectOptions = null)
    {
        string? output = null, core = null;
        var inputs = new List<string>();
        var options = projectOptions ?? Larva.Build.LarvaDefaults.FrontendOptions();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "-o" && i + 1 < args.Length)
                output = args[++i];
            else if (args[i] == "--core" && i + 1 < args.Length)
                core = args[++i];
            else if (args[i] == "--borrowcheck" && i + 1 < args.Length)
            {
                if (BorrowMode(args[++i]) is not { } mode)
                    return 2;
                options["borrows"] = mode != BorrowCheckMode.Off;
            }
            else
                inputs.Add(args[i]);
        }
        if (output is null || inputs.Count == 0)
        {
            Console.Error.WriteLine("usage: larva lib -o <Name.dll> [--borrowcheck enforce|warn|off] [--core <dir>] <source file>...");
            return 2;
        }
        // Larva libraries among the inputs (`.dll`, `.lva`) are what it is compiled against, not compiled.
        var libraries = inputs.Where(Larva.Build.QueenProject.IsAssembly).ToList();
        inputs.RemoveAll(libraries.Contains);
        if (inputs.Count == 0)
        {
            Console.Error.WriteLine("larva lib: no source file to compile");
            return 2;
        }
        if (Language(inputs) is not { } language)
            return 1;
        var timings = new Timings();
        // A library leaves the machine it was built on: its sources are named by their folder and file
        // (System.Core/List.ant), not by where they were on disk (`library`).
        // Against System.Core, unless it is System.Core itself.
        string name = Path.GetFileNameWithoutExtension(output);
        var references = new List<JsonObject>();
        if (name != "System.Core")
        {
            if (CoreLibrary(core, noCache: false, out _, out string? corePath) is not { } coreBytes)
                return 1;
            references.Add(CoreReference(coreBytes, corePath));
        }
        references.AddRange(libraries.Select(l => LanguagePack.Reference(Path.GetFullPath(l))));
        // Larva's other libraries (System.Bindings, System.Data) when a source names them, as `larva build` links them.
        if (name != "System.Core" && !StandardLibraries.Contains(name) && UsedLibraries(inputs) is { Count: > 0 } used)
        {
            if (CoreLibrary(core, noCache: false, out _, out _) is not { } coreForLibraries)
                return 1;
            foreach (string library in used)
            {
                if (BindProfile.StandardLibrary(library, coreForLibraries, out string? libraryPath) is not { } libraryBytes)
                    return 1;
                references.Add(libraryPath is not null ? LanguagePack.Reference(libraryPath) : LanguagePack.Reference(libraryBytes));
            }
        }
        var result = Compile(language, inputs, name, references, library: true, options: options);
        timings.Mark("frontend");
        if (result?.Assembly is not { } bytes)
            return 1;
        // `-o` into a folder that is not there yet: it is made (as `larva build` does).
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        File.WriteAllBytes(output, output.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? LvaContainer.ToDll(bytes) : bytes);
        timings.Mark("write");
        Console.WriteLine($"{output}: {result.Types} types ({timings})");
        return 0;
    }

    /// <summary>A compilation's answer: the assembly's bytes (null when it has errors), how many types.</summary>
    internal sealed record Compiled(byte[]? Assembly, int Types);

    /// <summary>The language pack the sources are written in (one), or null with the reason printed.</summary>
    internal static LanguagePack? Language(IReadOnlyCollection<string> sources)
    {
        if (LanguageRegistry.For(sources, out var problem) is { } pack)
            return pack;
        Console.Error.WriteLine($"larva: {problem}");
        return null;
    }

    /// <summary>
    /// <paramref name="sources"/> compiled by <paramref name="language"/>'s frontend against <paramref name="references"/>
    /// (<see cref="LanguagePack.Reference(string)"/>), its diagnostics printed: null when the pack could not answer.
    /// <paramref name="texts"/> gives the text of sources that are not (or not as they are) on disk.
    /// </summary>
    internal static Compiled? Compile(LanguagePack language, IEnumerable<string> sources, string name, IEnumerable<JsonObject> references,
        IEnumerable<H.HirResource>? resources = null, IEnumerable<string>? external = null, bool library = false, IReadOnlyDictionary<string, string>? texts = null,
        JsonObject? options = null, bool quiet = false, JsonArray? views = null)
    {
        var parameters = new JsonObject
        {
            ["name"] = name,
            ["sources"] = new JsonArray([.. sources.Select(s => (JsonNode)(texts is not null && texts.TryGetValue(s, out var text)
                ? new JsonObject { ["path"] = s, ["text"] = text }
                : new JsonObject { ["path"] = Path.GetFullPath(s) }))]),
            ["references"] = new JsonArray([.. references.Select(r => (JsonNode)(r.Parent is null ? r : r.DeepClone()))]),
            ["library"] = library,
        };
        if (resources is not null)
            parameters["resources"] = new JsonArray([.. resources.Select(r => (JsonNode)new JsonObject { ["name"] = r.Name, ["data"] = Convert.ToBase64String(r.Data) })]);
        if (external is not null)
            parameters["external"] = new JsonArray([.. external.Select(e => (JsonNode)e)]);
        if (options is not null)
            parameters["options"] = options.Parent is null ? options : options.DeepClone();
        if (views is not null)
            parameters["views"] = views;
        JsonNode? result;
        try
        {
            result = language.Call("compile", parameters);
        }
        catch (LanguagePackException e)
        {
            Console.Error.WriteLine($"larva: {e.Message}");
            return null;
        }
        foreach (var diagnostic in quiet ? [] : result?["diagnostics"] as JsonArray ?? [])
            Console.Error.WriteLine(diagnostic?["text"]?.GetValue<string>());
        return new Compiled(result?["assembly"]?.GetValue<string>() is { } data ? Convert.FromBase64String(data) : null, result?["types"]?.GetValue<int>() ?? 0);
    }

    /// <summary>The static function without parameters <paramref name="name"/> (<c>Namespace.Type.Function</c>) names, or null.</summary>
    private static H.MemberToken? EntryNamed(H.HirAssembly assembly, string name)
    {
        int dot = name.LastIndexOf('.');
        if (dot <= 0)
            return null;
        string typeName = name[..dot], method = name[(dot + 1)..];
        for (int t = 0; t < assembly.Types.Count; t++)
        {
            var type = assembly.Types[t];
            if (type.FullName != typeName || type.Generics.Count > 0)
                continue;
            for (int m = 0; m < type.Methods.Count; m++)
            {
                var candidate = type.Methods[m];
                if (candidate.Name == method && candidate.IsStatic && candidate.Parameters.Count == 0 && candidate.Generics.Count == 0)
                    return H.MemberToken.Def(t, m);
            }
        }
        return null;
    }

    /// <summary>Larva's libraries beside System.Core that a build links when a source names them.</summary>
    internal static readonly string[] StandardLibraries = ["System.Bindings", "System.Data", "System.Hir", "System.Net.Mail", "System.Testing", "System.Text.Highlighting", "System.Text.Markdown", "System.Web.Server"];

    /// <summary>The <see cref="StandardLibraries"/> the sources name (each file read once, as text: no language is asked).</summary>
    internal static List<string> UsedLibraries(IEnumerable<string> sources)
    {
        var used = new List<string>();
        foreach (string source in sources)
        {
            string text;
            try
            {
                text = File.ReadAllText(source);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (string library in StandardLibraries)
                if (!used.Contains(library) && text.Contains(library, StringComparison.Ordinal))
                    used.Add(library);
            if (used.Count == StandardLibraries.Length)
                break;
        }
        // In the order they depend on each other (the list's).
        return [.. StandardLibraries.Where(used.Contains)];
    }

    public static int Build(string[] args)
    {
        string? output = null, core = null;
        string backend = "llvm";
        int optimization = 3;
        bool showTimings = false, noCache = false, rebuild = false, dll = false, check = false, tool = false, plugin = false;
        // `--entry Namespace.Type.Function`: the program starts there instead of at Main (a static function without
        // parameters; what tools build to run a project's code their own way).
        string? entryChosen = null;
        // `--tests` (what `larva test` builds): the project with its tests, as a program that runs them.
        bool tests = false;
        bool backendGiven = false, targetGiven = false, optimizationGiven = false;
        // `--release`: the program optimized (LLVM, -O3). Without it a program is built to try it: as fast as it builds.
        bool release = false;
        BorrowCheckMode? borrowGiven = null;
        // The processor (LLVM): `--cpu`, else the project's BUILD `cpu`, else this machine's default (`larva config cpu`).
        string? cpu = null;
        string target = "native";
        var inputs = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-o" when i + 1 < args.Length: output = args[++i]; break;
                case "--core" when i + 1 < args.Length: core = args[++i]; break;
                case "--backend" when i + 1 < args.Length: backend = args[++i]; backendGiven = true; break;
                case "--timings": showTimings = true; break;
                case "--no-cache": noCache = true; break;
                case "--rebuild": rebuild = true; break;
                case "--release": release = true; break;
                case "--dll": dll = true; break;
                case "--check": check = true; break;
                case "--entry" when i + 1 < args.Length: entryChosen = args[++i]; break;
                case "--tests": tests = true; entryChosen = "System.Testing.TestRunner.Main"; break;
                case "--cpu" when i + 1 < args.Length: cpu = args[++i]; break;
                case "--borrowcheck" when i + 1 < args.Length:
                    if (BorrowMode(args[++i]) is not { } givenMode)
                        return 2;
                    borrowGiven = givenMode;
                    break;
                case "--target" when i + 1 < args.Length: target = args[++i]; targetGiven = true; break;
                case ['-', 'O', >= '0' and <= '3']: optimization = args[i][2] - '0'; optimizationGiven = true; break;
                default: inputs.Add(args[i]); break;
            }
        }
        // No source named: the project of the folder you are in (as `larva run` finds it).
        if (inputs.Count == 0 && RunCommand.Find(null) is { } here)
            inputs.Add(here);
        CompilationOptions? projectCompilation = null;
        // What the frontend is told: the project's settings, else this machine's defaults (`larva config`).
        var frontendOptions = Larva.Build.LarvaDefaults.FrontendOptions();
        if (borrowGiven is { } wantedMode)
            frontendOptions["borrows"] = wantedMode != BorrowCheckMode.Off;
        // A `.queen` project: its sources, and its RESOURCES (the assembly carries them; System.Resources reads them there).
        // A dependency built for another GC (`gc:` in its BUILD) is not compiled into the program: it becomes an object of
        // its own, a GC domain the program links with (its types are declared here, defined there).
        var resources = new List<H.HirResource>();
        // What goes next to the build: the native libraries of DEPS (`lib:`), and FILES (`copy:`, each at its place).
        var nextToBuild = new List<(string Source, string Target)>();
        var rootGc = GcConfig.Default;
        // `gc: custom`: the class the entry installs as the program's collector (`gc.collector`).
        string? collector = null;
        var externals = new List<Larva.Build.QueenProject>();
        // The project built (its TYPE values are checked against the linked program).
        Larva.Build.QueenProject? built = null;
        // Compiled libraries (`.dll` or `.lva`: from `larva bind` or `larva lib`): referenced by the frontend and linked, not compiled.
        var assemblies = new List<string>();
        for (int i = inputs.Count - 1; i >= 0; i--)
        {
            if (!inputs[i].EndsWith(".queen", StringComparison.OrdinalIgnoreCase))
                continue;
            var diagnostics = new List<Larva.Build.QueenDiagnostic>();
            var project = Larva.Build.QueenProject.Load(Path.GetFullPath(inputs[i]), null, diagnostics, Hive.HiveResolver.Create());
            built ??= project;
            foreach (var diagnostic in diagnostics)
                Console.Error.WriteLine(diagnostic);
            if (project is null)
                return 1;
            // Queen profiles: checked, nothing compiled.
            if (project.Kind == Larva.Build.ProjectKind.Profile)
                return ProfileProject.Check(project, "larva build");
            inputs.RemoveAt(i);
            var foreign = project.Dependencies.Where(d => d.Gc != project.Gc).ToList();
            var foreignSources = new HashSet<string>(foreign.SelectMany(d => d.AllSources()), StringComparer.OrdinalIgnoreCase);
            inputs.InsertRange(i, [.. project.AllSources().Where(s => !foreignSources.Contains(s)), .. tests ? project.TestSources : []]);
            nextToBuild.AddRange(project.AllNativeLibraries().Select(l => (l, Path.GetFileName(l))));
            nextToBuild.AddRange(project.CopiedFiles);
            foreach (var (resourceName, file) in project.AllResources())
                resources.Add(new H.HirResource(resourceName, File.ReadAllBytes(file)));
            rootGc = project.Gc;
            externals.AddRange(foreign);
            assemblies.AddRange(project.AllLibraries().Where(Larva.Build.QueenProject.IsAssembly));
            // The project's BUILD settings, where the command line does not say otherwise: back end, target,
            // optimization, output (bin/NAME.exe by default), a library as a DLL, reflection, borrow checking, generics.
            if (projectCompilation is null)
            {
                ApplySettings(project);
                if (project.CustomGc)
                    collector = project.GcCollector;
                // A library's tests, or a plugin's, are a program too. Found by reflection, whatever the project keeps of it.
                if (tests)
                    projectCompilation = projectCompilation! with { Reflection = Larva.IR.ReflectionLevel.Full };
                dll |= !tests && project.Kind == Larva.Build.ProjectKind.Library;
                tool = !tests && project.Kind == Larva.Build.ProjectKind.Tool;
                plugin = !tests && project.Kind == Larva.Build.ProjectKind.Plugin;
                if (output is null && !check)
                {
                    string chosen = project.Output is { } written ? Path.GetFullPath(Path.Combine(project.Folder, written)) : project.DefaultOutput(native: true);
                    output = target is "wasm" or "wasm-llvm" ? Path.ChangeExtension(chosen, ".js") : dll ? Path.ChangeExtension(chosen, ".dll") : chosen;
                    Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                }
            }
        }
        // Without a project: this machine's defaults (`larva config`) are the BUILD settings, every key read as a
        // project's would be (the same function), where the command line does not say otherwise.
        if (projectCompilation is null)
        {
            var defaults = Larva.Build.QueenProject.FromDefaults(Path.GetFileNameWithoutExtension(output ?? inputs.FirstOrDefault() ?? "program"));
            ApplySettings(defaults);
            // `unsafe: deny`: the sources given are the project's own (a project lists its own files as the safe ones).
            if (!defaults.AllowUnsafe)
            {
                frontendOptions["unsafe"] = false;
                frontendOptions["safe"] = new JsonArray([.. inputs.Where(i => !Larva.Build.QueenProject.IsAssembly(i)).Select(i => (JsonNode)Path.GetFullPath(i))]);
            }
        }

        // The effective BUILD settings of `settings` (a project's chunk over the machine's defaults, or the defaults
        // alone) applied to this build: what the command line does not say.
        void ApplySettings(Larva.Build.QueenProject settings)
        {
            if (!backendGiven && settings.Sets("backend") && settings.Backend != Larva.Build.ProjectBackend.Vm)
            {
                backend = settings.Backend == Larva.Build.ProjectBackend.X64 ? "x64" : "llvm";
                backendGiven = true;
            }
            if (!targetGiven && settings.Sets("target") && settings.Target == Larva.Build.ProjectTarget.Wasm)
                target = backend == "x64" ? "wasm" : "wasm-llvm";
            else if (!targetGiven && settings.Platform is { } platform)
                target = platform;
            if (!optimizationGiven && settings.Sets("optimization"))
            {
                optimization = settings.Optimization;
                optimizationGiven = true;
            }
            rootGc = settings.Gc;
            projectCompilation = settings.Compilation;
            frontendOptions = settings.FrontendOptions();
            cpu ??= settings.Cpu;
            if (borrowGiven is { } overridden)
            {
                projectCompilation = projectCompilation with { BorrowCheck = overridden };
                frontendOptions["borrows"] = overridden != BorrowCheckMode.Off;
            }
        }
        for (int i = inputs.Count - 1; i >= 0; i--)
        {
            if (Larva.Build.QueenProject.IsAssembly(inputs[i]))
            {
                assemblies.Insert(0, Path.GetFullPath(inputs[i]));
                inputs.RemoveAt(i);
            }
        }
        if (check)
            output ??= Path.ChangeExtension(inputs.FirstOrDefault() ?? "program", ".exe");
        // No source, only compiled libraries: the program is the one of them that has an entry (a tool installed from Hive).
        bool compiledOnly = inputs.Count == 0 && assemblies.Count > 0;
        if (output is null || inputs.Count == 0 && !compiledOnly || backend is not ("llvm" or "x64")
            || target is not ("native" or "wasm" or "wasm-llvm") && NativeTarget.Named(target) is null)
        {
            Console.Error.WriteLine("usage: larva build [--release] [-o <app.exe|lib.dll|app.js>] [--check] [--dll] [--entry Namespace.Type.Function] [--target native|wasm|wasm-llvm|windows-x64|linux-x64|linux-arm64|macos-x64|macos-arm64] [--backend llvm|x64] [-O0..3] [--borrowcheck enforce|warn|off] [--cpu generic|native|<name>] [--core <dir>] [--timings] [--rebuild] [--no-cache] [<source file|project.queen|Library.dll>...]");
            return 2;
        }
        // Native code for Linux or macOS (this machine's, or another's from Windows through WSL): LLVM only.
        NativeTarget? posix = target switch
        {
            "native" => HostTarget() is { Posix: not null } host ? host : null,
            _ => NativeTarget.Named(target) is { Posix: not null } named ? named : null,
        };
        // What neither the command line nor the settings say, for a program not built with --release: the x64 back end, which
        // takes about a third of LLVM's time (-O1 takes nearly as long as -O3), and -O0 where it is LLVM. What others load (a
        // library, a plugin, a page's WebAssembly) is always optimized.
        if (!release && !optimizationGiven && !dll && !plugin && target is not ("wasm" or "wasm-llvm"))
        {
            if (!backendGiven && cpu is null && posix is null)
                backend = "x64";
            optimization = 0;
        }
        if (posix is not null && backend == "x64")
        {
            Console.Error.WriteLine($"larva: the x64 back end makes Windows code; {posix.Name} is built with LLVM (--backend llvm)");
            return 2;
        }
        if (posix is not null && dll)
        {
            Console.Error.WriteLine($"larva: a library for C is built for Windows only yet; {posix.Name} builds programs");
            return 2;
        }
        // `-o` into a folder that is not there yet: it is made (as a project's bin/ is).
        if (!check)
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        // Views (.weave): their markup read here, their code written by the language of the program's sources.
        var viewPaths = inputs.Where(ViewFiles.Is).ToList();
        inputs.RemoveAll(viewPaths.Contains);
        LanguagePack? language = null;
        if (!compiledOnly && (language = viewPaths.Count > 0 ? ViewFiles.Language(inputs, viewPaths) : Language(inputs)) is null)
            return 1;
        JsonArray? views = null;
        if (viewPaths.Count > 0 && (views = ViewFiles.Read(viewPaths, language!)) is null)
            return 1;
        var timings = new Timings();
        if (CoreLibrary(core, noCache, out bool cached, out string? corePath) is not { } coreBytes)
            return 1;
        timings.Mark(cached ? "System.Core (compiled library)" : "System.Core (compiled now)");

        // The program's assembly: its project's name (what Assembly.Entry says), else the output's.
        string name = built is { Name.Length: > 0 } ? built.Name : Path.GetFileNameWithoutExtension(output);
        var coreReference = CoreReference(coreBytes, corePath);
        var references = new List<JsonObject> { coreReference };
        var externalObjects = new List<LarvaObject>();
        var externalBytes = new List<byte[]>();
        foreach (var dependency in externals)
        {
            if (DomainLibrary(dependency, coreBytes, coreReference) is not var (externalObject, externalLva))
                return 1;
            externalObjects.Add(externalObject);
            externalBytes.Add(externalLva);
            references.Add(LanguagePack.Reference(externalLva));
            timings.Mark($"{dependency.Name} ({dependency.Gc.Mode})");
        }
        var assemblyBytes = new List<byte[]>();
        var assemblyNames = new List<string>();
        var neededLibraries = new HashSet<string>(StringComparer.Ordinal);
        if (tests)
            neededLibraries.Add("System.Testing");
        // Each input assembly's bytes by its name (what translations of quoted functions are kept by).
        var inputBytes = new Dictionary<string, byte[]>(StringComparer.Ordinal) { [CoreAssemblyName] = coreBytes };
        foreach (string assembly in assemblies.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(assembly))
            {
                Console.Error.WriteLine($"larva: {assembly} not found");
                return 1;
            }
            byte[] bytes = File.ReadAllBytes(assembly);
            // Checked here (its metadata only; bodies stay unread), before the frontend gets a damaged file to trip over.
            try
            {
                // The standard libraries it was compiled against come with it (Nest.dll uses System.Data).
                var read = LvaFormat.Read(bytes);
                inputBytes[read.Name] = bytes;
                foreach (var reference in read.References)
                    if (StandardLibraries.Contains(reference.Name))
                        neededLibraries.Add(reference.Name);
            }
            catch (HirFormatException e)
            {
                Console.Error.WriteLine($"larva: {assembly}: {e.Message}");
                return 1;
            }
            assemblyBytes.Add(bytes);
            assemblyNames.Add(assembly);
            references.Add(LanguagePack.Reference(assembly));
            timings.Mark(Path.GetFileName(assembly));
        }
        // System.Bindings (a binding profile kept with the project it binds for), System.Data: when a source uses them.
        var usedLibraries = UsedLibraries(inputs);
        foreach (string library in StandardLibraries.Where(l => neededLibraries.Contains(l) || usedLibraries.Contains(l)))
        {
            if (BindProfile.StandardLibrary(library, coreBytes, out string? libraryPath) is not { } libraryBytes)
                return 1;
            assemblyBytes.Add(libraryBytes);
            inputBytes[library] = libraryBytes;
            references.Add(libraryPath is not null ? LanguagePack.Reference(libraryPath) : LanguagePack.Reference(libraryBytes));
        }
        // What the last build of this project left (see BuildCache): everything the program is made from goes in the keys.
        bool caching = !noCache && !rebuild && !BuildCache.Off;
        // What a pack compiled before is used only while the pack itself could be: changed since it was signed, or no longer
        // trusted, it is refused here as it is when it has something to compile.
        if (caching && language?.Refusal() is { } refusal)
        {
            Console.Error.WriteLine($"larva: {refusal}");
            return 1;
        }
        var kept = BuildCache.For(built?.File ?? output, tests, takesObjects: !rebuild);
        using var key = new BuildCache.Key();
        key.Add($"{language?.Id}|{language?.Identity}|{LvaFormat.Version}.{LvaFormat.Minor}").Add(name).Add(frontendOptions.ToJsonString()).Add(views?.ToJsonString());
        foreach (string input in inputs)
            key.Add(Path.GetFullPath(input)).Add(File.ReadAllBytes(input));
        foreach (var resource in resources)
            key.Add(resource.Name).Add(resource.Data);
        foreach (var external in externals)
            key.Add(external.Name).Add(external.Gc.ToString());
        foreach (byte[] library in (byte[][])[coreBytes, .. externalBytes, .. assemblyBytes])
            key.Add(library);
        string programKey = key.Done();
        bool debug = !release && optimization == 0; // a program built to try it can be followed in a debugger
        var borrows = projectCompilation?.BorrowCheck ?? borrowGiven ?? Larva.Build.LarvaDefaults.BorrowCheck();
        key.Add(programKey).Add(BuildCache.Tools()).Add(Path.GetFullPath(output)).Add(target).Add(backend)
            .Add($"{optimization}|{dll}|{plugin}|{tool}|{tests}|{borrows}|{debug}").Add(entryChosen).Add(cpu).Add(collector).Add(rootGc.ToString()).Add(projectCompilation?.ToString());
        if (built is not null)
            key.Add(File.ReadAllBytes(built.File)); // its TYPE values are checked against the program
        string outputKey = key.Done();
        if (caching && !check && kept.Output(outputKey) is var (message0, said0))
        {
            Console.Error.Write(said0);
            Console.WriteLine($"{message0}, unchanged");
            CopyNextTo(output, nextToBuild);
            try
            {
                // Newer than its sources, as if it were just built (`larva run` looks at the dates).
                File.SetLastWriteTimeUtc(output, DateTime.UtcNow);
                kept.KeepOutput(outputKey, message0, said0, kept.Files());
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // It is running: it stays as it is.
            }
            timings.Mark("unchanged");
            if (showTimings)
                Console.WriteLine($"timings: {timings}");
            return 0;
        }
        var started = DateTime.UtcNow;
        using var said = new BuildCache.Listener();
        bool openWorldBuild = false;
        // Keeps the build that just finished.
        void Keep(string message)
        {
            kept.ForgetObjects();
            if (!noCache && !BuildCache.Off)
                kept.KeepOutput(outputKey, message, said.Said, BuildCache.Written(output, started, openWorldBuild ? Larva.Native.Toolchain.RuntimeDll : null));
        }
        byte[][] programBytes = [];
        if (!compiledOnly)
        {
            Compiled? program;
            if (caching && kept.Program(programKey) is var (compiledBefore, saidBefore))
            {
                Console.Error.Write(saidBefore);
                program = new Compiled(compiledBefore, 0);
                timings.Mark("frontend (unchanged)");
            }
            else
            {
                program = Compile(language!, inputs, name, references, resources, externals.Select(e => e.Name), options: frontendOptions, views: views);
                timings.Mark("frontend");
                if (program?.Assembly is { } toKeep && !noCache)
                    kept.KeepProgram(programKey, toKeep, said.Said);
            }
            if (program?.Assembly is not { } compiledProgram)
                return 1;
            programBytes = [compiledProgram];
            inputBytes[name] = compiledProgram;
        }
        // Compiled only: the linked program is named apart from its libraries (a tool `nest` from the library `Nest`).
        string linkName = compiledOnly ? "$program." + name : name;
        HirLinkResult linked;
        try
        {
            linked = HirLinker.Link(linkName, [coreBytes, .. externalBytes, .. assemblyBytes, .. programBytes],
                [corePath ?? "System.Core", .. externals.Select(e => e.Name), .. assemblyNames, .. (compiledOnly ? Array.Empty<string>() : new[] { name })]);
        }
        catch (HirFormatException e)
        {
            Console.Error.WriteLine($"larva: {e.Message}");
            return 1;
        }
        timings.Mark("HIR link");
        if (!linked.Success)
        {
            foreach (var error in linked.Errors)
                Console.Error.WriteLine($"larva: {error}");
            return 1;
        }
        // The project file's TYPE values (`gc.collector`…): types of the program now that it is linked.
        if (built?.Profile is { } builtProfile)
        {
            var typeProblems = new List<Larva.Build.QueenDiagnostic>();
            Larva.Build.Profiles.QueenValidator.CheckTypes(built.Document, builtProfile, TypeIndex.Of(linked.Assembly!, built.AllSources()), typeProblems);
            foreach (var problem in typeProblems)
                Console.Error.WriteLine(problem);
            if (typeProblems.Any(p => p.IsError))
                return 1;
        }
        // Quoted functions passed to parameters that name a translator ([CompileWith]): translated now (a library's own
        // code reads them), their errors the build's.
        var builtLibraries = new HashSet<string>(StringComparer.Ordinal) { CoreAssemblyName, corePath ?? CoreAssemblyName };
        builtLibraries.UnionWith(StandardLibraries);
        if (!QuoteTranslation.Run(linked.Assembly!, builtLibraries, inputBytes, timings.Mark))
            return 1;
        // The entry: Main, or the one --entry names. A Main that takes the command line gets an entry that reads it, and a
        // Main without numbers to read is a program (any words on its command line; its integer is the exit code).
        H.MemberToken? entryToken = linked.Assembly!.EntryPoint;
        if (entryChosen is not null)
        {
            if (EntryNamed(linked.Assembly, entryChosen) is not { } named)
            {
                Console.Error.WriteLine($"larva: --entry {entryChosen}: no static function of that name without parameters (Namespace.Type.Function)");
                return 1;
            }
            entryToken = named;
        }
        // A plugin (loaded with Assembly.Load) and a program that loads plugins are built for an open world, on the shared
        // runtime (see OpenWorldBuilder): a plugin has no Main, its assembly is what it gives. The call may be in a library
        // the program is built with (an engine that loads its mods), not only in the program's own code.
        bool openWorld = plugin || programBytes.Concat(assemblyBytes).Concat(externalBytes).Any(LoadsPlugins);
        openWorldBuild = openWorld;
        if (plugin)
            entryToken = null;
        bool programEntry = false;
        if (entryToken is { } declared && !dll)
        {
            if (Larva.Hir.Lowering.ProgramEntry.Prepare(linked.Assembly, declared, out string? entryError, collector) is not { } prepared)
            {
                Console.Error.WriteLine($"larva: {entryError}");
                return 1;
            }
            entryToken = prepared.Entry;
            programEntry = prepared.Program;
            linked.Assembly.EntryPoint = prepared.Entry;
        }
        var lowered = HirLowerer.Lower(linked.Assembly!, new LoweringOptions
        {
            StaticConstructorsFromEntry = true,
            Gc = rootGc,
            ExternalAssemblies = externals.Select(e => e.Name).ToHashSet(),
            // System.Core was checked when it was built: only what the program reaches of it is lowered.
            ReachedOnly = name == CoreAssemblyName ? new HashSet<string>() : new HashSet<string> { CoreAssemblyName },
            OpenWorld = openWorld,
            Plugin = plugin,
        });
        timings.Mark("lowering");
        if (!lowered.Success)
        {
            foreach (var error in lowered.Errors)
                Console.Error.WriteLine(error.Source is null ? $"larva: {error}" : error.ToString()); // positioned like the other diagnostics
            return 1;
        }
        // The borrow checker, when on (with --check and when building): over the program's own functions (the libraries
        // were checked when built). `enforce` stops the build at its errors; `warn` shows them and builds.
        var borrowMode = borrows;
        if (borrowMode != BorrowCheckMode.Off && lowered.Module is { } checkedModule)
        {
            var files = new HashSet<string>(inputs.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
            var borrowErrors = checkedModule.Functions
                .Where(f => !f.IsDeclaration && f.Positions is { Count: > 0 } at && at.Values.Any(p => files.Contains(Path.GetFullPath(p.File))))
                .SelectMany(f => Larva.IR.Analysis.BorrowChecker.Check(f, checkedModule, rootGc)).ToList();
            foreach (var error in borrowErrors)
                Console.Error.WriteLine(borrowMode == BorrowCheckMode.Warn ? error with { Severity = Larva.IR.Analysis.Severity.Warning } : error);
            timings.Mark("borrow check");
            if (borrowMode == BorrowCheckMode.Enforce && borrowErrors.Count > 0)
                return 1;
        }
        // --check: the errors only (nothing is written).
        if (check)
        {
            Console.WriteLine($"no errors ({inputs.Count} file{(inputs.Count == 1 ? "" : "s")}; {timings})");
            return 0;
        }
        if (entryToken is null && !dll && !plugin)
        {
            Console.Error.WriteLine("larva: the program has no Main (a library for C: --dll, with [Export] functions)");
            return 1;
        }
        var compilation = (projectCompilation ?? new CompilationOptions { BorrowCheck = borrowGiven ?? Larva.Build.LarvaDefaults.BorrowCheck() }) with { Gc = rootGc };
        var module = lowered.Module!;
        // A tool (and a program built from compiled libraries only, which is how tools are installed), and a Main without
        // numbers to read, is a program: its entry reads the command line as text and its result is the exit code.
        if ((tool || compiledOnly || programEntry) && !dll && entryToken is { } programToken)
        {
            string programFunction = lowered.FunctionName(programToken);
            module = module with
            {
                Functions = [.. module.Functions.Select(f => f.Name == programFunction && !f.Attributes.Any(a => a.Name == Larva.IR.Intrinsics.ProgramAttribute)
                    ? f with { Attributes = [.. f.Attributes, new Larva.IR.IrAttribute(Larva.IR.Intrinsics.ProgramAttribute, [])] }
                    : f)],
            };
        }
        var objectFile = Compiler.CompileObject(module, compilation);
        timings.Mark("IR checks");
        if (!objectFile.Success)
        {
            foreach (var error in objectFile.TypeErrors.Concat<object>(objectFile.Diagnostics).Take(20))
                Console.Error.WriteLine($"larva: {error}");
            return 1;
        }
        string? pluginMain = plugin ? module.Functions.FirstOrDefault(f => f.Name.EndsWith("$Plugin.Main", StringComparison.Ordinal))?.Name : null;
        if (plugin && pluginMain is null)
        {
            Console.Error.WriteLine("larva: the plugin gives no assembly ($Plugin.Main): a System.Core older than this larva?");
            return 1;
        }
        var ir = Linker.Link([objectFile.Object!, .. externalObjects], plugin
            ? new LinkOptions { Entry = pluginMain, LowerToIl = false, Compilation = compilation }
            : dll
            ? new LinkOptions { CLibrary = true, Entry = entryToken is { } libraryEntry ? lowered.FunctionName(libraryEntry) : "$none", LowerToIl = false, Compilation = compilation, MixedDomains = externals.Count > 0 }
            : new LinkOptions { Entry = lowered.FunctionName(entryToken!.Value), LowerToIl = false, Compilation = compilation, MixedDomains = externals.Count > 0 });
        timings.Mark("IR link");
        if (!ir.Success)
        {
            foreach (var error in ir.Errors)
                Console.Error.WriteLine($"larva: {error}");
            return 1;
        }
        if (target is "wasm" or "wasm-llvm")
        {
            // WebAssembly: NAME.wasm, NAME.js (its runtime; `node NAME.js` runs it) and NAME.html.
            var (files, wasmMessage) = WasmBuilder.Build(ir, output, new ExecutableOptions { OptimizationLevel = optimization, Compilation = compilation }, llvm: target == "wasm-llvm");
            timings.Mark($"native ({target})");
            if (files is null)
            {
                Console.Error.WriteLine($"larva: {wasmMessage}");
                return 1;
            }
            string wasmBuilt = $"{string.Join(", ", files.Select(Path.GetFileName))} ({wasmMessage}, entry {ir.Entry})";
            Console.WriteLine(wasmBuilt);
            Keep(wasmBuilt);
            CopyNextTo(output, nextToBuild);
            if (showTimings)
                Console.WriteLine($"timings: {timings}");
            return 0;
        }
        var executableOptions = new ExecutableOptions
        {
            Backend = backend == "x64" ? Backend.X64 : Backend.Llvm,
            OptimizationLevel = optimization,
            Compilation = compilation,
            Cpu = cpu,
            Debug = debug,
            Cache = noCache || BuildCache.Off ? null : kept,
        };
        string identity = OpenWorldBuilder.Identity(coreBytes, LvaFormat.Version, rootGc);
        var (success, message) = plugin ? OpenWorldBuilder.BuildPlugin(ir, output, identity, executableOptions)
            : openWorld && !dll ? OpenWorldBuilder.BuildProgram(ir, output, identity, executableOptions)
            : posix is not null ? PosixBuilder.BuildExecutable(ir, output, posix, executableOptions)
            : dll ? ExecutableBuilder.BuildLibrary(ir, output, executableOptions) : ExecutableBuilder.Build(ir, output, executableOptions);
        timings.Mark($"native ({(posix is null ? backend : posix.Name)})");
        if (!success)
        {
            Console.Error.WriteLine($"larva: {message}");
            return 1;
        }
        Console.WriteLine(message);
        Keep(message);
        CopyNextTo(output, nextToBuild);
        if (showTimings)
            Console.WriteLine($"timings: {timings}{(kept.ObjectsSaid is { } objects ? $"; {objects}" : "")}");
        return 0;
    }

    /// <summary>Whether a compiled assembly calls Assembly.Load or Assembly.TryLoad (a program that loads plugins: built for an open world).</summary>
    internal static bool LoadsPlugins(byte[] assembly)
    {
        var read = Larva.Hir.Encoding.LvaFormat.Read(assembly);
        return read.MemberRefs.Any(m => m.Name is "Load" or "TryLoad" && !m.Parent.IsDefinition && ~m.Parent.Value is var index
            && index >= 0 && index < read.TypeRefs.Count && read.TypeRefs[index] is { Namespace: "System.Reflection", Name: "Assembly" });
    }

    /// <summary>The platform larva runs on (null on a processor it does not build for).</summary>
    private static NativeTarget? HostTarget()
    {
        var arm = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64;
        return OperatingSystem.IsWindows() ? NativeTarget.Windows
            : OperatingSystem.IsLinux() ? (arm ? NativeTarget.LinuxArm64 : NativeTarget.LinuxX64)
            : OperatingSystem.IsMacOS() ? (arm ? NativeTarget.MacArm64 : NativeTarget.MacX64)
            : null;
    }

    /// <summary>The project's native libraries and files copied next to <paramref name="output"/> (when they changed).</summary>
    private static void CopyNextTo(string output, List<(string Source, string Target)> files)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(output))!;
        foreach (var (source, target) in files)
        {
            string destination = Path.GetFullPath(Path.Combine(folder, target));
            if (string.Equals(destination, Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase))
                continue;
            var from = new FileInfo(source);
            var to = new FileInfo(destination);
            if (to.Exists && to.Length == from.Length && to.LastWriteTimeUtc >= from.LastWriteTimeUtc)
                continue;
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(source, destination, overwrite: true);
        }
    }

    /// <summary>
    /// A dependency with a GC of its own, as an object of that GC domain: its sources (and its own dependencies') compiled
    /// against System.Core, linked with the core at the HIR level, lowered for its GC with everything exported (the program
    /// declares its members), checked for that GC. The object, and the assembly the program compiles against.
    /// </summary>
    private static (LarvaObject Object, byte[] Lva)? DomainLibrary(Larva.Build.QueenProject dependency, byte[] coreBytes, JsonObject coreReference)
    {
        var sources = dependency.AllSources().ToList();
        if (sources.Count == 0)
        {
            Console.Error.WriteLine($"larva: {dependency.Name} ({dependency.File}): the project has no source files (it has a gc of its own, so it is built from its sources)");
            return null;
        }
        if (Language(sources) is not { } language)
            return null;
        var compiled = Compile(language, sources, dependency.Name, [coreReference], options: dependency.FrontendOptions());
        if (compiled?.Assembly is not { } lva)
            return null;
        HirLinkResult linked;
        try
        {
            linked = HirLinker.Link(dependency.Name, [coreBytes, lva], ["System.Core", dependency.Name]);
        }
        catch (HirFormatException e)
        {
            Console.Error.WriteLine($"larva: {e.Message}");
            return null;
        }
        if (!linked.Success)
        {
            foreach (var error in linked.Errors)
                Console.Error.WriteLine($"larva: {dependency.Name}: {error}");
            return null;
        }
        var lowered = HirLowerer.Lower(linked.Assembly!, new LoweringOptions { Gc = dependency.Gc, ExportAll = true });
        if (!lowered.Success)
        {
            foreach (var error in lowered.Errors)
                Console.Error.WriteLine(error.Source is null ? $"larva: {dependency.Name}: {error}" : error.ToString());
            return null;
        }
        var objectFile = Compiler.CompileObject(lowered.Module!, new CompilationOptions { Gc = dependency.Gc });
        if (!objectFile.Success)
        {
            foreach (var error in objectFile.TypeErrors.Concat<object>(objectFile.Diagnostics).Take(20))
                Console.Error.WriteLine($"larva: {dependency.Name}: {error}");
            return null;
        }
        return (objectFile.Object!, lva);
    }

    /// <summary>System.Core for a request to a language pack: its file when it has one (the pack reads it once), else its bytes.</summary>
    internal static JsonObject CoreReference(byte[] bytes, string? path) => path is not null ? LanguagePack.Reference(path) : LanguagePack.Reference(bytes);

    internal static byte[]? CoreLibrary(string? location, bool noCache, out bool cached) => CoreLibrary(location, noCache, out cached, out _);

    /// <summary>
    /// System.Core, as an assembly's bytes (and the file they are in, <paramref name="path"/>, when there is one). Installed,
    /// it is the compiled library next to larva (<c>System.Core.dll</c>); <c>--core</c> or LARVA_CORE may name such a
    /// library (<c>.dll</c> or <c>.lva</c>) or a folder of sources. From sources (working on the library itself), it is
    /// compiled once by their language's pack and cached, keyed by the sources and the pack's frontend.
    /// </summary>
    internal static byte[]? CoreLibrary(string? location, bool noCache, out bool cached, out string? path)
    {
        cached = false;
        path = null;
        location ??= Environment.GetEnvironmentVariable("LARVA_CORE") ?? FindCore();
        if (location is not null && File.Exists(location))
        {
            path = Path.GetFullPath(location);
            return CompiledCore(location, out cached);
        }
        string? folder = location;
        if (folder is null || !Directory.Exists(folder))
        {
            Console.Error.WriteLine("larva: System.Core not found (System.Core.dll next to larva, --core <library or folder>, or LARVA_CORE)");
            return null;
        }
        var files = Directory.GetFiles(folder).Where(LanguageRegistry.IsSource).Order(StringComparer.Ordinal).ToArray();
        if (files.Length == 0)
        {
            Console.Error.WriteLine($"larva: {folder} has no source of System.Core in an installed language ({LanguageRegistry.Installed()})");
            return null;
        }
        if (Language(files) is not { } language)
            return null;
        // The key: every source file, the frontend that reads it (its library's hash), the format it writes.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"{language.Id}|{language.Identity}|{LvaFormat.Version}.{LvaFormat.Minor}"));
        foreach (var file in files)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(Path.GetFileName(file)));
            hash.AppendData(File.ReadAllBytes(file));
        }
        string key = Convert.ToHexString(hash.GetHashAndReset())[..16];
        string cacheFolder = global::Larva.Build.LarvaFolders.DataOf("cache");
        string cachePath = Path.Combine(cacheFolder, $"System.Core-{key}.lva");
        if (!noCache && File.Exists(cachePath))
        {
            cached = true;
            path = cachePath;
            return File.ReadAllBytes(cachePath);
        }
        var result = Compile(language, files, "System.Core", []);
        if (result?.Assembly is not { } bytes)
            return null;
        BuildCache.Whole(cachePath, bytes);
        path = noCache ? null : cachePath;
        return bytes;
    }

    /// <summary>A compiled System.Core: its assembly's bytes, when this larva reads its format.</summary>
    private static byte[]? CompiledCore(string path, out bool cached)
    {
        cached = true;
        byte[] bytes;
        try
        {
            bytes = LvaContainer.Unwrap(File.ReadAllBytes(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or HirFormatException)
        {
            Console.Error.WriteLine($"larva: {path}: {e.Message}");
            return null;
        }
        // A library from another Larva is told, not misread.
        string? refusal;
        try
        {
            refusal = LvaFormat.Refusal(bytes);
        }
        catch (HirFormatException e)
        {
            refusal = e.Message;
        }
        if (refusal is not null)
        {
            Console.Error.WriteLine($"larva: {path} is not a System.Core this larva reads ({refusal}); reinstall Larva");
            return null;
        }
        return bytes;
    }

    /// <summary>
    /// Where System.Core is: the compiled library next to larva (an installation), or else the sources of a
    /// <c>Library/System.Core</c> folder above it (a working copy of Larva).
    /// </summary>
    private static string? FindCore()
    {
        string installed = Path.Combine(AppContext.BaseDirectory, "System.Core.dll");
        if (File.Exists(installed))
            return installed;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            string folder = Path.Combine(dir.FullName, "Library", "System.Core");
            if (Directory.Exists(folder))
                return folder;
        }
        return null;
    }
}
