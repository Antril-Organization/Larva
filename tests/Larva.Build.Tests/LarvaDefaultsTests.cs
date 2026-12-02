using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Larva.IR;

namespace Larva.Build.Tests;

/// <summary>
/// This machine's settings (<c>defaults.json</c>, here the temporary file <c>LARVA_CONFIG</c> names for the run, never the
/// user's): read, written, checked, and applied to projects that say nothing; larva's folders; and package references
/// and version ranges as they are written.
/// </summary>
public sealed class LarvaDefaultsTests : IDisposable
{
    private readonly string config = LarvaDefaults.ConfigPath;

    public LarvaDefaultsTests()
    {
        // The run's own file (TestEnvironment), under the system's temporary folder.
        Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), config, StringComparison.OrdinalIgnoreCase);
        File.Delete(config);
    }

    /// <summary>Every fact leaves the machine with no settings, as the other facts expect it.</summary>
    public void Dispose() => File.Delete(config);

    private void Given(string json) => File.WriteAllText(config, json);

    private static IEnumerable<(string, string)> Pairs(IEnumerable<KeyValuePair<string, string>> values) => values.OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => (v.Key, v.Value));

    // ── the file ──

    [Fact]
    public void Without_a_file_the_built_in_defaults_apply()
    {
        Assert.True(LarvaDefaults.ReadFile(out var json, out string? problem));
        Assert.Null(json);
        Assert.Null(problem);
        Assert.Empty(LarvaDefaults.Configured());
        Assert.Equal([("borrowcheck", "off"), ("languages.provider", "https://www.antril.org/languages-api/")], Pairs(LarvaDefaults.Effective()));
        Assert.Equal(BorrowCheckMode.Off, LarvaDefaults.BorrowCheck());
        Assert.Equal("{\"borrows\":false}", LarvaDefaults.FrontendOptions().ToJsonString());
        Assert.Empty(LarvaDefaults.HiveProviders());
        Assert.Empty(LarvaDefaults.List(LarvaDefaults.LanguagesTrust));
        Assert.Equal(["antril.org/hive"], HiveSettings.Defaults());
    }

    [Fact]
    public void The_file_sets_the_keys_that_have_a_default_and_nothing_else()
    {
        Given("""{ "gc": "refcount", "optimization": "3", "hive.provider": " ../registry , https://mirror.example/hive ,", "languages.trust": "a,b", "colour": "red", "backend": 7, "target": null, "cpu": ["native"] }""");
        // Text values of known keys; what is not text, or not a key, is not a setting.
        Assert.Equal([("gc", "refcount"), ("hive.provider", " ../registry , https://mirror.example/hive ,"), ("languages.trust", "a,b"), ("optimization", "3")], Pairs(LarvaDefaults.Configured()));
        Assert.Equal(["../registry", "https://mirror.example/hive"], LarvaDefaults.HiveProviders());
        Assert.Equal(["../registry", "https://mirror.example/hive"], HiveSettings.Defaults());
        Assert.Equal(["a", "b"], LarvaDefaults.List("languages.trust"));
        Assert.Empty(LarvaDefaults.List("gc.missing"));
        // The built-in ones for what it does not set.
        Assert.Equal("off", LarvaDefaults.Effective()["borrowcheck"]);
        Assert.Equal("refcount", LarvaDefaults.Effective()["gc"]);
    }

    [Fact]
    public void Every_key_with_a_default_is_listed()
    {
        Assert.Equal(["gc", "backend", "target", "optimization", "cpu", "reflection", "borrowcheck", "unsafe", "generics", "access.default", "hive.provider", "languages.provider", "languages.trust"], LarvaDefaults.Keys);
        Assert.True(LarvaDefaults.IsBuildKey("gc"));
        Assert.True(LarvaDefaults.IsBuildKey("access.default"));
        Assert.False(LarvaDefaults.IsBuildKey("hive.provider"));
        Assert.False(LarvaDefaults.IsBuildKey("languages.provider"));
        Assert.False(LarvaDefaults.IsBuildKey("languages.trust"));
        // What `larva new` writes is something a BUILD chunk takes.
        Assert.All(LarvaDefaults.ForNewProjects, v => Assert.Null(LarvaDefaults.Problem(v.Key, v.Value)));
        Assert.All(LarvaDefaults.BuiltIn, v => Assert.Null(LarvaDefaults.Problem(v.Key, v.Value)));
    }

    [Fact]
    public void Saving_writes_the_settings_and_keeps_what_is_not_larvas()
    {
        Given("""{ "gc": "arena", "backend": "x64", "a.tool's": { "own": [1, 2] }, "newer": true }""");
        LarvaDefaults.Save(new Dictionary<string, string> { ["gc"] = "manual", ["unsafe"] = "deny" });
        var written = (JsonObject)JsonNode.Parse(File.ReadAllText(config))!;
        // The keys given; larva's keys not given are removed; the others stay as they were.
        Assert.Equal(["gc", "a.tool's", "newer", "unsafe"], written.Select(p => p.Key));
        Assert.Equal("manual", (string)written["gc"]!);
        Assert.Equal("deny", (string)written["unsafe"]!);
        Assert.Equal("{\"own\":[1,2]}", written["a.tool's"]!.ToJsonString());
        Assert.Equal([("gc", "manual"), ("unsafe", "deny")], Pairs(LarvaDefaults.Configured()));
        Assert.EndsWith("}\n", File.ReadAllText(config), StringComparison.Ordinal);

        LarvaDefaults.Save(new Dictionary<string, string>());
        Assert.Empty(LarvaDefaults.Configured());
        Assert.Equal(["a.tool's", "newer"], ((JsonObject)JsonNode.Parse(File.ReadAllText(config))!).Select(p => p.Key));
    }

    [Fact]
    public void Saving_makes_the_file_and_its_folder()
    {
        string before = Environment.GetEnvironmentVariable("LARVA_CONFIG")!;
        string folder = TestEnvironment.TempFolder("larva-config");
        try
        {
            Environment.SetEnvironmentVariable("LARVA_CONFIG", Path.Combine(folder, "deep", "er", "defaults.json"));
            Assert.Equal(Path.Combine(folder, "deep", "er", "defaults.json"), LarvaDefaults.ConfigPath);
            LarvaDefaults.Save(new Dictionary<string, string> { ["borrowcheck"] = "enforce" });
            Assert.Equal("{\n  \"borrowcheck\": \"enforce\"\n}\n", File.ReadAllText(LarvaDefaults.ConfigPath).ReplaceLineEndings("\n"));
            Assert.Equal(BorrowCheckMode.Enforce, LarvaDefaults.BorrowCheck());
        }
        finally
        {
            Environment.SetEnvironmentVariable("LARVA_CONFIG", before);
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void A_file_that_is_not_a_JSON_object_is_a_problem_and_no_setting()
    {
        Given("[\"gc\", \"arena\"]");
        Assert.False(LarvaDefaults.ReadFile(out var json, out string? problem));
        Assert.Null(json);
        Assert.Equal($"{config}: not a JSON object of settings", problem);
        Assert.Empty(LarvaDefaults.Configured());
        Assert.Equal(BorrowCheckMode.Off, LarvaDefaults.BorrowCheck());

        Given("\"just text\"");
        Assert.False(LarvaDefaults.ReadFile(out _, out problem));
        Assert.Equal($"{config}: not a JSON object of settings", problem);

        Given("{ \"gc\": ");
        Assert.False(LarvaDefaults.ReadFile(out json, out problem));
        Assert.Null(json);
        Assert.StartsWith($"{config}: ", problem, StringComparison.Ordinal);
        Assert.Empty(LarvaDefaults.Configured());
        // A project still loads, with the built-in defaults.
        Assert.Equal(BorrowCheckMode.Off, QueenProject.FromDefaults("Program").BorrowCheck);
    }

    [Fact]
    public void A_file_that_cannot_be_read_is_not_written_over_unless_asked()
    {
        Given("{ not json");
        var refused = Assert.Throws<InvalidDataException>(() => LarvaDefaults.Save(new Dictionary<string, string> { ["gc"] = "arena" }));
        Assert.StartsWith($"{config}: ", refused.Message, StringComparison.Ordinal);
        Assert.EndsWith(": not written over (fix it, or `larva config --reset` to start a new file)", refused.Message, StringComparison.Ordinal);
        Assert.Equal("{ not json", File.ReadAllText(config));

        Given("[1, 2]");
        refused = Assert.Throws<InvalidDataException>(() => LarvaDefaults.Save(new Dictionary<string, string>()));
        Assert.Equal($"{config}: not a JSON object of settings: not written over (fix it, or `larva config --reset` to start a new file)", refused.Message);

        LarvaDefaults.Save(new Dictionary<string, string> { ["gc"] = "arena" }, reset: true);
        Assert.Equal([("gc", "arena")], Pairs(LarvaDefaults.Configured()));
    }

    // ── checking a value ──

    [Fact]
    public void A_BUILD_default_is_a_value_a_projects_BUILD_chunk_takes()
    {
        Assert.Null(LarvaDefaults.Problem("gc", "refcount"));
        Assert.Null(LarvaDefaults.Problem("optimization", "0"));
        Assert.Null(LarvaDefaults.Problem("cpu", "znver3"));
        Assert.Null(LarvaDefaults.Problem("target", "linux-x64"));
        Assert.Null(LarvaDefaults.Problem("access.default", "file"));
        Assert.Equal("`gc` is `default`, `tracing`, `manual`, `refcount`, `arena` or `custom`", LarvaDefaults.Problem("gc", "fast"));
        Assert.Equal("`optimization` is a whole number from 0 to 3", LarvaDefaults.Problem("optimization", "9"));
        Assert.Equal("`borrowcheck` is `enforce`, `warn` or `off`", LarvaDefaults.Problem("borrowcheck", "on"));
        Assert.Equal("`unsafe` is `allow` or `deny`", LarvaDefaults.Problem("unsafe", ""));
    }

    [Fact]
    public void A_key_without_a_default_is_refused_with_those_that_have_one()
    {
        const string keys = "gc, backend, target, optimization, cpu, reflection, borrowcheck, unsafe, generics, access.default, hive.provider, languages.provider, languages.trust";
        // Paths and lists stay per project.
        Assert.Equal($"`stdlib` is not a setting with a default ({keys})", LarvaDefaults.Problem("stdlib", "../Std"));
        Assert.Equal($"`output` is not a setting with a default ({keys})", LarvaDefaults.Problem("output", "bin"));
        Assert.Equal($"`gc.collector` is not a setting with a default ({keys})", LarvaDefaults.Problem("gc.collector", "A.B"));
        Assert.Equal($"`` is not a setting with a default ({keys})", LarvaDefaults.Problem("", "x"));
    }

    [Fact]
    public void Registries_are_checked_as_addresses_without_spaces()
    {
        Assert.Null(LarvaDefaults.Problem("hive.provider", "https://www.antril.org/hive-api"));
        Assert.Null(LarvaDefaults.Problem("hive.provider", "../registry,antril.org/hive"));
        const string hive = "`hive.provider` is one or more registries, separated by commas (`https://www.antril.org/hive-api`)";
        Assert.Equal(hive, LarvaDefaults.Problem("hive.provider", ""));
        Assert.Equal(hive, LarvaDefaults.Problem("hive.provider", ","));
        Assert.Equal(hive, LarvaDefaults.Problem("hive.provider", "a, b"));

        Assert.Null(LarvaDefaults.Problem("languages.provider", "https://www.antril.org/languages-api/"));
        Assert.Null(LarvaDefaults.Problem("languages.provider", "../languages"));
        const string languages = "`languages.provider` is one registry: an https address (`https://www.antril.org/languages-api/`) or a folder";
        Assert.Equal(languages, LarvaDefaults.Problem("languages.provider", ""));
        Assert.Equal(languages, LarvaDefaults.Problem("languages.provider", "a,b"));
        Assert.Equal(languages, LarvaDefaults.Problem("languages.provider", "two words"));
    }

    [Fact]
    public void Trusted_keys_are_P256_public_keys()
    {
        using var p256 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string good = Convert.ToBase64String(p256.ExportSubjectPublicKeyInfo());
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        string larger = Convert.ToBase64String(p384.ExportSubjectPublicKeyInfo());
        using var rsa = RSA.Create(2048);
        string other = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());

        Assert.True(LarvaDefaults.IsPublicKey(good));
        Assert.False(LarvaDefaults.IsPublicKey(larger));
        Assert.False(LarvaDefaults.IsPublicKey(other));
        Assert.False(LarvaDefaults.IsPublicKey("not base64!"));
        Assert.False(LarvaDefaults.IsPublicKey(Convert.ToBase64String([1, 2, 3])));
        Assert.False(LarvaDefaults.IsPublicKey(""));

        Assert.Null(LarvaDefaults.Problem("languages.trust", good));
        Assert.Null(LarvaDefaults.Problem("languages.trust", $"{good}, {good}"));
        const string problem = "`languages.trust` is one or more public keys (ECDSA P-256, base64 SubjectPublicKeyInfo), separated by commas";
        Assert.Equal(problem, LarvaDefaults.Problem("languages.trust", ""));
        Assert.Equal(problem, LarvaDefaults.Problem("languages.trust", $"{good},{larger}"));
        Assert.Equal(problem, LarvaDefaults.Problem("languages.trust", "abc"));
    }

    // ── applied ──

    [Fact]
    public void A_build_without_a_project_is_made_with_this_machines_defaults()
    {
        Given("""{ "borrowcheck": "warn", "access.default": "internal", "unsafe": "deny" }""");
        Assert.Equal(BorrowCheckMode.Warn, LarvaDefaults.BorrowCheck());
        Assert.Equal("{\"borrows\":true,\"access\":\"internal\",\"unsafe\":false}", LarvaDefaults.FrontendOptions().ToJsonString());
        Given("""{ "borrowcheck": "enforce", "unsafe": "allow" }""");
        Assert.Equal(BorrowCheckMode.Enforce, LarvaDefaults.BorrowCheck());
        Assert.Equal("{\"borrows\":true}", LarvaDefaults.FrontendOptions().ToJsonString());
        Given("""{ "borrowcheck": "off" }""");
        Assert.Equal(BorrowCheckMode.Off, LarvaDefaults.BorrowCheck());
    }

    [Fact]
    public void The_project_of_a_build_without_a_file_reads_the_defaults_as_its_BUILD_chunk()
    {
        Given("""{ "gc": "refcount", "backend": "x64", "target": "wasm", "optimization": "0", "cpu": "native", "reflection": "none", "borrowcheck": "enforce", "unsafe": "deny", "generics": "specialize", "access.default": "file", "hive.provider": "../registry" }""");
        var project = QueenProject.FromDefaults("Program");
        Assert.Equal("Program", project.Name);
        Assert.Equal(Path.Combine(Directory.GetCurrentDirectory(), "Program.queen"), project.File);
        Assert.Equal(ProjectKind.Exe, project.Kind);
        Assert.Null(project.Profile);
        Assert.Equal(GcConfig.RefCount, project.Gc);
        Assert.Equal(ProjectBackend.X64, project.Backend);
        Assert.Equal(ProjectTarget.Wasm, project.Target);
        Assert.Equal(0, project.Optimization);
        Assert.Equal("native", project.Cpu);
        Assert.Equal(ReflectionLevel.None, project.Reflection);
        Assert.Equal(BorrowCheckMode.Enforce, project.BorrowCheck);
        Assert.False(project.AllowUnsafe);
        Assert.Equal(GenericsMode.Specialize, project.Generics);
        Assert.Equal("file", project.DefaultAccess);
        Assert.Equal(["../registry"], project.Hive.Providers);
        // Set by the machine, not by a file of its own.
        Assert.True(project.Sets("gc"));
        Assert.False(project.Sets("stdlib"));
        Assert.Equal(10, project.EffectiveBuild().Count);
        Assert.Empty(project.Sources);
    }

    [Fact]
    public void A_projects_own_BUILD_entries_win_over_the_defaults()
    {
        Given("""{ "gc": "refcount", "backend": "llvm", "borrowcheck": "enforce" }""");
        string folder = TestEnvironment.TempFolder("defaults-project");
        try
        {
            string file = Path.Combine(folder, "project.queen");
            File.WriteAllText(file, "queen 1.0;\nchunk PROJ:\nchunk BUILD:\n   stdlib: none,\n   gc: arena,\n   optimization: 1\n");
            var diagnostics = new List<QueenDiagnostic>();
            var project = QueenProject.Load(file, null, diagnostics)!;
            Told.Exactly(diagnostics);
            Assert.Equal(GcConfig.Arena, project.Gc);
            Assert.Equal(ProjectBackend.Llvm, project.Backend);
            Assert.Equal(BorrowCheckMode.Enforce, project.BorrowCheck);
            Assert.Equal([("backend", "llvm"), ("borrowcheck", "enforce"), ("gc", "arena"), ("optimization", "1"), ("stdlib", "none")], project.EffectiveBuild().Select(s => (s.Key, s.Value)));
            Assert.True(project.Sets("gc") && project.Sets("backend") && project.Sets("optimization"));
            Assert.False(project.Sets("target"));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Defaults_are_read_like_a_BUILD_chunks_entries()
    {
        var entries = LarvaDefaults.Entries(new Dictionary<string, string> { ["optimization"] = "3", ["hive.provider"] = "../registry", ["gc"] = "arena", ["languages.trust"] = "x" });
        Assert.Equal(["optimization", "gc"], entries.Select(e => e.Key));
        Assert.IsType<QueenNumber>(entries[0].Value);
        Assert.Equal(new QueenIdentifier("arena", 5, 8), entries[1].Value);
        // Nothing of BUILD's: no chunk at all.
        Assert.Empty(LarvaDefaults.Entries(new Dictionary<string, string> { ["hive.provider"] = "../registry", ["languages.provider"] = "x" }));
        Assert.Empty(LarvaDefaults.Entries(new Dictionary<string, string>()));
    }

    // ── folders ──

    /// <summary>Where larva keeps things, as paths (nothing is read or written there).</summary>
    [Fact]
    public void Larvas_folders_are_named_larva_in_lower_case()
    {
        Assert.Equal("larva", LarvaFolders.Name);
        // LARVA_DATA is the tests' own here; without it, the user's.
        string given = Environment.GetEnvironmentVariable("LARVA_DATA")!;
        Assert.Equal(Path.GetFullPath(given), LarvaFolders.Data);
        try
        {
            Environment.SetEnvironmentVariable("LARVA_DATA", null);
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "larva"), LarvaFolders.Data);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LARVA_DATA", given);
        }
        Assert.Equal(Path.Combine(LarvaFolders.Data, "hive", "packages"), LarvaFolders.DataOf("hive", "packages"));
        Assert.Equal(LarvaFolders.Data, LarvaFolders.DataOf());
        Assert.Equal(Path.Combine(AppContext.BaseDirectory, "profiles"), LarvaFolders.Beside("profiles"));
        if (OperatingSystem.IsWindows())
            Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "larva"), LarvaFolders.Settings);

        // Without LARVA_CONFIG the settings are `defaults.json` there.
        string before = Environment.GetEnvironmentVariable("LARVA_CONFIG")!;
        try
        {
            Environment.SetEnvironmentVariable("LARVA_CONFIG", null);
            Assert.Equal(Path.Combine(LarvaFolders.Settings, "defaults.json"), LarvaDefaults.ConfigPath);
            Environment.SetEnvironmentVariable("LARVA_CONFIG", "");
            Assert.Equal(Path.Combine(LarvaFolders.Settings, "defaults.json"), LarvaDefaults.ConfigPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable("LARVA_CONFIG", before);
        }
        Assert.Equal(config, LarvaDefaults.ConfigPath);
    }

    // ── package references and versions ──

    [Fact]
    public void A_package_reference_is_an_author_a_name_and_the_versions_that_will_do()
    {
        var plain = PackageReference.Parse("  Acme/Json.Net  ", 3, 9)!;
        Assert.Equal(("Acme", "Json.Net", "Acme/Json.Net", 3, 9), (plain.Author, plain.Name, plain.Id, plain.Line, plain.Column));
        Assert.Null(plain.Version);
        Assert.Equal("Acme/Json.Net", plain.ToString());

        Assert.Equal("my-org_1/x@1.2", PackageReference.Parse("my-org_1/x@1.2")!.ToString());
        Assert.Equal("A/B@1.2", PackageReference.Parse("A/B@=v1.2")!.ToString());
        Assert.Equal("A/B@^0.3.1", PackageReference.Parse("A/B@^0.3.1")!.ToString());
        Assert.Equal("A/B@>=2", PackageReference.Parse("A/B@ >=2 ")!.ToString());
        Assert.Equal((0, 0), (PackageReference.Parse("A/B")!.Line, PackageReference.Parse("A/B")!.Column));

        foreach (string bad in new[] { "", "Json", "A/B/C", "/B", "A/", "A/B@", "A/B@latest", "A/B@1.x", "A/B@^", "A/B@1.2@3", "A B/C", "A/-b", "A/.b", "A/b.", "A/b..c", "A/b!", "Ñ/b", "nul/b", "A/COM1", "a/lpt9.txt", $"{new string('a', 65)}/b", "A/B@-1", "A/B@1.-2" })
            Assert.True(PackageReference.Parse(bad) is null, $"`{bad}` is not a package reference");
        Assert.NotNull(PackageReference.Parse($"{new string('a', 64)}/{new string('b', 64)}"));
        // Like device names, but not them.
        Assert.NotNull(PackageReference.Parse("console/common"));
        Assert.NotNull(PackageReference.Parse("COM/LPT"));
        Assert.NotNull(PackageReference.Parse("COM10/COMX"));
    }

    [Fact]
    public void A_part_of_a_package_name_is_plain_characters()
    {
        Assert.True(PackageReference.IsPart("Json.Net"));
        Assert.True(PackageReference.IsPart("9lives"));
        Assert.True(PackageReference.IsPart("a_b-c.d"));
        Assert.False(PackageReference.IsPart(""));
        Assert.False(PackageReference.IsPart("_a"));
        Assert.False(PackageReference.IsPart("a b"));
        Assert.False(PackageReference.IsPart("a/b"));
        Assert.False(PackageReference.IsPart("a\\b"));
        Assert.False(PackageReference.IsPart(".."));
        Assert.False(PackageReference.IsPart("aux"));
        Assert.False(PackageReference.IsPart("PRN.txt"));
    }

    [Fact]
    public void A_version_range_is_exact_compatible_or_at_least()
    {
        static (VersionOperator, string) Range(string text) => VersionRange.Parse(text) is { } range ? (range.Operator, string.Join('.', range.Version)) : default;
        Assert.Equal((VersionOperator.Exact, "1.2"), Range("1.2"));
        Assert.Equal((VersionOperator.Exact, "1.2"), Range("=1.2"));
        Assert.Equal((VersionOperator.Exact, "1.2.0.4"), Range(" v1.2.0.4 "));
        Assert.Equal((VersionOperator.Exact, "1.2"), Range("=V1.2"));
        Assert.Equal((VersionOperator.Compatible, "1.2"), Range("^1.2"));
        Assert.Equal((VersionOperator.Compatible, "0"), Range("^v0"));
        Assert.Equal((VersionOperator.AtLeast, "4294967295"), Range(">=4294967295"));
        foreach (string bad in new[] { "", "v", "^", ">=", "=", "1.", ".1", "1..2", "1.x", "-1", "+1", "1 .2", ">1", "~1.2", "4294967296", "^^1", "vv1", "==1" })
            Assert.True(VersionRange.Parse(bad) is null, $"`{bad}` is not a version range");

        Assert.Equal("1.2", VersionRange.Parse("=v1.2")!.ToString());
        Assert.Equal("^1.2", VersionRange.Parse("^1.2")!.ToString());
        Assert.Equal(">=1.2.3", VersionRange.Parse(">=1.2.3")!.ToString());
        Assert.Equal("1.0.42", VersionRange.Format([1, 0, 42]));
        Assert.Equal("", VersionRange.Format([]));
    }

    [Fact]
    public void Versions_compare_term_by_term_and_missing_terms_are_zero()
    {
        Assert.Equal(0, VersionRange.Compare([1, 2], [1, 2]));
        Assert.Equal(0, VersionRange.Compare([1, 2], [1, 2, 0, 0]));
        Assert.Equal(0, VersionRange.Compare([], [0]));
        Assert.True(VersionRange.Compare([1, 2], [1, 2, 0, 1]) < 0);
        Assert.True(VersionRange.Compare([1, 10], [1, 9, 99]) > 0);
        Assert.True(VersionRange.Compare([2], [1, 4294967295]) > 0);
        Assert.True(VersionRange.Compare([0, 0, 1], [0, 1]) < 0);
    }

    [Fact]
    public void A_compatible_range_keeps_the_first_term_that_is_not_zero()
    {
        static bool Accepts(string range, params uint[] version) => VersionRange.Parse(range)!.Accepts(version);
        Assert.True(Accepts("^1.2", 1, 2) && Accepts("^1.2", 1, 2, 0) && Accepts("^1.2", 1, 99) && Accepts("^1.2", 1, 2, 1));
        Assert.False(Accepts("^1.2", 1, 1, 9) || Accepts("^1.2", 2) || Accepts("^1.2", 0, 9));
        Assert.True(Accepts("^0.3", 0, 3) && Accepts("^0.3", 0, 3, 9));
        Assert.False(Accepts("^0.3", 0, 4) || Accepts("^0.3", 0, 2, 9) || Accepts("^0.3", 1));
        Assert.True(Accepts("^0.0.4", 0, 0, 4) && Accepts("^0.0.4", 0, 0, 4, 1));
        Assert.False(Accepts("^0.0.4", 0, 0, 5) || Accepts("^0.0.4", 0, 1));
        // All zeros: every term kept.
        Assert.True(Accepts("^0.0", 0, 0) && Accepts("^0.0", 0, 0, 7) && Accepts("^0", 0, 5));
        Assert.False(Accepts("^0.0", 0, 1) || Accepts("^0.0", 1) || Accepts("^0", 1));
        // A candidate with fewer terms than the range.
        Assert.True(Accepts("^1.0.0", 1));
        Assert.False(Accepts("^1.0.1", 1));

        Assert.True(Accepts("1.2", 1, 2) && Accepts("=1.2", 1, 2, 0));
        Assert.False(Accepts("1.2", 1, 2, 1) || Accepts("1.2", 1, 3));
        Assert.True(Accepts(">=1.2", 1, 2) && Accepts(">=1.2", 9));
        Assert.False(Accepts(">=1.2", 1, 1, 99));
    }
}
