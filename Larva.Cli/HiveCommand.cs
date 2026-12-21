using Hive;
using Larva.Build;

/// <summary>
/// <c>larva hive</c>: the packager. Packages are libraries: compiled Larva objects (the default: no sources, the
/// smallest) or sources, with the native libraries and resources they need, every file hashed and the whole signed.
/// Installing checks all of it, runs no code from the package, and pins what was installed in hive.lock.
/// Registries: the project's HIVE <c>provider</c>s, else this machine's (<c>larva config hive.provider …</c>), else
/// <see cref="HiveSettings.DefaultProvider"/>.
/// </summary>
internal static class HiveCommand
{
    private const string Usage = """
        usage: larva hive key [-o file]                        a signing key (HIVE `sign:` names it)
               larva hive pack [project.queen | folder]        builds the library and writes bin/Name-version.hive
               larva hive publish [project] [--provider p]     packs and publishes to the project's (or the given) registry
               larva hive install [project]                    installs the project's DEPS `package:` entries; writes hive.lock
               larva hive add Author/Name[@version] [project]  adds a `package:` to DEPS and installs it
               larva hive remove Author/Name [project]         takes a `package:` out of DEPS
               larva hive update [Author/Name...] [project]    the newest versions that fit (all, or those); writes hive.lock
               larva hive restore [project]                    installs exactly what hive.lock pins
               larva hive verify file.hive [--key public-key]  checks a package file
               larva hive search [words] [--provider p]        the packages a registry has
               larva hive info Author/Name [project]           the versions a registry has
               larva hive yank Author/Name@version             withdraws a published version (unyank: takes it back) [--provider p]
               larva hive list                                 installed packages
               larva hive trust Author/Name fingerprint        accepts another signing key for a package
        """;

    public static int Run(string[] args)
    {
        if (args.Length == 0)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }
        string command = args[0];
        var rest = args.Skip(1).ToList();
        string? Option(string name)
        {
            int at = rest.IndexOf(name);
            if (at < 0 || at + 1 >= rest.Count)
                return null;
            string value = rest[at + 1];
            rest.RemoveRange(at, 2);
            return value;
        }

