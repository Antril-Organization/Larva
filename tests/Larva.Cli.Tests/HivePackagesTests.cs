namespace Larva.Cli.Tests;

/// <summary>
/// <c>larva hive</c> from a signing key to an installed package: keys, signed packages checked, what a registry has, what
/// is installed, trusting another key, and what each command says when it is not given what it needs.
/// </summary>
public sealed class HivePackagesTests
{
    private const string Raw = "into namespace Raw { public class Box { public static Peek(i32 v) : i32 { return v; } } }\n";

    /// <summary>A library project's file: <c>Me/&lt;name&gt; 1.2</c>, published to the bench's <c>registry</c> folder, and what else its HIVE chunk says.</summary>
    private static string Library(string name, string hive = "", string more = "") =>
        $"queen 1.0;\n\nchunk PROJ:\n   name: {name},\n   type: library,\n   version: v1.2,\n   author: Me\n\nchunk HIVE:\n   provider: ../registry{hive}\n{more}";

    [Fact]
    public void Hive_without_a_command_it_knows_shows_its_usage()
    {
        var larva = new Bench("hive-usage").In("here");
        foreach (string[] arguments in new string[][] { ["hive"], ["hive", "frobnicate"] })
        {
            var (code, output) = larva.Run(arguments);
            Assert.Equal(2, code);
            Assert.StartsWith("usage: larva hive key [-o file]", output);
            Assert.Contains("larva hive trust Author/Name fingerprint", output);
        }
    }

    [Fact]
    public void Key_writes_a_signing_key_and_never_over_one()
    {
        var bench = new Bench("hive-key");
        var larva = bench.In("keys");
        string file = Path.Combine(bench.Folder("keys"), "hive.key");
        string output = larva.Ok("hive", "key");
        Assert.Contains($"wrote {file}: keep it private (sign packages with `sign: hive.key` in HIVE)", output);
        Assert.Contains("PRIVATE KEY", File.ReadAllText(file));
        Assert.Equal(64, Bench.Value(output, "fingerprint:").Length);
        Assert.NotEmpty(Convert.FromBase64String(Bench.Value(output, "public key:")));

        string written = File.ReadAllText(file);
        var (code, again) = larva.Run("hive", "key");
        Assert.Equal(1, code);
        Assert.Contains($"larva hive: {file} exists: a key is not overwritten (name another file with -o)", again);
        Assert.Equal(written, File.ReadAllText(file));

        // -o names the file; another key each time.
        string other = larva.Ok("hive", "key", "-o", "other.key");
        Assert.Contains("sign: other.key", other);
        Assert.NotEqual(Bench.Value(output, "fingerprint:"), Bench.Value(other, "fingerprint:"));
    }

    [Fact]
    public void A_signed_package_is_published_checked_installed_and_restored()
    {
        var bench = new Bench("hive-signed");
        bench.Folder("registry");
        bench.Folder("raw", ("project.queen", Library("Raw", ",\n   sign: hive.key")), ("raw.ant", Raw));
        var raw = bench.In("raw");

        // The key the project names is not there yet: nothing is packed.
        var (code, output) = raw.Run("hive", "pack");
        Assert.Equal(1, code);
        Assert.Contains($"larva hive: signing key {Path.Combine(bench.Folder("raw"), "hive.key")} not found (make one with `larva hive key`)", output);
        Assert.False(File.Exists(Path.Combine(bench.Folder("raw"), "bin", "Raw-1.2.hive")));

        string key = raw.Ok("hive", "key");
        string fingerprint = Bench.Value(key, "fingerprint:"), publicKey = Bench.Value(key, "public key:");
        string published = raw.Ok("hive", "publish");
        Assert.Contains($"published Me/Raw 1.2 to {bench.Folder("registry")} (signed by {fingerprint[..16]})", published);
        Assert.DoesNotContain("the package is not signed", published);

        // verify: the file by itself, then against the author's key, then against another's.
        string package = Path.Combine("bin", "Raw-1.2.hive");
        string verified = raw.Ok("hive", "verify", package);
        Assert.Contains("Me/Raw 1.2 (compiled, gc default): 2 files, ", verified);
        Assert.Contains($"  signed by {fingerprint[..16]} (not checked: give --key)", verified);
        Assert.Contains("  every file matches its hash", verified);
        Assert.Contains($"  signature good ({fingerprint[..16]})", raw.Ok("hive", "verify", package, "--key", publicKey));
        string otherKey = Bench.Value(raw.Ok("hive", "key", "-o", "other.key"), "public key:");
        (code, output) = raw.Run("hive", "verify", package, "--key", otherKey);
        Assert.Equal(1, code);
        Assert.Contains($"larva hive: Me/Raw 1.2 says it was signed by key {fingerprint[..16]}, not by ", output);

        // info: the versions the project's registry has, and a package it does not have.
        string info = raw.Ok("hive", "info", "Me/Raw");
        Assert.Contains($"Me/Raw in {bench.Folder("registry")}:", info);
        Assert.Contains($"  1.2  signed {fingerprint[..16]}", info);
        (code, output) = raw.Run("hive", "info", "Me/Nothing");
        Assert.Equal(1, code);
        Assert.Contains($"{bench.Folder("registry")}: no Me/Nothing", output);

        // A project that asks for signatures installs it; nothing is installed before that.
        bench.Folder("app", ("project.queen", "queen 1.0;\n\nchunk PROJ:\n   name: app,\n   type: exe\n\nchunk HIVE:\n   provider: ../registry,\n   verify: strict\n\nchunk DEPS:\n   package: Me/Raw\n"),
            ("Program.ant", "import System;\nimport Raw;\ninto namespace App { Main() { Console.WriteLine(Box.Peek(4)); } }\n"));
        var app = bench.In("app");
        Assert.Contains($"no packages in {bench.Cache}", app.Ok("hive", "list"));
        (code, output) = app.Run("hive", "restore");
        Assert.Equal(1, code);
        Assert.Contains("larva hive: app has no hive.lock: run `larva hive install`", output);

        string installed = app.Ok("hive", "install");
        Assert.Contains("  Me/Raw 1.2\n", installed.ReplaceLineEndings("\n"));
        Assert.Contains("installed 1 package(s); pinned in hive.lock", installed);
        string list = app.Ok("hive", "list");
        Assert.Contains("Me/Raw 1.2", list);
        Assert.Contains($"1 in {bench.Cache}", list);
        Assert.Contains("restored 1 package(s)", app.Ok("hive", "restore"));
        Assert.Contains("no errors", app.Ok("build", "--check"));
    }

