using System.Net;
using System.Net.Sockets;
using System.Text;
using Hive;

namespace Larva.Build.Tests;

/// <summary>
/// Hive's registries, installs and cache as a contract: a registry's index as it is written and refused, where a
/// provider's address leads, what a folder registry and a web registry (here a listener on this machine's loopback
/// address: nothing leaves it) answer and refuse, how versions are chosen and installed and every way an install is
/// refused, what the cache keeps, the lock file, and how a project's packages are resolved. Each refusal with its exact
/// message. Registries and caches are folders of a temporary folder, or held in memory.
/// </summary>
public sealed class HiveRegistryTests : IDisposable
{
    private readonly string root = TestEnvironment.TempFolder("hive-registry");

    public void Dispose()
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string At(string relative) => Path.GetFullPath(Path.Combine(root, relative));

    private static PackageReference Ref(string text) => PackageReference.Parse(text)!;

    /// <summary>A registry held in memory: what it answers can be changed between calls.</summary>
    private sealed class Memory(string address) : HiveProvider
    {
        public Dictionary<string, HiveIndex> Indexes { get; } = [];
        public Dictionary<(string Package, string Version), byte[]> Files { get; } = [];
        public List<string> Downloads { get; } = [];
        public Func<PackageReference, HiveIndex?>? Answer { get; set; }

        public override string Address => address;

        public override HiveIndex? Index(PackageReference package) => Answer is { } answer ? answer(package) : Indexes.GetValueOrDefault(package.Id);

        public override byte[] Download(PackageReference package, HiveIndexVersion version)
        {
            Downloads.Add($"{package.Id} {version.Version}");
            return Files[(package.Id, version.Version)];
        }

        public override void Publish(PackageReference package, HiveIndexVersion version, byte[] file, string? publicKey)
        {
            Indexes[package.Id] = Add(Indexes.GetValueOrDefault(package.Id), package, version, publicKey);
            Files[(package.Id, version.Version)] = file;
        }
    }