        try
        {
            switch (command)
            {
                case "key":
                {
                    string file = Path.GetFullPath(Option("-o") ?? "hive.key");
                    if (File.Exists(file))
                        throw new HiveException($"{file} exists: a key is not overwritten (name another file with -o)");
                    var (privatePem, publicKey, fingerprint) = HiveKeys.Generate();
                    File.WriteAllText(file, privatePem);
                    Console.WriteLine($"wrote {file}: keep it private (sign packages with `sign: {Path.GetFileName(file)}` in HIVE)");
                    Console.WriteLine($"public key:  {publicKey}");
                    Console.WriteLine($"fingerprint: {fingerprint}");
                    return 0;
                }
                case "pack":
                {
                    var project = LoadProject(rest.FirstOrDefault());
                    string package = Pack(project);
                    Console.WriteLine($"packed {package} ({new FileInfo(package).Length} bytes)");
                    return 0;
                }
                case "publish":
                {
                    string? providerOption = Option("--provider");
                    var project = LoadProject(rest.FirstOrDefault());
                    string file = Pack(project);
                    var manifest = HiveArchive.Open(File.ReadAllBytes(file), null, requireSignature: false).Manifest;
                    var provider = HiveProvider.Parse(providerOption ?? project.Hive.Providers[0], project.Folder);
                    string? publicKey = project.Hive.SigningKey is { } key ? HiveKeys.PublicOf(File.ReadAllText(key)) : null;
                    byte[] bytes = File.ReadAllBytes(file);
                    var reference = manifest.Reference;
                    provider.Publish(reference, new HiveIndexVersion
                    {
                        Version = manifest.Version,
                        File = $"{manifest.Version}/{reference.Name}-{manifest.Version}{HiveArchive.Extension}",
                        Sha256 = HiveManifest.Hash(bytes),
                        Key = manifest.Key,
                        Dependencies = manifest.Dependencies,
                        Description = manifest.Description,
                    }, bytes, publicKey);
                    Console.WriteLine($"published {manifest.Package} {manifest.Version} to {provider.Address}{(manifest.Key is null ? " (unsigned)" : $" (signed by {HiveArchive.Short(manifest.Key)})")}");
                    return 0;
                }
                case "add":
                {
                    if (rest.Count == 0 || PackageReference.Parse(rest[0]) is not { } added)
                        throw new HiveException("larva hive add Author/Name[@version]");
                    string queen = FindQueen(rest.ElementAtOrDefault(1));
                    // Installed first, written to the project after: a package that cannot be installed leaves the
                    // project as it was (one that builds), not with a dependency it cannot resolve.
                    int installed = Install(queen, added);
                    if (installed != 0)
                        return installed;
                    AddDependency(queen, added);
                    Console.WriteLine($"added `package: {added}` to {Path.GetFileName(queen)}");
                    return 0;
                }
                case "install":
                    return Install(FindQueen(rest.FirstOrDefault()));
                case "remove":
                {
                    if (rest.Count == 0 || PackageReference.Parse(rest[0]) is not { Version: null } removed)
                        throw new HiveException("larva hive remove Author/Name");
                    string queen = FindQueen(rest.ElementAtOrDefault(1));
                    string before = File.ReadAllText(queen);
                    if (!RemoveEntry(queen, "DEPS", "package", removed))
                        throw new HiveException($"{Path.GetFileName(queen)} has no `package: {removed.Id}` in DEPS");
                    try
                    {
                        Install(queen);
                    }
                    catch (HiveException)
                    {
                        File.WriteAllText(queen, before);
                        throw;
                    }
                    Console.WriteLine($"removed `package: {removed.Id}` from {Path.GetFileName(queen)}");
                    return 0;
                }
                case "update":
                    return Update(rest);
                case "restore":
                {
                    var project = LoadProject(rest.FirstOrDefault(), resolvePackages: false);
                    var locked = HiveLock.Load(project.Folder) ?? throw new HiveException($"{project.Name} has no {HiveLock.FileName}: run `larva hive install`");
                    Installer(project).Restore(locked);
                    Console.WriteLine($"restored {locked.Packages.Count} package(s)");
                    return 0;
                }
                case "verify":
                {
                    string? publicKey = Option("--key");
                    if (rest.Count == 0)
                        throw new HiveException("larva hive verify file.hive");
                    var opened = HiveArchive.Open(File.ReadAllBytes(rest[0]), publicKey, requireSignature: publicKey is not null);
                    var m = opened.Manifest;
                    Console.WriteLine($"{m.Package} {m.Version} ({m.Kind}{(m.Gc is { } gc ? $", gc {gc}" : "")}): {m.Files.Length} files, {m.Files.Sum(f => f.Size)} bytes");
                    Console.WriteLine(opened.Signature is null ? "  unsigned" : publicKey is null ? $"  signed by {HiveArchive.Short(m.Key)} (not checked: give --key)" : $"  signature good ({HiveArchive.Short(m.Key)})");
                    foreach (var dependency in m.Dependencies)
                        Console.WriteLine($"  needs {dependency.Package}{(dependency.Version.Length > 0 ? "@" + dependency.Version : "")}");
                    Console.WriteLine("  every file matches its hash");
                    return 0;
                }
                case "search":
                {
                    string? providerOption = Option("--provider");
                    return Search(string.Join(' ', rest), Registries(providerOption, null));
                }
                case "yank" or "unyank":
                {
                    string? providerOption = Option("--provider");
                    if (rest.Count == 0 || PackageReference.Parse(rest[0]) is not { Version: { Operator: VersionOperator.Exact } exact } package)
                        throw new HiveException($"larva hive {command} Author/Name@version");
                    var provider = Registries(providerOption, rest.ElementAtOrDefault(1))[0];
                    provider.SetYanked(package, exact.Bound.ToString(), command == "yank");
                    Console.WriteLine(command == "yank"
                        ? $"withdrew {package.Id} {exact.Bound} from {provider.Address}: new installs skip it; projects whose {HiveLock.FileName} pins it still get it"
                        : $"{package.Id} {exact.Bound} is offered again in {provider.Address}");
                    return 0;
                }
                case "info":
                {
                    if (rest.Count == 0 || PackageReference.Parse(rest[0]) is not { Version: null } package)
                        throw new HiveException("larva hive info Author/Name");
                    foreach (var provider in Registries(null, rest.ElementAtOrDefault(1)))
                    {
                        if (provider.Index(package) is not { } index)
                        {
                            Console.WriteLine($"{provider.Address}: no {package.Id}");
                            continue;
                        }
                        Console.WriteLine($"{package.Id} in {provider.Address}:");
                        foreach (var version in index.Versions)
                            Console.WriteLine($"  {version.Version}{(version.Yanked ? " (yanked)" : "")}  {(version.Key is null ? "unsigned" : "signed " + HiveArchive.Short(version.Key))}{(version.Dependencies.Length > 0 ? "  needs " + string.Join(", ", version.Dependencies.Select(d => d.Package + (d.Version.Length > 0 ? "@" + d.Version : ""))) : "")}");
                        return 0;
                    }
                    return 1;
                }
                case "list":
                {
                    var cache = HiveCache.Default();
                    int count = 0;
                    foreach (var (package, version) in cache.Installed())
                    {
                        Console.WriteLine($"{package.Id} {version}");
                        count++;
                    }
                    Console.WriteLine(count == 0 ? $"no packages in {cache.Root}" : $"{count} in {cache.Root}");
                    return 0;
                }
                case "trust":
                {
                    if (rest.Count < 2 || PackageReference.Parse(rest[0]) is not { Version: null } package || rest[1].Length != 64)
                        throw new HiveException("larva hive trust Author/Name fingerprint (64 hex digits, from `larva hive info` or the author)");
                    HiveCache.Default().AddTrusted(package, rest[1].ToLowerInvariant());
                    Console.WriteLine($"{package.Id} may now be signed by {HiveArchive.Short(rest[1])}");
                    return 0;
                }
                default:
                    Console.Error.WriteLine(Usage);
                    return 2;
            }
        }
        catch (HiveException e)
        {
            Console.Error.WriteLine($"larva hive: {e.Message}");
            return 1;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"larva hive: {e.Message}");
            return 1;
        }
    }

    internal static string FindQueen(string? path) =>
        QueenProject.Find(path ?? Directory.GetCurrentDirectory())
        ?? throw new HiveException(path is null ? "no project.queen here" : $"no project at {path}");

    /// <summary>The registries a command asks: the one given, else the project's (if there is one), else this machine's.</summary>
    private static List<HiveProvider> Registries(string? given, string? projectPath)
    {
        if (given is not null)
            return [HiveProvider.Parse(given, Directory.GetCurrentDirectory())];
        var project = QueenProject.Find(projectPath ?? Directory.GetCurrentDirectory()) is null ? null : TryLoadProject(projectPath);
        var providers = project?.Hive.Providers is { Length: > 0 } listed ? listed : HiveSettings.Defaults();
        return [.. providers.Select(p => HiveProvider.Parse(p, project?.Folder ?? Directory.GetCurrentDirectory()))];
    }

    /// <summary>`larva hive search`: what each registry finds; one that cannot be searched is said, and the next one asked.</summary>
    private static int Search(string text, List<HiveProvider> providers)
    {
        const int Most = 50;
        var shown = new HashSet<string>(StringComparer.Ordinal);
        foreach (var provider in providers)
        {
            HiveSearch found;
            try
            {
                found = provider.Search(text, Most);
            }
            catch (HiveException e)
            {
                Console.Error.WriteLine($"larva hive: {e.Message}");
                continue;
            }
            foreach (var package in found.Packages.Where(p => shown.Add(p.Package)))
            {
                string line = $"{package.Package} {package.Version}".TrimEnd();
                // One line each, whatever the description has in it.
                string about = new([.. string.Join(' ', (package.Description ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Where(c => !char.IsControl(c))]);
                Console.WriteLine(about.Length == 0 ? line : $"{line,-40}  {about}");
            }
            Console.WriteLine(found.Total > found.Packages.Length ? $"{found.Packages.Length} of {found.Total} in {provider.Address} (more words find fewer)" : $"{found.Total} in {provider.Address}");
        }
        return shown.Count > 0 ? 0 : 1;
    }

    /// <summary>`larva hive update`: the lock's choices let go (all of them, or those of the packages named) and made again.</summary>
    private static int Update(List<string> arguments)
    {
        // `Author/Name` is also how a folder is written: what is there on disk is the project.
        static bool IsProject(string text) => PackageReference.Parse(text) is null || Directory.Exists(text) || File.Exists(text);
        var named = arguments.Where(a => !IsProject(a)).Select(a => PackageReference.Parse(a)!).ToList();
        if (named.FirstOrDefault(p => p.Version is not null) is { } versioned)
            throw new HiveException($"`{versioned}`: update takes what the project asks for; to change that, `larva hive add {versioned}`");
        string queen = FindQueen(arguments.FirstOrDefault(IsProject));
        var before = HiveLock.Load(Path.GetDirectoryName(Path.GetFullPath(queen))!);
        if (named.FirstOrDefault(p => before?.Find(p.Id) is null) is { } unknown)
            throw new HiveException($"{unknown.Id} is not installed in this project ({HiveLock.FileName} does not name it)");
        var after = InstallAs(queen, null, previous => named.Count == 0 || previous is null ? null
            : new HiveLock { Packages = [.. previous.Packages.Where(e => !named.Any(p => p.Id == e.Package))] });
        int changes = 0;
        foreach (var entry in after.Packages)
        {
            string? old = before?.Find(entry.Package)?.Version;
            if (old == entry.Version)
                continue;
            Console.WriteLine($"  {entry.Package} {(old is null ? "" : old + " -> ")}{entry.Version}");
            changes++;
        }
        foreach (var gone in before?.Packages.Where(e => after.Find(e.Package) is null) ?? [])
        {
            Console.WriteLine($"  {gone.Package} {gone.Version} (no longer needed)");
            changes++;
        }
        Console.WriteLine(changes == 0 ? "every package is at the newest version that fits" : $"{changes} package(s) changed; pinned in {HiveLock.FileName}");
        return 0;
    }

    private static QueenProject? TryLoadProject(string? path)
    {
        try
        {
            return LoadProject(path, resolvePackages: false);
        }
        catch (HiveException)
        {
            return null;
        }
    }

    internal static QueenProject LoadProject(string? path, bool resolvePackages = true)
    {
        var diagnostics = new List<QueenDiagnostic>();
        // Installing reads the project without needing its packages installed yet.
        var project = QueenProject.Load(FindQueen(path), null, diagnostics, resolvePackages ? HiveResolver.Create() : null);
        foreach (var diagnostic in diagnostics.Where(d => d.IsError || d.Code != "QN105"))
            Console.Error.WriteLine(diagnostic);
        return project ?? throw new HiveException("the project has errors");
    }

    internal static HiveInstaller Installer(QueenProject project)
    {
        var providers = project.Hive.Providers.Select(p => HiveProvider.Parse(p, project.Folder)).ToList();
        return new HiveInstaller(HiveCache.For(project.Hive), providers, project.Hive.RequireSignatures, Console.WriteLine);
    }

    /// <summary>Installs the project's packages (and <paramref name="added"/>, one not in the file yet); pins them in hive.lock.</summary>
    private static int Install(string queen, PackageReference? added = null)
    {
        var locked = InstallAs(queen, added, previous => previous);
        foreach (var entry in locked.Packages)
            Console.WriteLine($"  {entry.Package} {entry.Version}{(entry.Key is null ? " (unsigned)" : "")}");
        Console.WriteLine($"installed {locked.Packages.Count} package(s); pinned in {HiveLock.FileName}");
        return 0;
    }

    /// <summary>Installs and writes the lock; <paramref name="keep"/> says which of the previous lock's choices stay.</summary>
    private static HiveLock InstallAs(string queen, PackageReference? added, Func<HiveLock?, HiveLock?> keep)
    {
        // Read without resolving packages: they are what is being installed.
        var project = LoadProject(queen, resolvePackages: false);
        var previous = keep(HiveLock.Load(project.Folder));
        // The project's tools (TOOLS) are pinned in the same lock: `larva hive install` keeps them.
        var packages = project.Packages.Concat(project.Tools.Where(t => !project.Packages.Any(p => p.Id == t.Id))).ToList();
        if (added is not null)
        {
            packages.RemoveAll(p => p.Id == added.Id);
            packages.Add(added);
        }
        // The packages of the projects it depends on (`proj:`, through any depth) are built with it: installed with it,
        // and pinned in this project's lock, which is the one a build of this project reads.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { project.File };
        void Collect(QueenProject dependency)
        {
            if (!seen.Add(dependency.File))
                return;
            foreach (var package in dependency.Packages.Where(p => !packages.Any(known => known.ToString() == p.ToString())))
                packages.Add(package);
            foreach (var below in dependency.Dependencies)
                Collect(below);
        }
        foreach (var dependency in project.Dependencies)
            Collect(dependency);
        var locked = Installer(project).Install(packages, previous);
        locked.Save(project.Folder);
        return locked;
    }

    /// <summary>
    /// Packs the library into bin/: compiled (the default) its sources become a Larva library (<c>Name.dll</c>), packed with
    /// the Larva libraries (<c>assembly:</c>) and native libraries (<c>lib:</c>) it uses; <c>publish: source</c> packs the
    /// sources instead.
    /// </summary>
    private static string Pack(QueenProject project)
    {
        var compilation = project.Compilation;
        string work = Path.Combine(Path.GetTempPath(), $"hive-{Guid.NewGuid():N}");
        try
        {
            if (!project.Hive.PublishSources && project.AllSources() is { Count: > 0 } sources)
            {
                Directory.CreateDirectory(work);
                string library = Path.Combine(work, project.Name + ".dll");
                // Compiled as `larva build` compiles it: with the project's BUILD settings (this machine's defaults fill in
                // what the chunk does not set), not with the defaults alone.
                if (SourceBuild.Lib(["-o", library, .. project.AllLibraries().Where(QueenProject.IsAssembly), .. sources], project.FrontendOptions()) != 0)
                    throw new HiveException($"{project.Name} does not compile: nothing was packed");
            }
            var name = HivePacker.NameOf(project);
            string output = Path.Combine(project.Folder, "bin", $"{name.Name}-{project.FullVersion ?? new SemanticVersion([0])}{HiveArchive.Extension}");
            string? key = project.Hive.SigningKey is { } keyFile
                ? File.Exists(keyFile) ? File.ReadAllText(keyFile) : throw new HiveException($"signing key {keyFile} not found (make one with `larva hive key`)")
                : null;
            var manifest = HivePacker.Pack(project, work, output, compilation.Gc.Mode.ToString().ToLowerInvariant(), key);
            if (key is null)
                Console.WriteLine("note: the package is not signed (set `sign` in HIVE); projects with `verify: strict` refuse it");
            Console.WriteLine($"  {manifest.Files.Length} files, {manifest.Files.Sum(f => f.Size)} bytes before compression");
            return output;
        }
        finally
        {
            if (Directory.Exists(work))
                Directory.Delete(work, recursive: true);
        }
    }

    /// <summary>`larva hive add`: a `package:` entry in the project's DEPS chunk (a DEPS chunk at the end when it has none).</summary>
    private static void AddDependency(string queen, PackageReference package) => AddEntry(queen, "DEPS", "package", package);

    /// <summary>
    /// A <c>key: Author/Name[@version]</c> entry in the project's <paramref name="chunkName"/> chunk (the chunk at the end
    /// when it has none); an entry of that key for the same package is replaced, not repeated.
    /// </summary>
    internal static void AddEntry(string queen, string chunkName, string key, PackageReference package)
    {
        string text = File.ReadAllText(queen);
        // The file's own line endings (its first line's; LF for a file of one line) and whether it ends with one are kept.
        string newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        bool endsWithNewline = text.Length == 0 || text.EndsWith('\n');
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (endsWithNewline && lines.Count > 0)
            lines.RemoveAt(lines.Count - 1);
        int deps = lines.FindIndex(l => l.Trim() == $"chunk {chunkName}:");
        if (deps < 0)
        {
            while (lines.Count > 0 && lines[^1].Trim().Length == 0)
                lines.RemoveAt(lines.Count - 1);
            lines.AddRange(["", $"chunk {chunkName}:", $"   {key}: {package}"]);
        }
        else
        {
            // After the chunk's last entry: the line before the next chunk (or the end), skipping blank lines.
            int end = deps + 1;
            while (end < lines.Count && !lines[end].TrimStart().StartsWith("chunk ", StringComparison.Ordinal))
                end++;
            int last = end - 1;
            while (last > deps && lines[last].Trim().Length == 0)
                last--;
            // The package already there (at another version, or none): its entry is replaced, not repeated.
            int existing = lines.FindIndex(deps + 1, Math.Max(0, last - deps), l =>
                IsEntryOf(l, key, package));
            if (existing >= 0)
            {
                string indent = lines[existing][..(lines[existing].Length - lines[existing].TrimStart().Length)];
                lines[existing] = $"{indent}{key}: {package}{(lines[existing].TrimEnd().EndsWith(',') ? "," : "")}";
                File.WriteAllText(queen, string.Join(newline, lines) + (endsWithNewline ? newline : ""));
                return;
            }
            if (last > deps)
                lines[last] = lines[last].TrimEnd().TrimEnd(',') + ",";
            lines.Insert(last + 1, $"   {key}: {package}");
        }
        File.WriteAllText(queen, string.Join(newline, lines) + (endsWithNewline ? newline : ""));
    }

    /// <summary>Whether a line is the <c>key:</c> entry of <paramref name="package"/> (any version).</summary>
    private static bool IsEntryOf(string line, string key, PackageReference package) =>
        line.Trim().TrimEnd(',').Trim() is var entry && entry.StartsWith(key + ":", StringComparison.Ordinal)
        && PackageReference.Parse(entry[(key.Length + 1)..].Trim())?.Id == package.Id;

    /// <summary>
    /// Takes out of the project's <paramref name="chunkName"/> chunk the <c>key:</c> entry of <paramref name="package"/>
    /// (any version); false when there is none. A chunk left empty goes too.
    /// </summary>
    internal static bool RemoveEntry(string queen, string chunkName, string key, PackageReference package)
    {
        string text = File.ReadAllText(queen);
        string newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        bool endsWithNewline = text.Length == 0 || text.EndsWith('\n');
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (endsWithNewline && lines.Count > 0)
            lines.RemoveAt(lines.Count - 1);
        int start = lines.FindIndex(l => l.Trim() == $"chunk {chunkName}:");
        if (start < 0)
            return false;
        int end = start + 1;
        while (end < lines.Count && !lines[end].TrimStart().StartsWith("chunk ", StringComparison.Ordinal))
            end++;
        int found = lines.FindIndex(start + 1, end - start - 1, l => IsEntryOf(l, key, package));
        if (found < 0)
            return false;
        lines.RemoveAt(found);
        end--;
        // The entry before it ended with a comma because this one followed: the chunk's last entry keeps none.
        int last = end - 1;
        while (last > start && lines[last].Trim().Length == 0)
            last--;
        if (last > start && found > last)
            lines[last] = lines[last].TrimEnd().TrimEnd(',');
        if (last == start)
        {
            // Nothing left in the chunk: it goes, with the blank line before it.
            lines.RemoveRange(start, end - start);
            if (start > 0 && lines[start - 1].Trim().Length == 0)
                lines.RemoveAt(start - 1);
        }
        File.WriteAllText(queen, string.Join(newline, lines) + (endsWithNewline ? newline : ""));
        return true;
    }
}