    [Fact]
    public void A_package_signed_by_another_key_is_refused_until_that_key_is_trusted()
    {
        var bench = new Bench("hive-trust");
        bench.Folder("registry");
        bench.Folder("raw", ("project.queen", Library("Raw", ",\n   sign: hive.key")), ("raw.ant", Raw));
        var raw = bench.In("raw");
        string fingerprint = Bench.Value(raw.Ok("hive", "key"), "fingerprint:");
        raw.Ok("hive", "publish");
        bench.Folder("app", ("project.queen", "queen 1.0;\n\nchunk PROJ:\n   name: app,\n   type: exe\n\nchunk HIVE:\n   provider: ../registry\n\nchunk DEPS:\n   package: Me/Raw\n"));
        var app = bench.In("app");

        // The key this machine knows the package by is another one.
        string known = new string('0', 48) + "AABBCCDDEEFF0011";
        Assert.Contains("Me/Raw may now be signed by 0000000000000000", app.Ok("hive", "trust", "Me/Raw", known));
        var (code, output) = app.Run("hive", "install");
        Assert.Equal(1, code);
        Assert.Contains($"larva hive: Me/Raw 1.2 is signed by key {fingerprint[..16]}, not by the key it was installed with (0000000000000000)", output);
        Assert.Contains($"`hive trust Me/Raw {fingerprint}`", output);
        Assert.False(File.Exists(Path.Combine(bench.Folder("app"), "hive.lock")));

        app.Ok("hive", "trust", "Me/Raw", fingerprint);
        Assert.Contains("installed 1 package(s)", app.Ok("hive", "install"));

        // A fingerprint is 64 digits, of a package without a version.
        foreach (string[] wrong in new string[][] { ["Me/Raw", "abc"], ["Me/Raw@1.2", fingerprint], ["Me/Raw"], [] })
        {
            (code, output) = app.Run(["hive", "trust", .. wrong]);
            Assert.Equal(1, code);
            Assert.Contains("larva hive: larva hive trust Author/Name fingerprint (64 hex digits, from `larva hive info` or the author)", output);
        }
    }