    /// <summary>The bytes of a package of one object and its project, signed when a key is given.</summary>
    private (byte[] File, HiveManifest Manifest) Package(string id, string version, HiveDependency[]? dependencies = null, string? privatePem = null)
    {
        string folder = At($"made/{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "x.lvo"), $"{id} {version}");
        string needs = dependencies is { Length: > 0 } ? "\nchunk DEPS:\n" + string.Join(",\n", dependencies.Select(d => $"   package: {d.Package}{(d.Version.Length > 0 ? "@" + d.Version : "")}")) + "\n" : "";
        File.WriteAllText(Path.Combine(folder, HivePacker.ProjectFile), $"queen 1.0;\n\nchunk PROJ:\n   name: {Ref(id).Name},\n   type: library\n\nchunk SOURCES:\n   scan: false\n{needs}");
        string file = Path.Combine(folder, "p.hive");
        var manifest = HiveArchive.Create(file, new HiveManifest { Package = id, Version = version, Dependencies = dependencies ?? [] },
            new Dictionary<string, string> { ["lib/x.lvo"] = Path.Combine(folder, "x.lvo"), [HivePacker.ProjectFile] = Path.Combine(folder, HivePacker.ProjectFile) }, privatePem);
        return (File.ReadAllBytes(file), manifest);
    }

    private HiveIndexVersion Publish(HiveProvider provider, string id, string version, HiveDependency[]? dependencies = null, (string PrivatePem, string PublicKey, string Fingerprint)? key = null, bool yanked = false)
    {
        var (file, manifest) = Package(id, version, dependencies, key?.PrivatePem);
        var published = new HiveIndexVersion { Version = version, File = $"{version}/{Ref(id).Name}-{version}.hive", Sha256 = HiveManifest.Hash(file), Key = manifest.Key, Dependencies = dependencies ?? [], Yanked = yanked };
        provider.Publish(Ref(id), published, file, key?.PublicKey);
        return published;
    }

    private HiveCache Cache(string name = "cache") => new(At(name));

    private static string Refused(Action action) => Told.Refused(action);

    // ── the index ──

    [Fact]
    public void An_index_is_written_as_JSON_and_read_back()
    {
        var index = new HiveIndex
        {
            Package = "Acme/Json",
            Keys = { ["f00d"] = "cHVibGlj" },
            Versions =
            {
                new HiveIndexVersion { Version = "1.0.0", File = "1.0.0/Json-1.0.0.hive", Sha256 = new string('a', 64) },
                new HiveIndexVersion { Version = "1.1.0", File = "1.1.0/Json-1.1.0.hive", Sha256 = new string('b', 64), Key = "f00d", Dependencies = [new HiveDependency("Acme/Text", "^1.0")], Yanked = true },
            },
        };
        string expected = """
            {
              "package": "Acme/Json",
              "keys": {
                "f00d": "cHVibGlj"
              },
              "versions": [
                {
                  "version": "1.0.0",
                  "file": "1.0.0/Json-1.0.0.hive",
                  "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                  "dependencies": [],
                  "yanked": false
                },
                {
                  "version": "1.1.0",
                  "file": "1.1.0/Json-1.1.0.hive",
                  "sha256": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                  "key": "f00d",
                  "dependencies": [
                    {
                      "package": "Acme/Text",
                      "version": "^1.0"
                    }
                  ],
                  "yanked": true
                }
              ]
            }
            """;
        Assert.Equal(expected.ReplaceLineEndings("\n"), Encoding.UTF8.GetString(index.ToBytes()).ReplaceLineEndings("\n"));

        var read = HiveIndex.Parse(index.ToBytes(), "Acme/Json");
        Assert.Equal("Acme/Json", read.Package);
        Assert.Equal(index.Keys, read.Keys);
        Assert.Equal(index.Versions.Select(v => (v.Version, v.File, v.Sha256, v.Key, v.Yanked)), read.Versions.Select(v => (v.Version, v.File, v.Sha256, v.Key, v.Yanked)));
        Assert.Equal([new HiveDependency("Acme/Text", "^1.0")], read.Versions[1].Dependencies);
        Assert.Equal(index.ToBytes(), read.ToBytes());
    }

    [Fact]
    public void An_index_that_is_not_one_is_refused()
    {
        Assert.Equal("the index of Acme/Json is empty", Refused(() => HiveIndex.Parse("null"u8.ToArray(), "Acme/Json")));
        Assert.StartsWith("the index of Acme/Json is not valid: ", Refused(() => HiveIndex.Parse("<html>Not found</html>"u8.ToArray(), "Acme/Json")), StringComparison.Ordinal);
        Assert.StartsWith("the index of Acme/Json is not valid: ", Refused(() => HiveIndex.Parse([], "Acme/Json")), StringComparison.Ordinal);
        // What an index must say: its package, and each version its number, file and hash.
        Assert.StartsWith("the index of Acme/Json is not valid: ", Refused(() => HiveIndex.Parse("{}"u8.ToArray(), "Acme/Json")), StringComparison.Ordinal);
        Assert.StartsWith("the index of Acme/Json is not valid: ", Refused(() => HiveIndex.Parse("""{ "package": "Acme/Json", "keys": {}, "versions": [ { "version": "1.0" } ] }"""u8.ToArray(), "Acme/Json")), StringComparison.Ordinal);
    }

    // ── providers ──

    [Fact]
    public void A_provider_is_a_folder_or_an_https_address()
    {
        Directory.CreateDirectory(At("project/registry"));
        string project = At("project");
        static string Folder(HiveProvider provider) => Assert.IsType<HiveFolderProvider>(provider).Address;
        static string Web(HiveProvider provider) => Assert.IsType<HiveHttpProvider>(provider).Address;

        // A folder: relative to the project, `file:` and a path or a file URL's, a path that starts with a dot or is rooted, or a folder that is there.
        Assert.Equal(At("project/registry"), Folder(HiveProvider.Parse("registry", project)));
        Assert.Equal(At("registry"), Folder(HiveProvider.Parse("../registry", project)));
        Assert.Equal(At("project/gone"), Folder(HiveProvider.Parse("./gone", project)));
        Assert.Equal(At("project/.hive"), Folder(HiveProvider.Parse(" .hive ", project)));
        Assert.Equal(At("elsewhere"), Folder(HiveProvider.Parse(At("elsewhere"), project)));
        Assert.Equal(At("registry"), Folder(HiveProvider.Parse("file:../registry", project)));
        Assert.Equal(At("project/antril.org/hive"), Folder(HiveProvider.Parse("FILE:antril.org/hive", project)));
        Assert.Equal(At("elsewhere"), Folder(HiveProvider.Parse("file:///" + At("elsewhere").Replace('\\', '/'), project)));

        // The web: with its scheme, or a host and a path (read as https).
        Assert.Equal("https://antril.org/hive/", Web(HiveProvider.Parse("antril.org/hive", project)));
        Assert.Equal("https://antril.org/hive/", Web(HiveProvider.Parse("https://antril.org/hive//", project)));
        Assert.Equal("https://www.antril.org/hive-api/", Web(HiveProvider.Parse("HTTPS://www.antril.org/hive-api", project)));
        Assert.Equal("https://gone/", Web(HiveProvider.Parse("gone", project)));
        // Plain http only to this machine.
        Assert.Equal("http://localhost:8080/", Web(HiveProvider.Parse("http://localhost:8080", project)));
        Assert.Equal("http://127.0.0.1/hive/", Web(HiveProvider.Parse("http://127.0.0.1/hive", project)));
        Assert.Equal("`http://antril.org/hive/`: registries are reached over https (plain http only on this machine)", Refused(() => HiveProvider.Parse("http://antril.org/hive", project)));
        Assert.Equal("`ftp://antril.org/hive`: registries are reached over https (plain http only on this machine)", Refused(() => new HiveHttpProvider(new Uri("ftp://antril.org/hive"))));
    }

    [Fact]
    public void The_folder_after_file_is_a_path_or_a_file_URLs()
    {
        Assert.Equal("../registry", HiveProvider.FilePath("../registry"));
        Assert.Equal("/srv/hive", HiveProvider.FilePath("/srv/hive"));
        Assert.Equal("C:/hive", HiveProvider.FilePath("C:/hive"));
        Assert.Equal("/srv/hive", HiveProvider.FilePath("///srv/hive"));
        Assert.Equal("C:/hive", HiveProvider.FilePath("///C:/hive"));
        Assert.Equal("C:/hive", HiveProvider.FilePath("/C:/hive"));
        Assert.Equal("c:\\hive", HiveProvider.FilePath("///c:\\hive"));
        Assert.Equal("/C", HiveProvider.FilePath("/C"));
        Assert.Equal("", HiveProvider.FilePath("//"));
        Assert.Equal("", HiveProvider.FilePath(""));
    }

    [Fact]
    public void A_folder_registry_keeps_an_index_and_the_files_of_each_package()
    {
        var registry = new HiveFolderProvider(At("registry"));
        Assert.Equal(At("registry"), registry.Address);
        Assert.Null(registry.Index(Ref("T/X")));

        var key = HiveKeys.Generate();
        var second = Publish(registry, "T/X", "1.10.0", key: key);
        var first = Publish(registry, "T/X", "1.2.0", [new HiveDependency("T/Y", "^1.0")], key);
        Publish(registry, "T/X", "0.9", key: key);
        // By version, oldest first, whatever the order they were published in; the key once.
        var index = registry.Index(Ref("T/X"))!;
        Assert.Equal("T/X", index.Package);
        Assert.Equal(["0.9", "1.2.0", "1.10.0"], index.Versions.Select(v => v.Version));
        Assert.Equal(new Dictionary<string, string> { [key.Fingerprint] = key.PublicKey }, index.Keys);
        Assert.Equal([new HiveDependency("T/Y", "^1.0")], index.Versions[1].Dependencies);
        Assert.Equal(["0.9", "1.10.0", "1.2.0", "index.json"], Directory.EnumerateFileSystemEntries(At("registry/T/X")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(index.ToBytes(), File.ReadAllBytes(At("registry/T/X/index.json")));

        byte[] file = registry.Download(Ref("T/X"), first);
        Assert.Equal(first.Sha256, HiveManifest.Hash(file));
        Assert.Equal(File.ReadAllBytes(At("registry/T/X/1.2.0/X-1.2.0.hive")), file);
        Assert.NotEqual(first.Sha256, second.Sha256);
        // Another package of the registry is another folder.
        Assert.Null(registry.Index(Ref("T/Y")));
        Assert.Null(registry.Index(Ref("U/X")));
    }

    [Fact]
    public void A_registry_does_not_take_a_version_twice_or_a_change_of_signer()
    {
        var registry = new HiveFolderProvider(At("registry"));
        var key = HiveKeys.Generate();
        var other = HiveKeys.Generate();
        Publish(registry, "T/Signed", "1.0.0", key: key);
        Publish(registry, "T/Plain", "1.0.0");
        byte[] before = File.ReadAllBytes(At("registry/T/Signed/index.json"));

        Assert.Equal("T/Signed 1.0.0 is already published: publish a new version", Refused(() => Publish(registry, "T/Signed", "1.0.0", key: key)));
        Assert.Equal($"T/Signed is signed with other keys ({key.Fingerprint[..16]}): sign it with one of them", Refused(() => Publish(registry, "T/Signed", "1.1.0", key: other)));
        Assert.Equal("T/Signed is signed: an unsigned version cannot be added (set `sign` in HIVE)", Refused(() => Publish(registry, "T/Signed", "1.1.0")));
        // A version that names a key comes with that key.
        var (file, manifest) = Package("T/Signed", "1.2.0", privatePem: key.PrivatePem);
        var named = new HiveIndexVersion { Version = "1.2.0", File = "1.2.0/Signed-1.2.0.hive", Sha256 = HiveManifest.Hash(file), Key = manifest.Key };
        Assert.Equal("the package's key does not match the key it is published with", Refused(() => registry.Publish(Ref("T/Signed"), named, file, null)));
        Assert.Equal("the package's key does not match the key it is published with", Refused(() => registry.Publish(Ref("T/Signed"), named, file, other.PublicKey)));
        // Nothing of what was refused is in the registry.
        Assert.Equal(before, File.ReadAllBytes(At("registry/T/Signed/index.json")));
        Assert.Equal(["1.0.0", "index.json"], Directory.EnumerateFileSystemEntries(At("registry/T/Signed")).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // A package with no key takes a signed version: its first key.
        Publish(registry, "T/Plain", "1.1.0", key: key);
        Assert.Equal([key.Fingerprint], registry.Index(Ref("T/Plain"))!.Keys.Keys);
        // The same key again.
        Publish(registry, "T/Signed", "1.1.0", key: key);
        Assert.Single(registry.Index(Ref("T/Signed"))!.Keys);
    }

    [Fact]
    public void A_folder_registry_refuses_what_its_index_should_not_say()
    {
        var registry = new HiveFolderProvider(At("registry"));
        Publish(registry, "T/X", "1.0.0");
        var listed = registry.Index(Ref("T/X"))!.Versions[0];
        foreach (string file in new[] { "../../../secret.txt", "/etc/passwd", "C:/Windows/win.ini", "..\\x.hive", "", "hive.json" })
            Assert.Equal($"the index of T/X names an unsafe file: `{file}`", Refused(() => registry.Download(Ref("T/X"), listed with { File = file })));
        Assert.Equal("the registry lists T/X 1.0.0 but does not have its file", Refused(() => registry.Download(Ref("T/X"), listed with { File = "1.0.0/Gone.hive" })));

        File.WriteAllText(At("registry/T/X/index.json"), "<html>");
        Assert.StartsWith("the index of T/X is not valid: ", Refused(() => registry.Index(Ref("T/X"))), StringComparison.Ordinal);
        File.WriteAllText(At("registry/T/X/index.json"), "null");
        Assert.Equal("the index of T/X is empty", Refused(() => registry.Index(Ref("T/X"))));
    }

    // ── choosing and installing ──

    [Fact]
    public void An_install_chooses_fetches_and_pins_each_package()
    {
        var registry = new Memory("mem");
        var key = HiveKeys.Generate();
        var b10 = Publish(registry, "T/B", "1.0.0", key: key);
        var b13 = Publish(registry, "T/B", "1.3.0", key: key);
        Publish(registry, "T/B", "2.0.0", key: key);
        var a = Publish(registry, "T/A", "1.0.0", [new HiveDependency("T/B", "^1.1")], key);
        var cache = Cache();
        var log = new List<string>();

        var locked = new HiveInstaller(cache, [registry], requireSignatures: true, log.Add).Install([Ref("T/A")], null);
        // In order of name; each with the file's hash, its signer, where it came from and what it needs.
        Assert.Equal([
                new HiveLockEntry("T/A", "1.0.0", a.Sha256, key.Fingerprint, "mem", a.Dependencies).ToString(),
                new HiveLockEntry("T/B", "1.3.0", b13.Sha256, key.Fingerprint, "mem", []).ToString(),
            ],
            locked.Packages.Select(p => p.ToString()));
        Assert.Equal([new HiveDependency("T/B", "^1.1")], locked.Find("T/A")!.Dependencies);
        Assert.Equal(1, locked.Format);
        Assert.Null(locked.Find("T/C"));
        Assert.Equal(["  fetching T/A 1.0.0 from mem", "  fetching T/B 1.3.0 from mem"], log);
        Assert.Equal(["T/A 1.0.0", "T/B 1.3.0"], registry.Downloads);
        Assert.True(cache.Has(Ref("T/B"), "1.3.0", b13.Sha256));
        Assert.Equal([key.Fingerprint], cache.Pinned(Ref("T/A")));

        // Again: what the cache has is not fetched.
        log.Clear();
        var again = new HiveInstaller(cache, [registry], true, log.Add).Install([Ref("T/A")], locked);
        Assert.Equal(locked.Packages.Select(p => p.ToString()), again.Packages.Select(p => p.ToString()));
        Assert.Empty(log);
        Assert.Equal(2, registry.Downloads.Count);

        // A lock's choice is kept while it fits, and let go when it does not.
        var kept = new HiveLock { Packages = [new HiveLockEntry("T/B", "1.0.0", b10.Sha256, key.Fingerprint, "mem", [])] };
        Assert.Equal("1.0.0", new HiveInstaller(cache, [registry], true).Install([Ref("T/B@^1.0")], kept).Find("T/B")!.Version);
        Assert.Equal("1.3.0", new HiveInstaller(cache, [registry], true).Install([Ref("T/A")], kept).Find("T/B")!.Version);
        Assert.Equal("2.0.0", new HiveInstaller(cache, [registry], true).Install([Ref("T/B")], null).Find("T/B")!.Version);
        // Nothing to install.
        Assert.Empty(new HiveInstaller(cache, [registry], true).Install([], null).Packages);
    }

    [Fact]
    public void A_lock_says_its_format_and_a_later_one_is_refused()
    {
        string folder = Directory.CreateTempSubdirectory("hive-lock").FullName;
        try
        {
            HiveLock? Read(string text)
            {
                File.WriteAllText(Path.Combine(folder, HiveLock.FileName), text);
                return HiveLock.Load(folder);
            }
            Assert.Null(HiveLock.Load(folder));
            new HiveLock { Packages = [new HiveLockEntry("T/A", "1.0.0", "00", null, "mem", [])] }.Save(folder);
            Assert.Contains($"\"format\": {HiveLock.CurrentFormat}", File.ReadAllText(Path.Combine(folder, HiveLock.FileName)));
            Assert.Equal("1.0.0", HiveLock.Load(folder)!.Find("T/A")!.Version);
            // One that says no format is in the first; what a later Larva adds without a new format is let be.
            Assert.Equal(1, Read("""{ "packages": [] }""")!.Format);
            Assert.Equal(1, Read("""{ "format": 0, "packages": [] }""")!.Format);
            Assert.Empty(Read("""{ "format": 1, "packages": [], "later": true }""")!.Packages);
            Assert.Equal("hive.lock is in format 2; this Hive reads up to 1: update Larva", Refused(() => Read("""{ "format": 2, "packages": [] }""")));
            Assert.Equal("hive.lock is empty", Refused(() => Read("null")));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Requirements_no_version_meets_are_explained()
    {
        var registry = new Memory("mem");
        Publish(registry, "T/B", "1.0.0");
        Publish(registry, "T/B", "1.1.0");
        Publish(registry, "T/B", "3.0.0", yanked: true);
        Publish(registry, "T/A", "1.0.0", [new HiveDependency("T/B", "^1.1")]);
        var installer = new HiveInstaller(Cache(), [registry], requireSignatures: false);
        // What the project asks and what the packages chosen so far ask, each named.
        Assert.Equal("no version of T/B in mem fits every requirement: the project wants 1.0; T/A 1.0.0 wants ^1.1 (published: 1.0.0, 1.1.0, 3.0.0 (yanked))",
            Refused(() => installer.Install([Ref("T/A"), Ref("T/B@1.0")], null)));
        Assert.Equal("no version of T/B in mem fits every requirement: the project wants >=2.0 (published: 1.0.0, 1.1.0, 3.0.0 (yanked))",
            Refused(() => installer.Install([Ref("T/A"), Ref("T/B@>=2.0")], null)));
        Assert.Equal("no version of T/B in mem fits every requirement: the project wants 1.5 (published: 1.0.0, 1.1.0, 3.0.0 (yanked))", Refused(() => installer.Install([Ref("T/B@1.5")], null)));
    }

    [Fact]
    public void A_yanked_version_is_installed_only_when_a_lock_names_it()
    {
        var registry = new Memory("mem");
        Publish(registry, "T/B", "1.0.0");
        var yanked = Publish(registry, "T/B", "1.1.0", yanked: true);
        Publish(registry, "T/Only", "1.0.0", yanked: true);
        var installer = new HiveInstaller(Cache(), [registry], requireSignatures: false);
        Assert.Equal("1.0.0", installer.Install([Ref("T/B")], null).Find("T/B")!.Version);
        var locked = new HiveLock { Packages = [new HiveLockEntry("T/B", "1.1.0", yanked.Sha256, null, "mem", [])] };
        Assert.Equal("1.1.0", installer.Install([Ref("T/B")], locked).Find("T/B")!.Version);
        Assert.Equal("no version of T/Only in mem fits every requirement: the project wants any (published: 1.0.0 (yanked))", Refused(() => installer.Install([Ref("T/Only")], null)));
    }

    [Fact]
    public void A_pre_release_is_installed_only_when_one_is_asked_for()
    {
        var registry = new Memory("mem");
        foreach (string version in new[] { "1.0.0", "1.1.0-rc.2", "1.1.0-rc.10", "1.1.0-beta" })
            Publish(registry, "T/B", version);
        Publish(registry, "T/New", "0.1.0-alpha");
        Publish(registry, "T/Any", "1.0.0", [new HiveDependency("T/B", "")]);
        Assert.Equal(["1.0.0", "1.1.0-beta", "1.1.0-rc.2", "1.1.0-rc.10"], registry.Index(Ref("T/B"))!.Versions.Select(v => v.Version));
        string Chosen(params string[] wanted) => new HiveInstaller(Cache(), [registry], requireSignatures: false).Install([.. wanted.Select(Ref)], null).Find("T/B")!.Version;
        Assert.Equal("1.0.0", Chosen("T/B"));
        Assert.Equal("1.0.0", Chosen("T/B@^1.0"));
        Assert.Equal("1.1.0-rc.10", Chosen("T/B@^1.1.0-beta"));
        Assert.Equal("1.1.0-rc.2", Chosen("T/B@1.1.0-rc.2"));
        // A package that takes any version takes the pre-release the project asks for.
        Assert.Equal("1.1.0-rc.10", Chosen("T/Any", "T/B@^1.1.0-rc.1"));
        Assert.Equal("no version of T/New in mem fits every requirement: the project wants any (published: 0.1.0-alpha)",
            Refused(() => new HiveInstaller(Cache(), [registry], false).Install([Ref("T/New")], null)));
        // Both are installed now; a build that wants any takes the release, newest first otherwise.
        Assert.Equal(["1.1.0-rc.10", "1.1.0-rc.2", "1.0.0"], Cache().Versions(Ref("T/B")));
    }

    [Fact]
    public void A_folder_registry_is_searched_by_name_and_description_and_withdraws_versions()
    {
        var folder = new HiveFolderProvider(At("found"));
        void Add(string id, string version, string? about) => folder.Publish(Ref(id), new HiveIndexVersion { Version = version, File = $"{version}/x.hive", Sha256 = new string('0', 64), Description = about }, [1], null);
        Add("Ana/Json", "1.0", "Reads text");
        Add("Ana/Json", "2.0.0-rc.1", "Reads JSON");
        Add("Bob/Tables", "0.1", "Tables from json and csv");
        Add("Bob/Plain", "3.0", null);
        string Found(string text, int limit = 10) => folder.Search(text, limit) is var found ? string.Join(", ", found.Packages.Select(p => $"{p.Package} {p.Version}")) + $" of {found.Total}" : "";
        Assert.Equal("Ana/Json 1.0, Bob/Tables 0.1 of 2", Found("json"));
        Assert.Equal("Bob/Tables 0.1 of 1", Found("bob CSV"));
        Assert.Equal("Ana/Json 1.0, Bob/Plain 3.0, Bob/Tables 0.1 of 3", Found(""));
        Assert.Equal("Ana/Json 1.0 of 3", Found(" ", 1));
        Assert.Equal(" of 0", Found("nothing"));

        folder.SetYanked(Ref("Ana/Json"), "1.0", yanked: true);
        Assert.Equal([true, false], folder.Index(Ref("Ana/Json"))!.Versions.Select(v => v.Yanked));
        Assert.Equal("Ana/Json 2.0.0-rc.1 of 1", Found("ana"));
        folder.SetYanked(Ref("Ana/Json"), "1.0", yanked: false);
        Assert.Equal("Ana/Json 1.0 of 1", Found("ana"));
        Assert.Equal($"Ana/Json has no version 9.0 in {At("found")}", Refused(() => folder.SetYanked(Ref("Ana/Json"), "9.0", true)));
        Assert.Equal($"{At("found")} has no Ana/Gone", Refused(() => folder.SetYanked(Ref("Ana/Gone"), "1.0", true)));
        Assert.Equal($"{At("nowhere")} is not a folder", Refused(() => new HiveFolderProvider(At("nowhere")).Search("", 1)));
    }

    [Fact]
    public void A_web_registry_is_searched_and_withdraws_versions_with_the_token()
    {
        using var server = new Server { Answer = _ => (200, "OK", """{ "packages": [{ "package": "T/X", "version": "1.0.0", "description": "An X" }, { "package": "T/Y" }], "total": 7, "later": 1 }"""u8.ToArray()) };
        var registry = new HiveHttpProvider(server.Root);
        var found = registry.Search("a b&c", 2);
        Assert.Equal([new HiveFound("T/X", "1.0.0", "An X"), new HiveFound("T/Y", null, null)], found.Packages);
        Assert.Equal(7, found.Total);
        Assert.Equal("GET /hive/search?q=a%20b%26c&take=2", $"{server.Requests[0].Method} {server.Requests[0].Path}");
        server.Answer = _ => (200, "OK", "{}"u8.ToArray());
        Assert.Equal($"what {server.Root} found is not valid", Refused(() => registry.Search("", 2)));
        server.Answer = _ => (200, "OK", """{ "packages": [{ "package": "../x" }], "total": 1 }"""u8.ToArray());
        Assert.Equal($"what {server.Root} found is not valid", Refused(() => registry.Search("", 2)));
        server.Answer = _ => (200, "OK", """{ "packages": [{ "package": "T/X", "version": "1.0\u001b[2J" }], "total": 1 }"""u8.ToArray());
        Assert.Equal($"what {server.Root} found is not valid", Refused(() => registry.Search("", 2)));
        server.Answer = _ => (404, "Not Found", []);
        Assert.Equal($"{server.Root} cannot be searched (a registry made of files has no search)", Refused(() => registry.Search("", 2)));

        const string variable = "HIVE_TOKEN_127_0_0_1";
        string? before = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, "a test token");
            server.Answer = _ => (200, "OK", "{}"u8.ToArray());
            registry.SetYanked(Ref("T/X"), "1.0.0", yanked: true);
            registry.SetYanked(Ref("T/X"), "1.0.0", yanked: false);
            Assert.Equal(["POST /hive/T/X/1.0.0/yank", "POST /hive/T/X/1.0.0/unyank"], server.Requests.TakeLast(2).Select(r => $"{r.Method} {r.Path}"));
            Assert.Equal("Bearer a test token", server.Requests[^1].Headers["Authorization"]);
            server.Answer = _ => (404, "T/X has no version 9.0", []);
            Assert.Equal("T/X 9.0: 404 T/X has no version 9.0", Refused(() => registry.SetYanked(Ref("T/X"), "9.0", true)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, before);
        }
    }

    [Fact]
    public void Requirements_that_go_round_in_circles_are_refused()
    {
        // X 2.0 needs Y 1.0, which needs X 1.0, which needs nothing: no choice stays put.
        var registry = new Memory("mem");
        Publish(registry, "T/X", "1.0.0");
        Publish(registry, "T/X", "2.0.0", [new HiveDependency("T/Y", "1.0.0")]);
        Publish(registry, "T/Y", "1.0.0", [new HiveDependency("T/X", "1.0.0")]);
        var cache = Cache();
        Assert.Equal("the packages' requirements do not settle on one choice", Refused(() => new HiveInstaller(cache, [registry], false).Install([Ref("T/X")], null)));
        Assert.Empty(registry.Downloads);
        Assert.Empty(cache.Installed());
    }

    [Fact]
    public void Registries_are_asked_in_order_and_what_each_says_is_told_when_none_has_the_package()
    {
        var empty = new Memory("first");
        var broken = new Memory("second") { Answer = p => throw new HiveException($"the index of {p.Id} is not valid: boom") };
        var good = new Memory("third");
        var late = new Memory("fourth");
        Publish(good, "T/X", "1.0.0");
        Publish(late, "T/X", "9.0.0");
        var locked = new HiveInstaller(Cache(), [empty, broken, good, late], false).Install([Ref("T/X")], null);
        // The first that has it, whatever a later one has.
        Assert.Equal(("1.0.0", "third"), (locked.Find("T/X")!.Version, locked.Find("T/X")!.Provider));
        Assert.Empty(late.Downloads);

        Assert.Equal("T/Gone not found: first does not have it; the index of T/Gone is not valid: boom; third does not have it; fourth does not have it",
            Refused(() => new HiveInstaller(Cache(), [empty, broken, good, late], false).Install([Ref("T/Gone")], null)));
        Assert.Equal("T/Gone not found: ", Refused(() => new HiveInstaller(Cache(), [], false).Install([Ref("T/Gone")], null)));
        // A registry that answers with another package's index.
        var lying = new Memory("liar") { Answer = _ => good.Indexes["T/X"] };
        Assert.Equal("T/Other not found: liar answered for T/Other with the index of T/X", Refused(() => new HiveInstaller(Cache(), [lying], false).Install([Ref("T/Other")], null)));
    }

    [Fact]
    public void A_file_that_is_not_what_its_index_says_is_refused()
    {
        var registry = new Memory("mem");
        var key = HiveKeys.Generate();
        Publish(registry, "T/X", "1.0.0", key: key);
        Publish(registry, "T/Y", "1.0.0", key: key);
        var cache = Cache();
        HiveLock Install(string package = "T/X", bool strict = true) => new HiveInstaller(cache, [registry], strict).Install([Ref(package)], null);

        // Other bytes than the hash the index gives.
        byte[] good = registry.Files[("T/X", "1.0.0")];
        registry.Files[("T/X", "1.0.0")] = [.. good, 0];
        Assert.Equal("T/X 1.0.0 from mem does not match the hash its index gives: refusing it", Refused(() => Install()));
        registry.Files[("T/X", "1.0.0")] = [];
        Assert.Equal("T/X 1.0.0 from mem does not match the hash its index gives: refusing it", Refused(() => Install()));
        registry.Files[("T/X", "1.0.0")] = good;

        // Another package's file under this one's name, with its own hash in the index.
        var index = registry.Indexes["T/X"];
        var listed = index.Versions[0];
        byte[] other = registry.Files[("T/Y", "1.0.0")];
        registry.Files[("T/X", "1.0.0")] = other;
        index.Versions[0] = listed with { Sha256 = HiveManifest.Hash(other) };
        Assert.Equal("mem gave T/Y 1.0.0 for T/X 1.0.0", Refused(() => Install()));
        // The right package, another version.
        var (newer, _) = Package("T/X", "1.0.1", privatePem: key.PrivatePem);
        registry.Files[("T/X", "1.0.0")] = newer;
        index.Versions[0] = listed with { Sha256 = HiveManifest.Hash(newer) };
        Assert.Equal("mem gave T/X 1.0.1 for T/X 1.0.0", Refused(() => Install()));

        // A key the index names and does not give, or gives another key for.
        registry.Files[("T/X", "1.0.0")] = good;
        index.Versions[0] = listed;
        index.Keys.Clear();
        Assert.Equal($"T/X 1.0.0 is signed by key {key.Fingerprint[..16]}, which its index does not give", Refused(() => Install()));
        index.Keys[key.Fingerprint] = HiveKeys.Generate().PublicKey;
        Assert.Equal($"T/X 1.0.0 is signed by key {key.Fingerprint[..16]}, which its index does not give", Refused(() => Install(strict: false)));
        // Nothing of all that was installed or trusted.
        Assert.Empty(cache.Installed());
        Assert.Empty(cache.Pinned(Ref("T/X")));
        index.Keys[key.Fingerprint] = key.PublicKey;
        Assert.Equal("1.0.0", Install().Find("T/X")!.Version);
    }

    [Fact]
    public void Signatures_are_required_unless_the_project_says_hashes_are_enough()
    {
        var registry = new Memory("mem");
        var key = HiveKeys.Generate();
        Publish(registry, "T/Plain", "1.0.0");
        Publish(registry, "T/Signed", "1.0.0", key: key);
        var cache = Cache();
        Assert.Equal("T/Plain 1.0.0 is not signed: its index gives no key for it (`verify: hashes` in HIVE accepts unsigned packages)",
            Refused(() => new HiveInstaller(cache, [registry], requireSignatures: true).Install([Ref("T/Plain")], null)));
        var locked = new HiveInstaller(cache, [registry], requireSignatures: false).Install([Ref("T/Plain"), Ref("T/Signed")], null);
        Assert.Equal([null, key.Fingerprint], locked.Packages.Select(p => p.Key));
        Assert.Empty(cache.Pinned(Ref("T/Plain")));

        // Once installed with a key, an unsigned version is refused under either policy.
        var stripped = new Memory("stripped");
        Publish(stripped, "T/Signed", "1.1.0");
        Assert.Equal($"T/Signed 1.1.0 is not signed, but T/Signed was installed with key {key.Fingerprint[..16]}: refusing it",
            Refused(() => new HiveInstaller(cache, [stripped], requireSignatures: false).Install([Ref("T/Signed")], null)));
        // And another key's, until it is trusted.
        var other = HiveKeys.Generate();
        var swapped = new Memory("swapped");
        Publish(swapped, "T/Signed", "1.2.0", key: other);
        Assert.Equal($"T/Signed 1.2.0 is signed by key {other.Fingerprint[..16]}, not by the key it was installed with ({key.Fingerprint[..16]}). If its author changed keys, accept the new one with `hive trust T/Signed {other.Fingerprint}`",
            Refused(() => new HiveInstaller(cache, [swapped], requireSignatures: true).Install([Ref("T/Signed")], null)));
        cache.AddTrusted(Ref("T/Signed"), other.Fingerprint);
        Assert.Equal("1.2.0", new HiveInstaller(cache, [swapped], true).Install([Ref("T/Signed")], null).Find("T/Signed")!.Version);
    }

    [Fact]
    public void A_restore_installs_exactly_what_the_lock_pins()
    {
        var registry = new Memory("mem");
        var key = HiveKeys.Generate();
        var b10 = Publish(registry, "T/B", "1.0.0", key: key);
        Publish(registry, "T/B", "1.3.0", key: key);
        var a = Publish(registry, "T/A", "1.0.0", [new HiveDependency("T/B", "^1.0")], key);
        var locked = new HiveLock { Packages = [new HiveLockEntry("T/A", "1.0.0", a.Sha256, key.Fingerprint, "mem", a.Dependencies), new HiveLockEntry("T/B", "1.0.0", b10.Sha256, key.Fingerprint, "mem", [])] };
        var cache = Cache();
        new HiveInstaller(cache, [registry], true).Restore(locked);
        // The versions the lock names, not the newest.
        Assert.Equal(["T/A 1.0.0", "T/B 1.0.0"], cache.Installed().Select(i => $"{i.Package.Id} {i.Version}"));
        Assert.Equal(["T/A 1.0.0", "T/B 1.0.0"], registry.Downloads);
        new HiveInstaller(cache, [registry], true).Restore(locked);
        Assert.Equal(2, registry.Downloads.Count);
        new HiveInstaller(cache, [registry], true).Restore(new HiveLock());

        HiveLock With(HiveLockEntry entry) => new() { Packages = [entry] };
        Assert.Equal("mem no longer has T/B 9.9.9", Refused(() => new HiveInstaller(Cache("c2"), [registry], true).Restore(With(locked.Find("T/B")! with { Version = "9.9.9" }))));
        Assert.Equal("T/B 1.0.0 in mem is not the file hive.lock pinned: refusing it", Refused(() => new HiveInstaller(Cache("c2"), [registry], true).Restore(With(locked.Find("T/B")! with { Sha256 = new string('0', 64) }))));
        Assert.Equal("hive.lock names `not a package`", Refused(() => new HiveInstaller(Cache("c2"), [registry], true).Restore(With(locked.Find("T/B")! with { Package = "not a package" }))));
        Assert.Equal("T/Gone not found: mem does not have it", Refused(() => new HiveInstaller(Cache("c2"), [registry], true).Restore(With(locked.Find("T/B")! with { Package = "T/Gone" }))));
        Assert.Empty(Cache("c2").Installed());
    }

    [Fact]
    public void An_index_whose_dependency_is_not_a_package_is_refused()
    {
        var registry = new Memory("mem");
        Publish(registry, "T/X", "1.0.0");
        registry.Indexes["T/X"].Versions[0] = registry.Indexes["T/X"].Versions[0] with { Dependencies = [new HiveDependency("not a package", "")] };
        Refused(() => new HiveInstaller(Cache(), [registry], false).Install([Ref("T/X")], null));
    }

    // ── the cache ──

    [Fact]
    public void The_cache_is_a_folder_of_packages_by_author_name_and_version()
    {
        var cache = Cache();
        Assert.Equal(At("cache"), cache.Root);
        var package = Ref("Acme/Json.Net");
        string hash = HiveManifest.Hash(Encoding.UTF8.GetBytes("Acme/Json.Net"))[..8];
        Assert.Equal(At($"cache/packages/acme/json.net-{hash}"), cache.PackageFolder(package));
        Assert.Equal(At($"cache/packages/acme/json.net-{hash}/1.2.0"), cache.Folder(package, "1.2.0"));
        Assert.Equal(".sha256", HiveCache.StampFile);
        // Nothing installed: nothing found, nothing thrown.
        Assert.Null(cache.Project(package, "1.2.0"));
        Assert.Null(cache.Stamp(package, "1.2.0"));
        Assert.False(cache.Has(package, "1.2.0", new string('0', 64)));
        Assert.Empty(cache.Versions(package));
        Assert.Empty(cache.Installed());
        Assert.Empty(cache.Pinned(package));
        Assert.False(Directory.Exists(cache.Root));

        // The user's cache is where HIVE_CACHE says (here, the run's temporary folder); a project's own, where its HIVE chunk says.
        Assert.Equal(Path.GetFullPath(Environment.GetEnvironmentVariable("HIVE_CACHE")!), HiveCache.Default().Root);
        Assert.Equal(HiveCache.Default().Root, HiveCache.For(new HiveSettings()).Root);
        Assert.Equal(At("own"), HiveCache.For(new HiveSettings { Cache = At("own") }).Root);
    }

    [Fact]
    public void The_cache_lists_the_versions_that_are_installed_whole_newest_first()
    {
        var registry = new Memory("mem");
        foreach (string version in new[] { "1.2.0", "1.10.0", "0.9", "2.0.0" })
            Publish(registry, "T/X", version);
        var cache = Cache();
        var package = Ref("T/X");
        foreach (string version in new[] { "1.2.0", "1.10.0", "0.9" })
            new HiveInstaller(cache, [registry], false).Install([Ref($"T/X@{version}")], null);
        Assert.Equal(["1.10.0", "1.2.0", "0.9"], cache.Versions(package));
        Assert.Equal(Path.Combine(cache.Folder(package, "0.9"), "package.queen"), cache.Project(package, "0.9"));
        Assert.Equal(registry.Indexes["T/X"].Versions.Single(v => v.Version == "0.9").Sha256, cache.Stamp(package, "0.9"));
        Assert.True(cache.Has(package, "0.9", cache.Stamp(package, "0.9")!.ToUpperInvariant()));
        // A stamp another process holds cannot be read: as if it were not installed (and nothing is thrown).
        using (new FileStream(Path.Combine(cache.Folder(package, "0.9"), HiveCache.StampFile), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Null(cache.Stamp(package, "0.9"));
            Assert.False(cache.Has(package, "0.9", registry.Indexes["T/X"].Versions.Single(v => v.Version == "0.9").Sha256));
        }

        // What is not an installed version is not one: a folder half unpacked, one that is no version, one with no manifest or no project.
        string folder = cache.PackageFolder(package);
        Directory.CreateDirectory(Path.Combine(folder, "3.0.0.abc.partial"));
        Directory.CreateDirectory(Path.Combine(folder, "notes"));
        Directory.CreateDirectory(Path.Combine(folder, "4.0.0"));
        File.WriteAllText(Path.Combine(folder, "5.0.0"), "a file");
        File.Delete(Path.Combine(cache.Folder(package, "1.10.0"), "hive.json"));
        File.Delete(Path.Combine(cache.Folder(package, "1.2.0"), "package.queen"));
        Assert.Equal(["0.9"], cache.Versions(package));
        Assert.Null(cache.Project(package, "1.10.0"));
        Assert.Null(cache.Project(package, "4.0.0"));
        Assert.False(cache.Has(package, "1.10.0", cache.Stamp(package, "1.10.0")!));
        Assert.Equal([("T/X", "0.9")], cache.Installed().Select(i => (i.Package.Id, i.Version)));
    }

    [Fact]
    public void Installed_packages_are_named_by_their_manifests_and_what_cannot_be_read_is_skipped()
    {
        var registry = new Memory("mem");
        Publish(registry, "Acme/Json", "1.0.0");
        Publish(registry, "acme/json", "2.0.0");
        Publish(registry, "Acme/Text", "1.0.0");
        var cache = Cache();
        new HiveInstaller(cache, [registry], false).Install([Ref("Acme/Json"), Ref("acme/json"), Ref("Acme/Text")], null);
        // Names that differ only in case are two packages, each in its own folder.
        Assert.Equal(["Acme/Json 1.0.0", "Acme/Text 1.0.0", "acme/json 2.0.0"], cache.Installed().Select(i => $"{i.Package.Id} {i.Version}").Order(StringComparer.Ordinal));
        Assert.NotEqual(cache.PackageFolder(Ref("Acme/Json")), cache.PackageFolder(Ref("acme/json")), StringComparer.OrdinalIgnoreCase);

        // A manifest that is not one, a folder that is not the manifest's package's, folders that are empty.
        File.WriteAllText(Path.Combine(cache.Folder(Ref("Acme/Text"), "1.0.0"), "hive.json"), "{ not json");
        Directory.CreateDirectory(At("cache/packages/acme/stray-00000000/1.0.0"));
        File.Copy(Path.Combine(cache.Folder(Ref("Acme/Json"), "1.0.0"), "hive.json"), At("cache/packages/acme/stray-00000000/1.0.0/hive.json"));
        Directory.CreateDirectory(At("cache/packages/empty/none-00000000"));
        Directory.CreateDirectory(At("cache/packages/nobody"));
        Assert.Equal(["Acme/Json 1.0.0", "acme/json 2.0.0"], cache.Installed().Select(i => $"{i.Package.Id} {i.Version}").Order(StringComparer.Ordinal));
    }

    [Fact]
    public void The_first_key_a_package_is_installed_with_is_the_one_it_keeps()
    {
        var cache = Cache();
        var package = Ref("Acme/Json");
        string first = new('a', 64), second = new('b', 64), third = new('c', 64);
        cache.Trust(package, first);
        cache.Trust(package, first);
        Assert.Equal([first], cache.Pinned(package));
        Assert.Equal($"Acme/Json is now signed by key {second[..16]}, not by the key it was installed with ({first[..16]}). If its author changed keys, accept the new one with `hive trust Acme/Json {second}`",
            Refused(() => cache.Trust(package, second)));
        Assert.Equal([first], cache.Pinned(package));

        // `hive trust`: one more key, once.
        cache.AddTrusted(package, second);
        cache.AddTrusted(package, second);
        Assert.Equal([first, second], cache.Pinned(package));
        cache.Trust(package, second);
        Assert.Equal($"Acme/Json is now signed by key {third[..16]}, not by the key it was installed with ({first[..16]}, {second[..16]}). If its author changed keys, accept the new one with `hive trust Acme/Json {third}`",
            Refused(() => cache.Trust(package, third)));
        // Each package its own keys; a name that differs in case is another package.
        Assert.Empty(cache.Pinned(Ref("acme/json")));
        cache.AddTrusted(Ref("Acme/Text"), third);
        Assert.Equal([third], cache.Pinned(Ref("Acme/Text")));

        Assert.Equal("""{"Acme/Json":["{{first}}","{{second}}"],"Acme/Text":["{{third}}"]}""".Replace("{{first}}", first).Replace("{{second}}", second).Replace("{{third}}", third),
            string.Concat(File.ReadAllText(At("cache/keys.json")).Where(c => !char.IsWhiteSpace(c))));
        // Another cache over the same folder reads them.
        Assert.Equal([first, second], Cache().Pinned(package));
        Assert.Empty(Directory.EnumerateFiles(At("cache"), "*.partial"));
    }

    [Fact]
    public void Trusted_keys_that_cannot_be_read_are_a_Hive_problem()
    {
        var cache = Cache();
        Directory.CreateDirectory(cache.Root);
        File.WriteAllText(At("cache/keys.json"), "{ not json");
        Refused(() => cache.Pinned(Ref("Acme/Json")));
    }

    [Fact]
    public void A_cache_another_larva_is_using_is_waited_for_and_then_given_up()
    {
        string path = At("cache/keys.json.lock");
        using (HiveFileLock.Acquire(path))
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            string refused = Refused(() => HiveFileLock.Acquire(path, TimeSpan.FromMilliseconds(150)));
            Assert.StartsWith($"another larva is using the package cache ({path}) and did not finish in time: ", refused, StringComparison.Ordinal);
            Assert.InRange(watch.ElapsedMilliseconds, 100, 5000);
        }
        // Let go: taken at once.
        using var again = HiveFileLock.Acquire(path, TimeSpan.Zero);
    }

    // ── the lock ──

    [Fact]
    public void A_lock_is_saved_in_order_of_name_beside_the_project_and_read_back()
    {
        string folder = At("project");
        Directory.CreateDirectory(folder);
        Assert.Null(HiveLock.Load(folder));
        Assert.Equal("hive.lock", HiveLock.FileName);

        var locked = new HiveLock
        {
            Packages =
            [
                new HiveLockEntry("T/Zed", "1.0.0", new string('a', 64), null, "../registry", []),
                new HiveLockEntry("T/Alpha", "2.1", new string('b', 64), new string('c', 64), "https://antril.org/hive/", [new HiveDependency("T/Zed", "^1.0")]),
            ],
        };
        locked.Save(folder);
        string expected = """
            {
              "format": 1,
              "packages": [
                {
                  "package": "T/Alpha",
                  "version": "2.1",
                  "sha256": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
                  "key": "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
                  "provider": "https://antril.org/hive/",
                  "dependencies": [
                    {
                      "package": "T/Zed",
                      "version": "^1.0"
                    }
                  ]
                },
                {
                  "package": "T/Zed",
                  "version": "1.0.0",
                  "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                  "provider": "../registry",
                  "dependencies": []
                }
              ]
            }
            """;
        Assert.Equal(expected.ReplaceLineEndings("\n"), File.ReadAllText(Path.Combine(folder, "hive.lock")).ReplaceLineEndings("\n"));
        // Saving does not reorder the lock it is asked of.
        Assert.Equal(["T/Zed", "T/Alpha"], locked.Packages.Select(p => p.Package));

        var read = HiveLock.Load(folder)!;
        Assert.Equal(1, read.Format);
        Assert.Equal(["T/Alpha", "T/Zed"], read.Packages.Select(p => p.Package));
        Assert.Equal(("2.1", new string('b', 64), new string('c', 64), "https://antril.org/hive/"), (read.Find("T/Alpha")!.Version, read.Find("T/Alpha")!.Sha256, read.Find("T/Alpha")!.Key, read.Find("T/Alpha")!.Provider));
        Assert.Equal([new HiveDependency("T/Zed", "^1.0")], read.Find("T/Alpha")!.Dependencies);
        Assert.Null(read.Find("T/Zed")!.Key);
        Assert.Null(read.Find("t/zed"));
    }

    [Fact]
    public void A_lock_that_is_not_one_is_refused()
    {
        string folder = At("project");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "hive.lock"), "<<<<<<< HEAD");
        Assert.StartsWith("hive.lock is not valid: ", Refused(() => HiveLock.Load(folder)), StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(folder, "hive.lock"), "");
        Assert.StartsWith("hive.lock is not valid: ", Refused(() => HiveLock.Load(folder)), StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(folder, "hive.lock"), """{ "packages": "T/X" }""");
        Assert.StartsWith("hive.lock is not valid: ", Refused(() => HiveLock.Load(folder)), StringComparison.Ordinal);
    }

    // ── a project's packages ──

    private (QueenProject? Project, string[] Told) Load(string body)
    {
        string file = At("project/project.queen");
        Directory.CreateDirectory(At("project"));
        File.WriteAllText(file, "queen 1.0;\nchunk PROJ:\nchunk BUILD:\n   stdlib: none\nchunk HIVE:\n   cache: ../cache\n" + body);
        var diagnostics = new List<QueenDiagnostic>();
        var project = QueenProject.Load(file, null, diagnostics, HiveResolver.Create());
        return (project, Told.Show(diagnostics));
    }

    [Fact]
    public void A_projects_packages_are_the_installed_versions_that_fit_or_the_ones_its_lock_pins()
    {
        var registry = new Memory("mem");
        foreach (string version in new[] { "1.0.0", "1.2.0", "2.0.0" })
            Publish(registry, "T/X", version);
        Publish(registry, "T/Y", "1.0.0", [new HiveDependency("T/X", "^1.0")]);
        var cache = Cache();
        HiveLock? locked = null;
        foreach (string version in new[] { "1.0.0", "1.2.0", "2.0.0" })
            locked = new HiveInstaller(cache, [registry], false).Install([Ref($"T/X@{version}")], null);
        new HiveInstaller(cache, [registry], false).Install([Ref("T/Y")], null);

        string Version(QueenProject project, string name) => Path.GetFileName(project.Dependencies.Single(d => d.Name == name).Folder);
        // The newest installed that the range accepts.
        var (project, told) = Load("chunk DEPS:\n   package: T/X@^1.0\n");
        Assert.Empty(told);
        Assert.Equal("1.2.0", Version(project!, "X"));
        (project, _) = Load("chunk DEPS:\n   package: T/X\n");
        Assert.Equal("2.0.0", Version(project!, "X"));
        (project, _) = Load("chunk DEPS:\n   package: T/X@1.0\n");
        Assert.Equal("1.0.0", Version(project!, "X"));

        // The lock's, when it is installed from the file it pins.
        var entry100 = new HiveLockEntry("T/X", "1.0.0", registry.Indexes["T/X"].Versions[0].Sha256, null, "mem", []);
        new HiveLock { Packages = [entry100] }.Save(At("project"));
        (project, told) = Load("chunk DEPS:\n   package: T/X@^1.0\n");
        Assert.Empty(told);
        Assert.Equal("1.0.0", Version(project!, "X"));
        // A package of a package, by the first project's cache and lock: T/Y needs X ^1.0, pinned to 1.0.0 too.
        (project, told) = Load("chunk DEPS:\n   package: T/Y\n");
        Assert.Empty(told);
        Assert.Equal("1.0.0", Version(project!.Dependencies.Single(), "X"));

        // The lock's version is not installed: the newest that fits. Its file is not the one installed: refused.
        new HiveLock { Packages = [entry100 with { Version = "1.1.0" }] }.Save(At("project"));
        (project, _) = Load("chunk DEPS:\n   package: T/X@^1.0\n");
        Assert.Equal("1.2.0", Version(project!, "X"));
        new HiveLock { Packages = [entry100 with { Sha256 = new string('0', 64) }] }.Save(At("project"));
        (project, told) = Load("chunk DEPS:\n   package:   T/X@^1.0\n");
        Assert.Null(project);
        Assert.Equal(["QN108 8:15 package T/X 1.0.0 in the cache is not the file hive.lock pins: run `larva hive restore`"], told);
    }

    [Fact]
    public void A_package_that_is_not_installed_says_how_to_install_it()
    {
        var registry = new Memory("mem");
        Publish(registry, "T/X", "1.0.0");
        new HiveInstaller(Cache(), [registry], false).Install([Ref("T/X")], null);
        var (project, told) = Load("chunk DEPS:\n   package: T/Gone,\n   package: T/X@^2.0,\n   package: T/X\n");
        Assert.Null(project);
        Assert.Equal(["QN108 8:13 package T/Gone is not installed: run `larva hive install`", "QN108 9:13 package T/X@^2.0 is not installed: run `larva hive install`"], told);

        // With a lock that pins it: `hive restore` brings exactly that.
        new HiveLock { Packages = [new HiveLockEntry("T/Gone", "1.0.0", new string('0', 64), null, "mem", [])] }.Save(At("project"));
        (_, told) = Load("chunk DEPS:\n   package: T/Gone\n");
        Assert.Equal(["QN108 8:13 package T/Gone is not installed: run `larva hive install` (or `larva hive restore`)"], told);
    }

    [Fact]
    public void A_lock_that_cannot_be_read_is_reported_once_and_the_packages_resolved_without_it()
    {
        var registry = new Memory("mem");
        Publish(registry, "T/X", "1.0.0");
        new HiveInstaller(Cache(), [registry], false).Install([Ref("T/X")], null);
        Directory.CreateDirectory(At("project"));
        File.WriteAllText(At("project/hive.lock"), "{ not json");
        var (project, told) = Load("chunk DEPS:\n   package: T/X\n");
        Assert.Null(project);
        var problem = Assert.Single(told);
        Assert.StartsWith("QN109 1:1 hive.lock is not valid: ", problem, StringComparison.Ordinal);
    }

    // ── a registry on the web ──

    /// <summary>A web server on this machine's loopback address that answers each request with what <see cref="Answer"/> says.</summary>
    private sealed class Server : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly Thread thread;

        public sealed record Request(string Method, string Path, Dictionary<string, string> Headers, byte[] Body);

        public List<Request> Requests { get; } = [];

        /// <summary>The status line's code and reason, and the body (a body of -1 length: headers that promise more than a package can be).</summary>
        public Func<Request, (int Status, string Reason, byte[] Body)> Answer { get; set; } = _ => (404, "Not Found", []);

        /// <summary>Sent after the headers when set: a body with no length said, of this many bytes.</summary>
        public long Endless { get; set; }

        public Uri Root { get; }

        public Server()
        {
            listener.Start();
            Root = new Uri($"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/hive/");
            thread = new Thread(Serve) { IsBackground = true };
            thread.Start();
        }

        private void Serve()
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = listener.AcceptTcpClient();
                }
                catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }
                using (client)
                {
                    try
                    {
                        One(client.GetStream());
                    }
                    catch (IOException)
                    {
                        // The client hung up (it had read enough).
                    }
                }
            }
        }

        private void One(NetworkStream stream)
        {
            var head = new List<byte>();
            while (!(head.Count >= 4 && head[^4] == '\r' && head[^3] == '\n' && head[^2] == '\r' && head[^1] == '\n'))
            {
                int b = stream.ReadByte();
                if (b < 0)
                    return;
                head.Add((byte)b);
            }
            string[] lines = Encoding.ASCII.GetString([.. head]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            string[] start = lines[0].Split(' ');
            var headers = lines.Skip(1).Select(l => l.Split(':', 2)).ToDictionary(p => p[0].Trim(), p => p[1].Trim(), StringComparer.OrdinalIgnoreCase);
            var body = new byte[headers.TryGetValue("Content-Length", out string? length) ? int.Parse(length) : 0];
            stream.ReadExactly(body);
            var request = new Request(start[0], start[1], headers, body);
            lock (Requests)
                Requests.Add(request);
            var (status, reason, answer) = Answer(request);
            if (Endless > 0)
            {
                stream.Write(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {reason}\r\nConnection: close\r\n\r\n"));
                var block = new byte[1 << 20];
                for (long sent = 0; sent < Endless; sent += block.Length)
                    stream.Write(block);
                return;
            }
            stream.Write(Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {reason}\r\nContent-Length: {answer.Length}\r\nConnection: close\r\n\r\n"));
            stream.Write(answer);
        }

        public void Dispose()
        {
            listener.Stop();
            thread.Join(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void A_web_registry_serves_the_same_files_as_a_folder()
    {
        var folder = new HiveFolderProvider(At("registry"));
        var listed = Publish(folder, "T/X", "1.0.0");
        using var server = new Server
        {
            Answer = request => File.Exists(At("registry" + request.Path["/hive".Length..])) ? (200, "OK", File.ReadAllBytes(At("registry" + request.Path["/hive".Length..]))) : (404, "Not Found", "nothing here"u8.ToArray()),
        };
        var registry = new HiveHttpProvider(server.Root);
        Assert.Equal(server.Root.ToString(), registry.Address);

        var index = registry.Index(Ref("T/X"))!;
        Assert.Equal(("T/X", "1.0.0"), (index.Package, index.Versions.Single().Version));
        Assert.Null(registry.Index(Ref("T/Gone")));
        Assert.Equal(File.ReadAllBytes(At("registry/T/X/1.0.0/X-1.0.0.hive")), registry.Download(Ref("T/X"), listed));
        Assert.Equal(["GET /hive/T/X/index.json", "GET /hive/T/Gone/index.json", "GET /hive/T/X/1.0.0/X-1.0.0.hive"], server.Requests.Select(r => $"{r.Method} {r.Path}"));

        // Installed from it like from any registry.
        var cache = Cache();
        var locked = new HiveInstaller(cache, [registry], requireSignatures: false).Install([Ref("T/X")], null);
        Assert.Equal(server.Root.ToString(), locked.Find("T/X")!.Provider);
        Assert.True(cache.Has(Ref("T/X"), "1.0.0", listed.Sha256));
        Assert.Equal($"T/Gone not found: {server.Root} does not have it", Refused(() => new HiveInstaller(cache, [registry], false).Install([Ref("T/Gone")], null)));
    }

    [Fact]
    public void A_web_registry_that_fails_or_answers_badly_is_refused()
    {
        using var server = new Server { Answer = _ => (500, "Internal Server Error", "oops"u8.ToArray()) };
        var registry = new HiveHttpProvider(server.Root);
        var listed = new HiveIndexVersion { Version = "1.0.0", File = "1.0.0/X-1.0.0.hive", Sha256 = new string('0', 64) };
        Assert.Equal($"{server.Root}T/X/index.json: 500 Internal Server Error", Refused(() => registry.Index(Ref("T/X"))));
        Assert.Equal($"{server.Root}T/X/1.0.0/X-1.0.0.hive: 500 Internal Server Error", Refused(() => registry.Download(Ref("T/X"), listed)));
        server.Answer = _ => (403, "Forbidden", []);
        Assert.Equal($"{server.Root}T/X/index.json: 403 Forbidden", Refused(() => registry.Index(Ref("T/X"))));
        // A page that is not an index.
        server.Answer = _ => (200, "OK", "<html>Welcome</html>"u8.ToArray());
        Assert.StartsWith("the index of T/X is not valid: ", Refused(() => registry.Index(Ref("T/X"))), StringComparison.Ordinal);

        // A file name that would leave the package's folder is not asked for at all.
        int asked = server.Requests.Count;
        Assert.Equal("the index of T/X names an unsafe file: `../../secret`", Refused(() => registry.Download(Ref("T/X"), listed with { File = "../../secret" })));
        Assert.Equal("the index of T/X names an unsafe file: `//evil.example/x.hive`", Refused(() => registry.Download(Ref("T/X"), listed with { File = "//evil.example/x.hive" })));
        Assert.Equal("the index of T/X names an unsafe file: `https://evil.example/x.hive`", Refused(() => registry.Download(Ref("T/X"), listed with { File = "https://evil.example/x.hive" })));
        Assert.Equal(asked, server.Requests.Count);
    }

    [Fact]
    public void A_web_registry_that_sends_more_than_an_index_can_be_is_cut_off()
    {
        // Said in its headers, or just sent.
        using var server = new Server { Answer = _ => (200, "OK", new byte[17 << 20]) };
        var registry = new HiveHttpProvider(server.Root);
        Assert.Equal("the registry sent more than a package can be", Refused(() => registry.Index(Ref("T/X"))));
        server.Endless = 17L << 20;
        Assert.Equal("the registry sent more than a package can be", Refused(() => registry.Index(Ref("T/X"))));
    }

    [Fact]
    public void A_registry_that_is_not_there_cannot_be_reached()
    {
        // A port nothing listens on: taken, and let go.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var registry = new HiveHttpProvider(new Uri($"http://127.0.0.1:{port}/hive/"));
        Assert.StartsWith("cannot reach 127.0.0.1: ", Refused(() => registry.Index(Ref("T/X"))), StringComparison.Ordinal);
        Assert.StartsWith("T/X not found: cannot reach 127.0.0.1: ", Refused(() => new HiveInstaller(Cache(), [registry], false).Install([Ref("T/X")], null)), StringComparison.Ordinal);
    }

    [Fact]
    public void Publishing_to_the_web_sends_the_package_with_its_token_key_and_hash()
    {
        using var server = new Server { Answer = _ => (201, "Created", []) };
        var registry = new HiveHttpProvider(server.Root);
        var key = HiveKeys.Generate();
        var (file, manifest) = Package("T/X", "1.0.0", privatePem: key.PrivatePem);
        var version = new HiveIndexVersion { Version = "1.0.0", File = "1.0.0/X-1.0.0.hive", Sha256 = HiveManifest.Hash(file), Key = manifest.Key };
        const string variable = "HIVE_TOKEN_127_0_0_1";
        Assert.Equal(variable, HiveHttpProvider.TokenVariableFor(server.Root));
        string? tokenBefore = Environment.GetEnvironmentVariable(variable), sharedBefore = Environment.GetEnvironmentVariable(HiveHttpProvider.TokenVariable);
        try
        {
            // Without a token for this registry nothing is sent (the shared token is for the registries this machine is configured with).
            Environment.SetEnvironmentVariable(variable, null);
            Environment.SetEnvironmentVariable(HiveHttpProvider.TokenVariable, "the shared token");
            Assert.Equal($"publishing to {server.Root} needs your token in {variable} (HIVE_TOKEN alone is sent only to the registries this machine is configured with: `larva config hive.provider`)",
                Refused(() => registry.Publish(Ref("T/X"), version, file, key.PublicKey)));
            Assert.Empty(server.Requests);

            Environment.SetEnvironmentVariable(variable, "a test token");
            registry.Publish(Ref("T/X"), version, file, key.PublicKey);
            var request = Assert.Single(server.Requests);
            Assert.Equal(("PUT", "/hive/T/X/1.0.0"), (request.Method, request.Path));
            Assert.Equal("Bearer a test token", request.Headers["Authorization"]);
            Assert.Equal(key.PublicKey, request.Headers["Hive-Public-Key"]);
            Assert.Equal(version.Sha256, request.Headers["Hive-Sha256"]);
            Assert.Equal(file, request.Body);

            // Unsigned: no key is sent.
            registry.Publish(Ref("T/X"), version with { Version = "1.0.1" }, file, null);
            Assert.False(server.Requests[1].Headers.ContainsKey("Hive-Public-Key"));

            // What the registry answers when it refuses.
            server.Answer = _ => (401, "Unauthorized", []);
            Assert.Equal($"{server.Root}T/X/1.0.0: 401 Unauthorized", Refused(() => registry.Publish(Ref("T/X"), version, file, key.PublicKey)));
            server.Answer = _ => (404, "Not Found", []);
            Assert.Equal($"{server.Root} refused the package: 404 Not Found", Refused(() => registry.Publish(Ref("T/X"), version, file, key.PublicKey)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, tokenBefore);
            Environment.SetEnvironmentVariable(HiveHttpProvider.TokenVariable, sharedBefore);
        }
    }

    [Fact]
    public void A_web_registry_that_does_not_have_a_file_its_index_lists_says_so()
    {
        using var server = new Server { Answer = _ => (404, "Not Found", "<html>Not found</html>"u8.ToArray()) };
        var listed = new HiveIndexVersion { Version = "1.0.0", File = "1.0.0/X-1.0.0.hive", Sha256 = new string('0', 64) };
        Assert.Equal("the registry lists T/X 1.0.0 but does not have its file", Refused(() => new HiveHttpProvider(server.Root).Download(Ref("T/X"), listed)));
    }
}