    [Fact]
    public void A_package_says_what_it_needs_and_add_replaces_the_entry_of_a_package_already_there()
    {
        var bench = new Bench("hive-needs");
        bench.Folder("registry");
        bench.Folder("raw", ("project.queen", Library("Raw")), ("raw.ant", Raw));
        string published = bench.In("raw").Ok("hive", "publish");
        Assert.Contains("note: the package is not signed (set `sign` in HIVE); projects with `verify: strict` refuse it", published);
        Assert.Contains("published Me/Raw 1.2", published);
        Assert.Contains("(unsigned)", published);
        Assert.Contains("  unsigned", bench.In("raw").Ok("hive", "verify", Path.Combine("bin", "Raw-1.2.hive")));

        // A library that uses it: its package names it, and so does the registry.
        bench.Folder("upper", ("project.queen", Library("Upper", ",\n   verify: hashes", "\nchunk DEPS:\n   package: Me/Raw@1.2\n")),
            ("upper.ant", "import Raw;\ninto namespace Upper { public Twice(i32 v) : i32 { return Box.Peek(v) * 2; } }\n"));
        var upper = bench.In("upper");
        upper.Ok("hive", "install");
        upper.Ok("hive", "publish");
        Assert.Contains("  needs Me/Raw@1.2", upper.Ok("hive", "verify", Path.Combine("bin", "Upper-1.2.hive")));
        Assert.Contains("  1.2  unsigned  needs Me/Raw@1.2", upper.Ok("hive", "info", "Me/Upper"));

        // info outside a project asks this machine's registry (hive.provider); a project can be named too.
        var outside = bench.In("outside");
        outside.Ok("config", "hive.provider", bench.Folder("registry"));
        Assert.Contains("  1.2  unsigned", outside.Ok("hive", "info", "Me/Raw"));
        Assert.Contains("  1.2  unsigned", outside.Ok("hive", "info", "Me/Raw", Path.Combine("..", "upper")));

        // add: the entry of a package already in DEPS is replaced where it is (its comma kept), not repeated.
        string text = "queen 1.0;\n\nchunk PROJ:\n   name: app,\n   type: exe\n\nchunk HIVE:\n   provider: ../registry,\n   verify: hashes\n\nchunk DEPS:\n   package: Me/Raw,\n   package: Me/Upper\n\nchunk NOTES:\n   seen: true\n";
        string queen = Path.Combine(bench.Folder("app", ("project.queen", text)), "project.queen");
        var app = bench.In("app");
        Assert.Contains("added `package: Me/Raw@1.2` to project.queen", app.Ok("hive", "add", "Me/Raw@1.2"));
        Assert.Equal(text.Replace("package: Me/Raw,", "package: Me/Raw@1.2,"), File.ReadAllText(queen));
        app.Ok("hive", "add", "Me/Upper@1.2");
        Assert.Equal(text.Replace("package: Me/Raw,", "package: Me/Raw@1.2,").Replace("package: Me/Upper\n", "package: Me/Upper@1.2\n"), File.ReadAllText(queen));
    }

    [Fact]
    public void Each_command_says_what_it_needs_when_it_is_not_given()
    {
        var bench = new Bench("hive-needs-more");
        var nowhere = bench.In("nowhere");
        foreach (string command in new[] { "pack", "publish", "install", "restore" })
        {
            var (code, output) = nowhere.Run("hive", command);
            Assert.Equal(1, code);
            Assert.Contains("larva hive: no project.queen here", output);
        }
        var cases = new (string[] Arguments, string Message)[]
        {
            (["pack", "elsewhere"], "larva hive: no project at elsewhere"),
            (["add"], "larva hive: larva hive add Author/Name[@version]"),
            (["add", "nonsense"], "larva hive: larva hive add Author/Name[@version]"),
            (["add", "Me/Raw"], "larva hive: no project.queen here"),
            (["verify"], "larva hive: larva hive verify file.hive"),
            (["verify", "nothing.hive"], "larva hive: Could not find file"),
            (["info"], "larva hive: larva hive info Author/Name"),
            (["info", "Me/Raw@1.2"], "larva hive: larva hive info Author/Name"),
        };
        foreach (var (arguments, message) in cases)
        {
            var (code, output) = nowhere.Run(["hive", .. arguments]);
            Assert.True(code == 1, $"larva hive {string.Join(" ", arguments)} exited {code}: {output}");
            Assert.Contains(message, output);
        }
    }

    [Fact]
    public void A_project_with_errors_or_that_does_not_compile_is_not_packed()
    {
        var bench = new Bench("hive-broken");
        bench.Folder("wrong", ("project.queen", "queen 1.0;\n\nchunk PROJ:\n   name: Raw,\n   type: nonsense\n"), ("raw.ant", Raw));
        var (code, output) = bench.In("wrong").Run("hive", "pack");
        Assert.Equal(1, code);
        Assert.Contains("project.queen(5,10): error QN124", output);
        Assert.Contains("larva hive: the project has errors", output);

        string broken = bench.Folder("broken", ("project.queen", Library("Raw")), ("raw.ant", "into namespace Raw { public Peek(i32 v) : i32 { return nope; } }\n"));
        (code, output) = bench.In("broken").Run("hive", "pack");
        Assert.Equal(1, code);
        Assert.Contains("error AN2033: unknown name `nope`", output);
        Assert.Contains("larva hive: Raw does not compile: nothing was packed", output);
        Assert.False(Directory.Exists(Path.Combine(broken, "bin")) && Directory.GetFiles(Path.Combine(broken, "bin"), "*.hive").Length > 0);
    }
}
