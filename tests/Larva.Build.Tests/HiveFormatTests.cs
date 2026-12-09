using System.IO.Compression;
using System.Text;
using Hive;

namespace Larva.Build.Tests;

/// <summary>
/// A Hive package as a contract: its manifest (<c>hive.json</c>) as it is written and every way it is refused; the
/// package file (a zip) as it is made, opened and unpacked, and every way it is refused (not a zip, no manifest,
/// signatures, files that are not listed, missing, repeated, changed or too large, paths that leave the package); signing
/// keys; and what the packer makes of a project (and refuses to). Each refusal with its exact message. Everything is
/// made in a temporary folder.
/// </summary>
public sealed class HiveFormatTests : IDisposable
{
    private readonly string root = TestEnvironment.TempFolder("hive-format");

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

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>A zip with these entries, in order (names may repeat).</summary>
    private static byte[] Zip(params (string Name, byte[] Bytes)[] entries)
    {
        var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in entries)
            {
                using var written = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                written.Write(bytes);
            }
        }
        return output.ToArray();
    }

    private static string Listed(string path, byte[] bytes) => $$"""{"path":"{{path}}","size":{{bytes.Length}},"sha256":"{{HiveManifest.Hash(bytes)}}"}""";

    /// <summary>A manifest of <c>T/Geo 1.0.0</c> that lists <paramref name="files"/> (JSON objects), with more properties.</summary>
    private static byte[] Manifest(string files = "", string more = "") => Utf8($$"""{"package":"T/Geo","version":"1.0.0"{{more}},"dependencies":[],"files":[{{files}}]}""");

    private static readonly byte[] A = Utf8("the first file"), B = Utf8("the second");

    /// <summary>A well-made unsigned package of two files.</summary>
    private static byte[] Good() => Zip(("hive.json", Manifest($"{Listed("lib/a.lvo", A)},{Listed("data/b.txt", B)}")), ("lib/a.lvo", A), ("data/b.txt", B));

    private static string Refused(byte[] package, string? publicKey = null, bool requireSignature = false) =>
        Told.Refused(() => HiveArchive.Open(package, publicKey, requireSignature));

    // ── the manifest ──

    [Fact]
    public void A_manifest_is_written_as_indented_camel_case_JSON_without_nulls()
    {
        var manifest = new HiveManifest
        {
            Package = "Acme/Json",
            Version = "1.2.0",
            License = "MIT",
            Command = "json-fmt",
            Dependencies = [new HiveDependency("Acme/Text", "^1.0"), new HiveDependency("Acme/Any", "")],
            Files = [new HiveFile("lib/Json.lvo", 12, new string('a', 64))],
        };
        string expected = """
            {
              "format": 1,
              "package": "Acme/Json",
              "version": "1.2.0",
              "license": "MIT",
              "kind": "compiled",
              "command": "json-fmt",
              "dependencies": [
                {
                  "package": "Acme/Text",
                  "version": "^1.0"
                },
                {
                  "package": "Acme/Any",
                  "version": ""
                }
              ],
              "files": [
                {
                  "path": "lib/Json.lvo",
                  "size": 12,
                  "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
                }
              ]
            }
            """;
        Assert.Equal(expected.ReplaceLineEndings("\n"), Encoding.UTF8.GetString(manifest.ToBytes()).ReplaceLineEndings("\n"));

        var read = HiveManifest.Parse(manifest.ToBytes());
        Assert.Equal((1, "Acme/Json", "1.2.0", null, "MIT", "compiled", null, "json-fmt", null), (read.Format, read.Package, read.Version, read.Description, read.License, read.Kind, read.Gc, read.Command, read.Key));
        Assert.Equal(manifest.Dependencies, read.Dependencies);
        Assert.Equal(manifest.Files, read.Files);
        Assert.Equal("Acme/Json", read.Reference.Id);
        Assert.Equal([1u, 2u, 0u], read.VersionTerms);
        // Written again, the same bytes.
        Assert.Equal(manifest.ToBytes(), read.ToBytes());
    }

    [Fact]
    public void A_manifest_reads_every_property_and_what_it_leaves_out_has_its_default()
    {
        var full = HiveManifest.Parse(Utf8($$"""
            { "format": 1, "package": "Acme/Json", "version": "v2.0", "description": "JSON, read and written", "license": "MIT", "kind": "source", "gc": "refcount", "command": "json",
              "dependencies": [ { "package": "Acme/Text", "version": ">=1.1" } ], "files": [ {{Listed("src/Json.ant", A)}} ], "key": "{{new string('f', 64)}}", "somethingNewer": [1, 2] }
            """));
        Assert.Equal(("Acme/Json", "v2.0", "JSON, read and written", "MIT", "source", "refcount", "json", new string('f', 64)), (full.Package, full.Version, full.Description, full.License, full.Kind, full.Gc, full.Command, full.Key));
        Assert.Equal([new HiveDependency("Acme/Text", ">=1.1")], full.Dependencies);
        Assert.Equal([new HiveFile("src/Json.ant", A.Length, HiveManifest.Hash(A))], full.Files);
        Assert.Equal([2u, 0u], full.VersionTerms);

        var least = HiveManifest.Parse(Utf8("""{ "format": 1, "kind": "compiled", "package": "A/B", "version": "1", "dependencies": [], "files": [] }"""));
        Assert.Equal((1, "compiled", null, null, null, null), (least.Format, least.Kind, least.Gc, least.Command, least.Description, least.License));
        Assert.Empty(least.Dependencies);
        Assert.Empty(least.Files);
        Assert.Null(least.Key);
        // A format of 0 is the first one, as one that says none.
        Assert.Equal(1, HiveManifest.Parse(Utf8("""{ "format": 0, "package": "A/B", "version": "1", "dependencies": [], "files": [] }""")).Format);
    }

    [Fact]
    public void A_manifest_that_is_not_one_is_refused()
    {
        string Parse(string json) => Told.Refused(() => HiveManifest.Parse(Utf8(json)));
        Assert.StartsWith("hive.json is not valid: ", Parse("not json"), StringComparison.Ordinal);
        Assert.StartsWith("hive.json is not valid: ", Parse(""), StringComparison.Ordinal);
        Assert.StartsWith("hive.json is not valid: ", Parse("[]"), StringComparison.Ordinal);
        Assert.StartsWith("hive.json is not valid: ", Parse("""{ "package": "A/B", "version": 1 }"""), StringComparison.Ordinal);
        // What a package must say.
        Assert.StartsWith("hive.json is not valid: ", Parse("""{ "version": "1.0" }"""), StringComparison.Ordinal);
        Assert.StartsWith("hive.json is not valid: ", Parse("""{ "package": "A/B" }"""), StringComparison.Ordinal);
        Assert.StartsWith("hive.json is not valid: ", Parse("{}"), StringComparison.Ordinal);
        Assert.Equal("hive.json is empty", Parse("null"));
        Assert.Equal("the package is in format 2; this Hive reads up to 1: update Hive", Parse("""{ "format": 2, "package": "A/B", "version": "1.0" }"""));
    }

    [Fact]
    public void A_manifest_names_its_package_its_version_and_its_command_properly()
    {
        string Parse(string json) => Told.Refused(() => HiveManifest.Parse(Utf8(json)));
        Assert.Equal("`Json` is not a package name (Author/Name)", Parse("""{ "package": "Json", "version": "1.0" }"""));
        Assert.Equal("`A/B@1.0` is not a package name (Author/Name)", Parse("""{ "package": "A/B@1.0", "version": "1.0" }"""));
        Assert.Equal("`../B` is not a package name (Author/Name)", Parse("""{ "package": "../B", "version": "1.0" }"""));
        Assert.Equal("`A/con` is not a package name (Author/Name)", Parse("""{ "package": "A/con", "version": "1.0" }"""));
        Assert.Equal("`` is not a package name (Author/Name)", Parse("""{ "package": "", "version": "1.0" }"""));
        Assert.Equal("`latest` is not a version", Parse("""{ "package": "A/B", "version": "latest" }"""));
        Assert.Equal("`^1.0` is not a version", Parse("""{ "package": "A/B", "version": "^1.0" }"""));
        Assert.Equal("`>=1.0` is not a version", Parse("""{ "package": "A/B", "version": ">=1.0" }"""));
        Assert.Equal("`1.0/../..` is not a version", Parse("""{ "package": "A/B", "version": "1.0/../.." }"""));
        Assert.Equal("`` is not a version", Parse("""{ "package": "A/B", "version": "" }"""));
        Assert.Equal("`Json Fmt` is not a tool command (lower-case letters, digits and `-`)", Parse("""{ "package": "A/B", "version": "1.0", "command": "Json Fmt" }"""));
        Assert.Equal("`../x` is not a tool command (lower-case letters, digits and `-`)", Parse("""{ "package": "A/B", "version": "1.0", "command": "../x" }"""));
        Assert.Equal("`` is not a tool command (lower-case letters, digits and `-`)", Parse("""{ "package": "A/B", "version": "1.0", "command": "" }"""));
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("lib/../../evil.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/Windows/x.dll")]
    [InlineData("lib\\\\x.lvo")]
    [InlineData("hive.json")]
    [InlineData("hive.sig")]
    [InlineData("lib/nul.txt")]
    [InlineData("lib//x")]
    [InlineData("lib/x.")]
    [InlineData("")]
    public void A_manifest_that_names_an_unsafe_path_is_refused(string path)
    {
        string json = $$"""{ "package": "A/B", "version": "1.0", "files": [ { "path": "lib/ok.lvo", "size": 1, "sha256": "{{new string('0', 64)}}" }, { "path": "{{path}}", "size": 1, "sha256": "{{new string('0', 64)}}" } ] }""";
        Assert.Equal($"the package names an unsafe path: `{path.Replace("\\\\", "\\")}`", Told.Refused(() => HiveManifest.Parse(Utf8(json))));
    }

    [Fact]
    public void A_manifest_describes_each_file_by_its_size_and_its_hash()
    {
        string Parse(string file) => Told.Refused(() => HiveManifest.Parse(Utf8($$"""{ "package": "A/B", "version": "1.0", "files": [ {{file}} ] }""")));
        Assert.Equal("the package describes `a.txt` badly", Parse($$"""{ "path": "a.txt", "size": -1, "sha256": "{{new string('0', 64)}}" }"""));
        Assert.Equal("the package describes `a.txt` badly", Parse("""{ "path": "a.txt", "size": 1, "sha256": "abc" }"""));
        Assert.Equal("the package describes `a.txt` badly", Parse($$"""{ "path": "a.txt", "size": 1, "sha256": "{{new string('0', 65)}}" }"""));
        Assert.Equal("the package describes `a.txt` badly", Parse("""{ "path": "a.txt", "size": 1, "sha256": "" }"""));
    }

    [Fact]
    public void A_manifests_dependencies_are_package_references()
    {
        string Parse(string dependency) => Told.Refused(() => HiveManifest.Parse(Utf8($$"""{ "package": "A/B", "version": "1.0", "files": [], "dependencies": [ { "package": "A/Ok", "version": "^1.0" }, {{dependency}} ] }""")));
        Assert.Equal("the package needs `Json@1.0`, which is not a package reference", Parse("""{ "package": "Json", "version": "1.0" }"""));
        Assert.Equal("the package needs `A/B@latest`, which is not a package reference", Parse("""{ "package": "A/B", "version": "latest" }"""));
        // The version goes apart.
        Assert.Equal("the package needs `A/B@1.0@`, which is not a package reference", Parse("""{ "package": "A/B@1.0", "version": "" }"""));
        Assert.Equal("the package needs `../B@`, which is not a package reference", Parse("""{ "package": "../B", "version": "" }"""));
    }

    [Fact]
    public void A_manifest_that_leaves_out_what_has_a_default_has_the_default()
    {
        var least = HiveManifest.Parse(Utf8("""{ "package": "A/B", "version": "1" }"""));
        Assert.Equal((1, "compiled"), (least.Format, least.Kind));
        Assert.Empty(least.Dependencies);
        Assert.Empty(least.Files);
    }

    [Fact]
    public void A_manifest_with_nulls_where_values_go_is_refused()
    {
        foreach (string json in new[]
                 {
                     """{ "package": "A/B", "version": "1.0", "dependencies": [], "files": null }""",
                     """{ "package": "A/B", "version": "1.0", "dependencies": null, "files": [] }""",
                     """{ "package": "A/B", "version": "1.0", "dependencies": [], "files": [ null ] }""",
                     """{ "package": "A/B", "version": "1.0", "dependencies": [], "files": [ { "path": "a.txt", "size": 1 } ] }""",
                     """{ "package": "A/B", "version": "1.0", "dependencies": [], "files": [ { "size": 1, "sha256": "00" } ] }""",
                     """{ "package": "A/B", "version": "1.0", "files": [], "dependencies": [ null ] }""",
                     """{ "package": "A/B", "version": "1.0", "files": [], "dependencies": [ { "package": "A/C" } ] }""",
                     """{ "package": "A/B", "version": "1.0", "files": [], "dependencies": [ { "version": "1.0" } ] }""",
                     """{ "package": null, "version": "1.0", "dependencies": [], "files": [] }""",
                     """{ "package": "A/B", "version": null, "dependencies": [], "files": [] }""",
                 })
        {
            try
            {
                HiveManifest.Parse(Utf8(json));
                Assert.Fail($"read: {json}");
            }
            catch (HiveException)
            {
            }
            catch (Exception e)
            {
                Assert.Fail($"{e.GetType().Name} for {json}");
            }
        }
    }

    [Fact]
    public void A_hash_is_SHA_256_in_lower_case_hexadecimal()
    {
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", HiveManifest.Hash([]));
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", HiveManifest.Hash("abc"u8));
    }

    // ── paths ──

    [Fact]
    public void A_path_in_a_package_is_relative_plain_and_no_device()
    {
        foreach (string safe in new[] { "a", "lib/Geo.lvo", "data/sub/deep/x.bin", "with space/in name.txt", ".hidden", "a.b.c", "ñandú/日本.txt", "CONSOLE.txt", "com.txt", "lpt10", new string('a', 240), "package.queen", "HIVE.JSON" })
            Assert.True(HiveArchive.SafePath(safe), safe);
        foreach (string unsafePath in new[]
                 {
                     "", "/a", "a/", "a//b", ".", "..", "a/./b", "a/../b", "../a", "a/..", "a\\b", "C:/a", "C:a", "a:b", "hive.json", "hive.sig",
                     "a.", "a/b./c", "a ", "a /b", "a\tb", "a\nb", "a\0b", "a<b", "a>b", "a\"b", "a|b", "a?b", "a*b",
                     "con", "CON", "Con.txt", "a/prn", "aux.h", "nul", "com1", "COM9.txt", "lpt1", "a/LPT5.x/b", new string('a', 241),
                 })
            Assert.False(HiveArchive.SafePath(unsafePath), unsafePath);
    }

    // ── making a package ──

    [Fact]
    public void A_package_is_its_manifest_then_its_files_in_order()
    {
        string a = Write("src/a.lvo", "the first file"), b = Write("src/b.txt", "the second");
        string path = At("out/deep/Geo.hive");
        var manifest = HiveArchive.Create(path, new HiveManifest { Package = "T/Geo", Version = "1.0.0", Files = [new HiveFile("stale", 1, "x")], Key = "stale" },
            new Dictionary<string, string> { ["lib/a.lvo"] = a, ["data/b.txt"] = b, ["Zed.txt"] = b }, null);
        // The files it was given, listed by path (ordinal), each with its size and hash; no key.
        Assert.Equal([new HiveFile("Zed.txt", 10, HiveManifest.Hash(B)), new HiveFile("data/b.txt", 10, HiveManifest.Hash(B)), new HiveFile("lib/a.lvo", 14, HiveManifest.Hash(A))], manifest.Files);
        Assert.Null(manifest.Key);
        Assert.False(File.Exists(path + ".partial"));

        using (var zip = ZipFile.OpenRead(path))
        {
            Assert.Equal(["hive.json", "Zed.txt", "data/b.txt", "lib/a.lvo"], zip.Entries.Select(e => e.FullName));
            // The same files always make the same package: fixed times.
            Assert.All(zip.Entries, e => Assert.Equal(new DateTime(2000, 1, 1), e.LastWriteTime.DateTime));
        }
        var opened = HiveArchive.Open(File.ReadAllBytes(path), null, requireSignature: false);
        Assert.Equal(manifest.ToBytes(), opened.ManifestBytes);
        Assert.Null(opened.Signature);
        Assert.Equal(["Zed.txt", "data/b.txt", "lib/a.lvo"], opened.Files.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(A, opened.Files["lib/a.lvo"]);
        Assert.Equal(B, opened.Files["data/b.txt"]);

        // Made again over the one that is there: the same bytes.
        byte[] first = File.ReadAllBytes(path);
        HiveArchive.Create(path, new HiveManifest { Package = "T/Geo", Version = "1.0.0" }, new Dictionary<string, string> { ["Zed.txt"] = b, ["lib/a.lvo"] = a, ["data/b.txt"] = b }, null);
        Assert.Equal(first, File.ReadAllBytes(path));
    }

    [Fact]
    public void A_package_with_no_files_is_a_manifest()
    {
        string path = At("Empty.hive");
        var manifest = HiveArchive.Create(path, new HiveManifest { Package = "T/Empty", Version = "0.1" }, new Dictionary<string, string>(), null);
        Assert.Empty(manifest.Files);
        var opened = HiveArchive.Open(File.ReadAllBytes(path), null, false);
        Assert.Empty(opened.Files);
        Assert.Equal("T/Empty", opened.Manifest.Package);
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("/abs.txt")]
    [InlineData("hive.json")]
    [InlineData("lib\\a.lvo")]
    [InlineData("aux")]
    public void A_package_is_not_made_with_an_unsafe_path(string inPackage)
    {
        string source = Write("src/a.lvo", "x");
        string path = At("Bad.hive");
        Assert.Equal($"`{inPackage}` cannot be a path in a package", Told.Refused(() => HiveArchive.Create(path, new HiveManifest { Package = "T/Bad", Version = "1.0" }, new Dictionary<string, string> { ["lib/ok.lvo"] = source, [inPackage] = source }, null)));
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".partial"));
    }

    [Fact]
    public void A_signed_package_carries_its_signature_and_its_keys_fingerprint()
    {
        var (privatePem, publicKey, fingerprint) = HiveKeys.Generate();
        string path = At("Signed.hive");
        var manifest = HiveArchive.Create(path, new HiveManifest { Package = "T/Signed", Version = "1.0" }, new Dictionary<string, string> { ["a.txt"] = Write("a.txt", "a") }, privatePem);
        Assert.Equal(fingerprint, manifest.Key);
        using (var zip = ZipFile.OpenRead(path))
            Assert.Equal(["hive.json", "hive.sig", "a.txt"], zip.Entries.Select(e => e.FullName));
        byte[] package = File.ReadAllBytes(path);
        var opened = HiveArchive.Open(package, publicKey, requireSignature: true);
        Assert.Equal(fingerprint, opened.Manifest.Key);
        Assert.True(HiveKeys.Verify(opened.ManifestBytes, opened.Signature!, publicKey));
        // Asked for or not, a key that is given is checked; without one a signature is carried, not checked.
        Assert.NotNull(HiveArchive.Open(package, publicKey, requireSignature: false).Signature);
        Assert.NotNull(HiveArchive.Open(package, null, requireSignature: false).Signature);
    }

    // ── opening a package ──

    [Fact]
    public void What_is_not_a_zip_is_not_a_package()
    {
        Assert.StartsWith("not a Hive package: ", Refused([]), StringComparison.Ordinal);
        Assert.StartsWith("not a Hive package: ", Refused(Utf8("queen 1.0;\nchunk PROJ:\n")), StringComparison.Ordinal);
        Assert.StartsWith("not a Hive package: ", Refused(new byte[4096]), StringComparison.Ordinal);
        byte[] good = Good();
        Assert.StartsWith("not a Hive package: ", Refused(good[..(good.Length / 2)]), StringComparison.Ordinal);
    }

    [Fact]
    public void A_zip_without_a_manifest_is_not_a_package()
    {
        Assert.Equal("the package has no hive.json", Refused(Zip(("lib/a.lvo", A))));
        Assert.Equal("the package has no hive.json", Refused(Zip()));
        Assert.Equal("the package has no hive.json", Refused(Zip(("HIVE.JSON", Manifest()), ("sub/hive.json", Manifest()))));
        // Its manifest is checked like any manifest.
        Assert.StartsWith("hive.json is not valid: ", Refused(Zip(("hive.json", Utf8("{")))), StringComparison.Ordinal);
        Assert.Equal("the package names an unsafe path: `../evil.txt`", Refused(Zip(("hive.json", Manifest(Listed("../evil.txt", A))), ("../evil.txt", A))));
    }

    [Fact]
    public void A_well_made_package_opens_with_its_files()
    {
        var opened = HiveArchive.Open(Good(), null, false);
        Assert.Equal(("T/Geo", "1.0.0"), (opened.Manifest.Package, opened.Manifest.Version));
        Assert.Equal(2, opened.Files.Count);
        Assert.Equal(A, opened.Files["lib/a.lvo"]);
        // Folders written as entries of their own carry nothing, and the manifest need not be first.
        opened = HiveArchive.Open(Zip(("lib/", []), ("lib/a.lvo", A), ("data/", []), ("hive.json", Manifest(Listed("lib/a.lvo", A)))), null, false);
        Assert.Equal(["lib/a.lvo"], opened.Files.Keys);
        // A file of no bytes is a file.
        opened = HiveArchive.Open(Zip(("hive.json", Manifest(Listed("empty.txt", []))), ("empty.txt", [])), null, false);
        Assert.Equal([], opened.Files["empty.txt"]);
    }

    [Fact]
    public void A_package_carries_exactly_the_files_its_manifest_lists()
    {
        byte[] manifest = Manifest($"{Listed("lib/a.lvo", A)},{Listed("data/b.txt", B)}");
        Assert.Equal("the package carries `extra.dll`, which its manifest does not list", Refused(Zip(("hive.json", manifest), ("lib/a.lvo", A), ("data/b.txt", B), ("extra.dll", [1, 2, 3]))));
        Assert.Equal("the package carries `LIB/a.lvo`, which its manifest does not list", Refused(Zip(("hive.json", manifest), ("LIB/a.lvo", A), ("data/b.txt", B))));
        Assert.Equal("the package carries `../evil.txt`, which its manifest does not list", Refused(Zip(("hive.json", manifest), ("lib/a.lvo", A), ("data/b.txt", B), ("../evil.txt", [1]))));
        Assert.Equal("the package carries `lib\\a.lvo`, which its manifest does not list", Refused(Zip(("hive.json", manifest), ("lib\\a.lvo", A), ("data/b.txt", B))));
        // A folder entry that carries bytes is a file.
        Assert.Equal("the package carries `more/`, which its manifest does not list", Refused(Zip(("hive.json", manifest), ("lib/a.lvo", A), ("data/b.txt", B), ("more/", [1]))));
        Assert.Equal("the package lists `data/b.txt` but does not carry it", Refused(Zip(("hive.json", manifest), ("lib/a.lvo", A))));
        Assert.Equal("the package lists `lib/a.lvo` but does not carry it", Refused(Zip(("hive.json", manifest))));
        Assert.Equal("the package carries `lib/a.lvo` twice", Refused(Zip(("hive.json", manifest), ("lib/a.lvo", A), ("data/b.txt", B), ("lib/a.lvo", A))));
    }

    [Fact]
    public void Every_file_matches_the_size_and_the_hash_its_manifest_gives()
    {
        const string damaged = " in T/Geo 1.0.0 does not match its hash: the package is damaged or was changed";
        byte[] manifest = Manifest($"{Listed("lib/a.lvo", A)},{Listed("data/b.txt", B)}");
        // The same size, other bytes.
        Assert.Equal("`data/b.txt`" + damaged, Refused(Zip(("hive.json", manifest), ("lib/a.lvo", A), ("data/b.txt", Utf8("THE SECOND")))));
        // Fewer bytes than it says.
        Assert.Equal("`lib/a.lvo`" + damaged, Refused(Zip(("hive.json", manifest), ("lib/a.lvo", A[..5]), ("data/b.txt", B))));
        Assert.Equal("`lib/a.lvo`" + damaged, Refused(Zip(("hive.json", manifest), ("lib/a.lvo", []), ("data/b.txt", B))));
        // More: refused before it is read.
        Assert.Equal("`data/b.txt` is larger than the package says", Refused(Zip(("hive.json", manifest), ("lib/a.lvo", A), ("data/b.txt", [.. B, 0]))));
        // The right bytes under a wrong hash or size in the manifest.
        string wrongHash = $$"""{"path":"lib/a.lvo","size":{{A.Length}},"sha256":"{{new string('0', 64)}}"}""";
        Assert.Equal("`lib/a.lvo`" + damaged, Refused(Zip(("hive.json", Manifest(wrongHash)), ("lib/a.lvo", A))));
        string wrongSize = $$"""{"path":"lib/a.lvo","size":{{A.Length + 1}},"sha256":"{{HiveManifest.Hash(A)}}"}""";
        Assert.Equal("`lib/a.lvo`" + damaged, Refused(Zip(("hive.json", Manifest(wrongSize)), ("lib/a.lvo", A))));
    }

    /// <summary>What a zip says a file unpacks to is not believed: the bytes that really come out are counted.</summary>
    [Fact]
    public void A_file_that_unpacks_to_more_than_the_zip_says_is_refused()
    {
        byte[] large = new byte[5000];
        byte[] package = Zip(("hive.json", Manifest(Listed("lib/a.lvo", A))), ("lib/a.lvo", large));
        // The zip's directory now says the entry is as small as the manifest lists it.
        int directory = LastIndexOf(package, [0x50, 0x4B, 0x01, 0x02]);
        Assert.True(directory > 0);
        BitConverter.TryWriteBytes(package.AsSpan(directory + 24, 4), (uint)A.Length);
        string refused;
        try
        {
            HiveArchive.Open(package, null, false);
            refused = "(opened)";
        }
        catch (HiveException e)
        {
            refused = e.Message;
        }
        catch (InvalidDataException e)
        {
            // The zip reader itself may refuse the entry first.
            refused = "zip: " + e.Message;
        }
        // Refused either way: by its size, by the zip reader, or (a reader that stops at the size its directory says) by
        // its hash, as the bytes read are not the file the manifest lists.
        Assert.True(refused == "`lib/a.lvo` is larger than the package says" || refused.StartsWith("zip: ", StringComparison.Ordinal)
            || refused == "`lib/a.lvo` in T/Geo 1.0.0 does not match its hash: the package is damaged or was changed", refused);
    }

    private static int LastIndexOf(byte[] data, byte[] pattern)
    {
        for (int i = data.Length - pattern.Length; i >= 0; i--)
        {
            if (data.AsSpan(i, pattern.Length).SequenceEqual(pattern))
                return i;
        }
        return -1;
    }

    [Fact]
    public void A_package_stays_within_its_limits()
    {
        Assert.Equal(512L * 1024 * 1024, HiveArchive.MaxUnpacked);
        Assert.Equal(20_000, HiveArchive.MaxFiles);
        // What it says it unpacks to, before anything is unpacked.
        string huge = $$"""{"path":"a.bin","size":{{HiveArchive.MaxUnpacked}},"sha256":"{{new string('0', 64)}}"},{"path":"b.bin","size":1,"sha256":"{{new string('0', 64)}}"}""";
        Assert.Equal("the package unpacks to 536870913 bytes, more than 536870912", Refused(Zip(("hive.json", Manifest(huge)), ("a.bin", [1]), ("b.bin", [1]))));
        // A manifest of more than 1 MB, a signature of more than 4 KB.
        Assert.Equal("`hive.json` is larger than the package says", Refused(Zip(("hive.json", [.. Manifest(), .. Enumerable.Repeat((byte)' ', 1024 * 1024)]))));
        Assert.Equal("`hive.sig` is larger than the package says", Refused(Zip(("hive.json", Manifest()), ("hive.sig", new byte[4097]))));
        // More entries than files a package may carry (and its manifest and signature).
        var many = new (string, byte[])[HiveArchive.MaxFiles + 3];
        many[0] = ("hive.json", Manifest());
        for (int i = 1; i < many.Length; i++)
            many[i] = ($"f/{i}", []);
        Assert.Equal("the package has more than 20000 files", Refused(Zip(many)));
    }

    [Fact]
    public void Sizes_that_overflow_when_added_are_refused()
    {
        string huge = $$"""{"path":"a.bin","size":{{long.MaxValue}},"sha256":"{{new string('0', 64)}}"},{"path":"b.bin","size":{{long.MaxValue}},"sha256":"{{new string('0', 64)}}"}""";
        Assert.StartsWith("the package unpacks to ", Refused(Zip(("hive.json", Manifest(huge)), ("a.bin", [1]), ("b.bin", [1]))), StringComparison.Ordinal);
    }

    [Fact]
    public void A_manifest_that_lists_a_path_twice_is_refused()
    {
        Refused(Zip(("hive.json", Manifest($"{Listed("lib/a.lvo", A)},{Listed("lib/a.lvo", A)}")), ("lib/a.lvo", A)));
    }

    [Fact]
    public void A_package_with_a_file_and_a_folder_of_the_same_name_is_refused()
    {
        byte[] package = Zip(("hive.json", Manifest($"{Listed("a", A)},{Listed("a/b", B)}")), ("a", A), ("a/b", B));
        Told.Refused(() => HiveArchive.Extract(HiveArchive.Open(package, null, false), At("clash/1.0.0")));
    }

    // ── signatures ──

    [Fact]
    public void A_package_is_signed_by_the_key_that_is_expected_or_refused()
    {
        var (privatePem, publicKey, fingerprint) = HiveKeys.Generate();
        var other = HiveKeys.Generate();
        string source = Write("a.txt", "a");
        HiveArchive.Create(At("Signed.hive"), new HiveManifest { Package = "T/Geo", Version = "1.0.0" }, new Dictionary<string, string> { ["a.txt"] = source }, privatePem);
        HiveArchive.Create(At("Plain.hive"), new HiveManifest { Package = "T/Geo", Version = "1.0.0" }, new Dictionary<string, string> { ["a.txt"] = source }, null);
        byte[] signed = File.ReadAllBytes(At("Signed.hive")), plain = File.ReadAllBytes(At("Plain.hive"));

        const string unsigned = "T/Geo 1.0.0 is not signed (`verify: hashes` in HIVE accepts unsigned packages)";
        Assert.Equal(unsigned, Refused(plain, null, requireSignature: true));
        Assert.Equal(unsigned, Refused(plain, publicKey, requireSignature: true));
        // A key is expected: the package must be signed, required or not.
        Assert.Equal(unsigned, Refused(plain, publicKey, requireSignature: false));
        Assert.Equal("T/Geo 1.0.0 cannot be verified: no key is given for it (`verify: hashes` in HIVE accepts unsigned packages)", Refused(signed, null, requireSignature: true));
        Assert.Equal($"T/Geo 1.0.0 says it was signed by key {fingerprint[..16]}, not by {other.Fingerprint[..16]}", Refused(signed, other.PublicKey, requireSignature: true));
        Assert.Equal($"T/Geo 1.0.0 says it was signed by key {fingerprint[..16]}, not by {other.Fingerprint[..16]}", Refused(signed, other.PublicKey, requireSignature: false));

        const string broken = "the signature of T/Geo 1.0.0 does not match: the package was changed or is not its author's";
        // Another key's signature under the expected key's name; a signature that is not one; an empty one.
        byte[] manifest = Entry(signed, "hive.json");
        Assert.Equal(broken, Refused(Zip(("hive.json", manifest), ("hive.sig", HiveKeys.Sign(manifest, other.PrivatePem)), ("a.txt", Utf8("a"))), publicKey, true));
        Assert.Equal(broken, Refused(Zip(("hive.json", manifest), ("hive.sig", [1, 2, 3]), ("a.txt", Utf8("a"))), publicKey, true));
        Assert.Equal(broken, Refused(Zip(("hive.json", manifest), ("hive.sig", []), ("a.txt", Utf8("a"))), publicKey, true));
        // The manifest changed by a byte that JSON does not mind.
        Assert.Equal(broken, Refused(Zip(("hive.json", [.. manifest, (byte)' ']), ("hive.sig", Entry(signed, "hive.sig")), ("a.txt", Utf8("a"))), publicKey, true));
        // A plain package given a manifest that names the key, with no signature: unsigned.
        Assert.Equal(unsigned, Refused(Zip(("hive.json", manifest), ("a.txt", Utf8("a"))), publicKey, true));
        // A signed package whose manifest names no key.
        byte[] keyless = Entry(plain, "hive.json");
        Assert.Equal($"T/Geo 1.0.0 says it was signed by key (none), not by {fingerprint[..16]}", Refused(Zip(("hive.json", keyless), ("hive.sig", HiveKeys.Sign(keyless, privatePem)), ("a.txt", Utf8("a"))), publicKey, true));
    }

    private static byte[] Entry(byte[] package, string name)
    {
        using var zip = new ZipArchive(new MemoryStream(package), ZipArchiveMode.Read);
        using var stream = zip.GetEntry(name)!.Open();
        var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }

    [Fact]
    public void A_fingerprint_is_shortened_for_messages()
    {
        Assert.Equal("(none)", HiveArchive.Short(null));
        Assert.Equal("0123456789abcdef", HiveArchive.Short("0123456789abcdef0123"));
        Assert.Equal("abc", HiveArchive.Short("abc"));
        Assert.Equal("", HiveArchive.Short(""));
    }

    /// <summary>A package with any one byte changed opens or is refused as a package: nothing else is thrown.</summary>
    [Fact]
    public void A_package_with_a_byte_changed_opens_or_is_refused()
    {
        string source = Write("a.txt", string.Concat(Enumerable.Repeat("some text that compresses. ", 20)));
        HiveArchive.Create(At("Fuzz.hive"), new HiveManifest { Package = "T/Geo", Version = "1.0.0" }, new Dictionary<string, string> { ["a.txt"] = source, ["lib/b.lvo"] = source }, null);
        byte[] package = File.ReadAllBytes(At("Fuzz.hive"));
        var others = new SortedDictionary<string, int>();
        for (int at = 0; at < package.Length; at++)
        {
            foreach (byte change in new byte[] { 0x00, 0xFF, (byte)(package[at] ^ 0x01), (byte)(package[at] ^ 0x80) })
            {
                if (change == package[at])
                    continue;
                byte[] changed = [.. package];
                changed[at] = change;
                try
                {
                    HiveArchive.Open(changed, null, false);
                }
                catch (HiveException)
                {
                }
                catch (Exception e)
                {
                    others[e.GetType().Name] = others.GetValueOrDefault(e.GetType().Name) + 1;
                }
            }
        }
        Assert.True(others.Count == 0, string.Join(", ", others.Select(o => $"{o.Key} x{o.Value}")));
    }

    // ── unpacking ──

    [Fact]
    public void A_package_unpacks_whole_with_its_manifest_signature_and_stamp()
    {
        var (privatePem, publicKey, _) = HiveKeys.Generate();
        HiveArchive.Create(At("P.hive"), new HiveManifest { Package = "T/Geo", Version = "1.0.0" }, new Dictionary<string, string> { ["lib/a.lvo"] = Write("a", "A"), ["data/sub/b.txt"] = Write("b", "B") }, privatePem);
        var opened = HiveArchive.Open(File.ReadAllBytes(At("P.hive")), publicKey, true);
        string folder = At("cache/geo/1.0.0");
        HiveArchive.Extract(opened, folder, "the-stamp");
        string[] Files() => [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/')).Order(StringComparer.Ordinal)];
        Assert.Equal([".sha256", "data/sub/b.txt", "hive.json", "hive.sig", "lib/a.lvo"], Files());
        Assert.Equal("the-stamp", File.ReadAllText(Path.Combine(folder, ".sha256")));
        Assert.Equal(opened.ManifestBytes, File.ReadAllBytes(Path.Combine(folder, "hive.json")));
        Assert.Equal(opened.Signature, File.ReadAllBytes(Path.Combine(folder, "hive.sig")));
        Assert.Equal("B", File.ReadAllText(Path.Combine(folder, "data/sub/b.txt")));
        // Nothing half done is left beside it (the lock file is).
        Assert.Equal(["1.0.0", "1.0.0.lock"], Directory.EnumerateFileSystemEntries(At("cache/geo")).Select(Path.GetFileName).Order(StringComparer.Ordinal));

        // Unpacked again over what is there: what was there before is gone, and with no stamp none is written.
        File.WriteAllText(Path.Combine(folder, "left-over.txt"), "old");
        HiveArchive.Create(At("Q.hive"), new HiveManifest { Package = "T/Geo", Version = "1.0.0" }, new Dictionary<string, string> { ["only.txt"] = At("a") }, null);
        HiveArchive.Extract(HiveArchive.Open(File.ReadAllBytes(At("Q.hive")), null, false), folder);
        Assert.Equal(["hive.json", "only.txt"], Files());
    }

    /// <summary>
    /// Unpacking does not trust what it is handed: a path that would leave the package's folder is refused, nothing is
    /// written outside it, and nothing half done is left.
    /// </summary>
    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("../../evil.txt")]
    [InlineData("lib/../../evil.txt")]
    [InlineData("..")]
    public void Unpacking_never_writes_outside_the_packages_folder(string path)
    {
        var good = HiveArchive.Open(Good(), null, false);
        var hostile = good with { Files = new Dictionary<string, byte[]> { ["ok.txt"] = A, [path] = B } };
        string folder = At("cache/geo/1.0.0");
        Assert.Equal($"`{path}` would leave the package's folder", Told.Refused(() => HiveArchive.Extract(hostile, folder, "stamp")));
        Assert.False(Directory.Exists(folder));
        Assert.Empty(Directory.EnumerateFiles(root, "evil.txt", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateDirectories(At("cache/geo")));
        // What was installed before stays as it was.
        HiveArchive.Extract(good, folder, "good");
        Assert.Equal($"`{path}` would leave the package's folder", Told.Refused(() => HiveArchive.Extract(hostile, folder, "stamp")));
        Assert.Equal("good", File.ReadAllText(Path.Combine(folder, ".sha256")));
        Assert.False(File.Exists(Path.Combine(folder, "ok.txt")));
    }

    // ── keys ──

    [Fact]
    public void A_key_pair_signs_and_its_public_key_verifies()
    {
        var (privatePem, publicKey, fingerprint) = HiveKeys.Generate();
        Assert.StartsWith("-----BEGIN PRIVATE KEY-----", privatePem, StringComparison.Ordinal);
        Assert.Equal(publicKey, HiveKeys.PublicOf(privatePem));
        Assert.Equal(64, fingerprint.Length);
        Assert.Equal(fingerprint, fingerprint.ToLowerInvariant());
        Assert.Equal(fingerprint, HiveKeys.Fingerprint(publicKey));
        Assert.Equal(fingerprint, HiveKeys.Fingerprint(Convert.FromBase64String(publicKey)));
        Assert.Equal(HiveManifest.Hash(Convert.FromBase64String(publicKey)), fingerprint);
        Assert.True(LarvaDefaults.IsPublicKey(publicKey));
        Assert.NotEqual(fingerprint, HiveKeys.Generate().Fingerprint);

        byte[] data = Utf8("what is signed"), signature = HiveKeys.Sign(data, privatePem);
        Assert.True(HiveKeys.Verify(data, signature, publicKey));
        Assert.False(HiveKeys.Verify(Utf8("what is signed."), signature, publicKey));
        Assert.False(HiveKeys.Verify(data, signature, HiveKeys.Generate().PublicKey));
        byte[] changed = [.. signature];
        changed[^1] ^= 1;
        Assert.False(HiveKeys.Verify(data, changed, publicKey));
        Assert.False(HiveKeys.Verify(data, [], publicKey));
        Assert.False(HiveKeys.Verify(data, [1, 2, 3], publicKey));
        // A key that is not one verifies nothing (and throws nothing).
        Assert.False(HiveKeys.Verify(data, signature, "not base64!"));
        Assert.False(HiveKeys.Verify(data, signature, Convert.ToBase64String([1, 2, 3])));
        Assert.False(HiveKeys.Verify(data, signature, ""));
    }

    [Fact]
    public void What_is_not_a_private_key_is_refused_as_a_signing_key()
    {
        const string told = "not a Hive signing key (make one with `hive key`): ";
        Assert.StartsWith(told, Told.Refused(() => HiveKeys.PublicOf("not a key")), StringComparison.Ordinal);
        Assert.StartsWith(told, Told.Refused(() => HiveKeys.Sign([1], "")), StringComparison.Ordinal);
        Assert.StartsWith(told, Told.Refused(() => HiveKeys.Sign([1], "-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----\n")), StringComparison.Ordinal);
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        Assert.StartsWith(told, Told.Refused(() => HiveKeys.PublicOf(rsa.ExportPkcs8PrivateKeyPem())), StringComparison.Ordinal);
        // Making a package with it is refused the same way, and nothing is written.
        string source = Write("a.txt", "a");
        Assert.StartsWith(told, Told.Refused(() => HiveArchive.Create(At("Bad.hive"), new HiveManifest { Package = "T/Geo", Version = "1.0" }, new Dictionary<string, string> { ["a.txt"] = source }, "not a key")), StringComparison.Ordinal);
        Assert.False(File.Exists(At("Bad.hive")));
    }

    // ── packing a project ──

    private QueenProject Project(string folder, string body)
    {
        string file = Write($"{folder}/project.queen", "queen 1.0;\n" + body);
        var diagnostics = new List<QueenDiagnostic>();
        var project = QueenProject.Load(file, null, diagnostics);
        Assert.True(project is not null && !diagnostics.Any(d => d.IsError), string.Join("; ", diagnostics));
        return project!;
    }

    private (HiveManifest Manifest, HiveArchive.Opened Opened, string Queen) Pack(QueenProject project, string? gc = "default", string? privatePem = null)
    {
        string output = At($"packed/{Guid.NewGuid():N}.hive");
        var manifest = HivePacker.Pack(project, Path.Combine(project.Folder, "bin"), output, gc, privatePem);
        var opened = HiveArchive.Open(File.ReadAllBytes(output), null, false);
        return (manifest, opened, Encoding.UTF8.GetString(opened.Files[HivePacker.ProjectFile]));
    }

    private string NotPacked(QueenProject project) =>
        Told.Refused(() => HivePacker.Pack(project, Path.Combine(project.Folder, "bin"), At("packed/never.hive"), "default", null));

    [Fact]
    public void A_compiled_library_packs_its_objects_and_a_project_that_describes_it()
    {
        Write("Geo/Geo.ant", "source");
        Write("Geo/bin/Geo.lvo", "object");
        Write("Geo/bin/Extra.lvo", "object 2");
        Write("Geo/bin/notes.txt", "not packed");
        var project = Project("Geo", "chunk PROJ:\n   name: Geo,\n   type: library,\n   version: v1.4.2,\n   author: Test Author,\n   description: Shapes\nchunk BUILD:\n   stdlib: none\nchunk HIVE:\n   license: MIT\n");
        var (manifest, opened, queen) = Pack(project, gc: "refcount");
        Assert.Equal(("Test-Author/Geo", "1.4.2", "Shapes", "MIT", "compiled", "refcount", null, null), (manifest.Package, manifest.Version, manifest.Description, manifest.License, manifest.Kind, manifest.Gc, manifest.Command, manifest.Key));
        Assert.Empty(manifest.Dependencies);
        Assert.Equal(["lib/Extra.lvo", "lib/Geo.lvo", "package.queen"], manifest.Files.Select(f => f.Path));
        Assert.Equal("queen 1.0;\n\nchunk PROJ:\n   name: Geo,\n   type: library,\n   version: v1.4.2,\n   author: Test-Author\n\nchunk SOURCES:\n   scan: false\n\nchunk DEPS:\n   larvaobj: lib\n\n", queen);
        Assert.Equal(manifest.ToBytes(), opened.ManifestBytes);
    }

    [Fact]
    public void A_package_unpacked_loads_as_the_project_that_was_packed()
    {
        Write("Geo/bin/Geo.lvo", "object");
        Write("Geo/deps/Old.lvo", "object");
        Write("Geo/deps/more/A.lvo", "object");
        Write("Geo/deps/more/B.lvo", "object");
        Write("Geo/bindings/SDL3.lva", "assembly");
        Write("Geo/native/zlib.dll", "native");
        Write("Geo/data/unit.txt", "u");
        Write("Geo/data/deep/more.bin", "m");
        var project = Project("Geo", "chunk PROJ:\n   name: Geo,\n   type: library,\n   version: v2.0\nchunk BUILD:\n   stdlib: none\nchunk DEPS:\n   larvaobj: deps/Old.lvo,\n   larvaobj: deps/more,\n   assembly: bindings/SDL3.lva,\n   lib: native/zlib.dll,\n"
            + "   package: Acme/Text@^1.2,\n   package: Acme/Any\nchunk RESOURCES:\n   embed: data,\n   mark: data/unit.txt\nchunk HIVE:\n   package: Tester/Geo\n");
        var (manifest, opened, queen) = Pack(project);
        Assert.Equal(["data/deep/more.bin", "data/unit.txt", "lib/A.lvo", "lib/B.lvo", "lib/Geo.lvo", "lib/Old.lvo", "lib/SDL3.lva", "named/mark", "native/zlib.dll", "package.queen"], manifest.Files.Select(f => f.Path));
        Assert.Equal([new HiveDependency("Acme/Text", "^1.2"), new HiveDependency("Acme/Any", "")], manifest.Dependencies);
        Assert.Equal("queen 1.0;\n\nchunk PROJ:\n   name: Geo,\n   type: library,\n   version: v2.0,\n   author: Tester\n\nchunk SOURCES:\n   scan: false\n\n"
            + "chunk DEPS:\n   larvaobj: lib,\n   assembly: \"lib/SDL3.lva\",\n   lib: \"native/zlib.dll\",\n   package: Acme/Text@^1.2,\n   package: Acme/Any\n\n"
            + "chunk RESOURCES:\n   embed: \"data/deep/more.bin\",\n   embed: \"data/unit.txt\",\n   mark: \"named/mark\"\n", queen);

        string folder = At("installed/geo/2.0");
        HiveArchive.Extract(opened, folder);
        var diagnostics = new List<QueenDiagnostic>();
        var installed = QueenProject.Load(Path.Combine(folder, HivePacker.ProjectFile), null, diagnostics)!;
        Assert.DoesNotContain(diagnostics, d => d.IsError);
        Assert.Equal(("Geo", ProjectKind.Library, "Tester", "package"), (installed.Name, installed.Kind, installed.Author, installed.Profile!.Name));
        Assert.Equal(project.Version, installed.Version);
        Assert.Empty(installed.Sources);
        Assert.Equal(["lib", "lib/SDL3.lva"], installed.Libraries.Select(l => Path.GetRelativePath(folder, l).Replace('\\', '/')));
        Assert.Equal(["native/zlib.dll"], installed.NativeLibraries.Select(l => Path.GetRelativePath(folder, l).Replace('\\', '/')));
        Assert.Equal(project.Packages.Select(p => p.ToString()), installed.Packages.Select(p => p.ToString()));
        // The same resources under the same names, with the same bytes.
        Assert.Equal(project.Resources.Select(r => (r.Name, File.ReadAllText(r.File))).Order(), installed.Resources.Select(r => (r.Name, File.ReadAllText(r.File))).Order());
    }

    [Fact]
    public void A_source_package_carries_the_sources_and_not_the_objects()
    {
        Write("Geo/Geo.ant", "geo");
        Write("Geo/shapes/Circle.ant", "circle");
        Write("Geo/bin/Geo.lvo", "object");
        Write("Shared/Util.ant", "util");
        Write("Other/Util.ant", "another util");
        var project = Project("Geo", "chunk PROJ:\n   name: Geo,\n   type: library,\n   version: v1.0,\n   author: Tester\nchunk BUILD:\n   stdlib: none\nchunk SOURCES:\n   include: [../Shared/Util.ant, ../Other/Util.ant]\nchunk HIVE:\n   publish: source\n");
        var (manifest, opened, queen) = Pack(project, gc: "refcount");
        Assert.Equal(("source", null), (manifest.Kind, manifest.Gc));
        // A source from outside the project goes under `shared/` and a name of its folder, so two of the same name do not meet.
        var files = manifest.Files.Select(f => f.Path).ToList();
        Assert.Equal(5, files.Count);
        Assert.Equal(["package.queen", "src/Geo.ant", "src/shapes/Circle.ant"], files.Where(f => !f.StartsWith("src/shared/", StringComparison.Ordinal)));
        var shared = files.Where(f => f.StartsWith("src/shared/", StringComparison.Ordinal)).ToList();
        Assert.All(shared, f => Assert.Matches("^src/shared/[0-9a-f]{8}/Util\\.ant$", f));
        Assert.Equal(["another util", "util"], shared.Select(f => Encoding.UTF8.GetString(opened.Files[f])).Order());
        Assert.Equal("queen 1.0;\n\nchunk PROJ:\n   name: Geo,\n   type: library,\n   version: v1.0,\n   author: Tester\n\nchunk SOURCES:\n   scan: false,\n   include: src/**\n\n", queen);

        // Unpacked, its sources are the project's.
        string folder = At("installed/geo-src");
        HiveArchive.Extract(opened, folder);
        var installed = QueenProject.Load(Path.Combine(folder, HivePacker.ProjectFile), null, [])!;
        Assert.Equal(4, installed.Sources.Count);
        Assert.Empty(installed.Libraries);
    }

    [Fact]
    public void A_tool_packs_its_command()
    {
        Write("Nest/bin/Nest.lvo", "object");
        var project = Project("Nest", "chunk PROJ:\n   name: Nest,\n   type: tool,\n   command: nest-db,\n   version: v0.3,\n   author: Tester\nchunk BUILD:\n   stdlib: none\n");
        var (manifest, _, queen) = Pack(project);
        Assert.Equal("nest-db", manifest.Command);
        Assert.Equal("queen 1.0;\n\nchunk PROJ:\n   name: Nest,\n   type: tool,\n   command: nest-db,\n   version: v0.3,\n   author: Tester\n\nchunk SOURCES:\n   scan: false\n\nchunk DEPS:\n   larvaobj: lib\n\n", queen);
        Assert.Equal("Nest is a tool: tools are published compiled (remove `publish: source`)",
            NotPacked(Project("Nest", "chunk PROJ:\n   name: Nest,\n   type: tool,\n   version: v0.3,\n   author: Tester\nchunk BUILD:\n   stdlib: none\nchunk HIVE:\n   publish: source\n")));
    }

    [Fact]
    public void A_signed_pack_is_signed_by_the_key_it_is_given()
    {
        Write("Geo/bin/Geo.lvo", "object");
        var (privatePem, publicKey, fingerprint) = HiveKeys.Generate();
        var project = Project("Geo", "chunk PROJ:\n   name: Geo,\n   type: library,\n   version: v1.0,\n   author: Tester\nchunk BUILD:\n   stdlib: none\n");
        string output = At("packed/Signed.hive");
        var manifest = HivePacker.Pack(project, At("Geo/bin"), output, "default", privatePem);
        Assert.Equal(fingerprint, manifest.Key);
        Assert.Equal("Tester/Geo", HiveArchive.Open(File.ReadAllBytes(output), publicKey, requireSignature: true).Manifest.Package);
    }

    [Fact]
    public void A_package_is_named_by_HIVE_or_by_the_projects_author_and_name()
    {
        Assert.Equal("Acme/Json.Net", HivePacker.NameOf(Project("N1", "chunk PROJ:\n   name: Whatever,\n   author: Someone\nchunk HIVE:\n   package: Acme/Json.Net\n")).Id);
        Assert.Equal("My-Own-Organization/Geo", HivePacker.NameOf(Project("N2", "chunk PROJ:\n   name: Geo,\n   author: My Own Organization\n")).Id);
        Assert.Equal("the package needs a name: set `package: Author/Name` in `chunk HIVE:` (PROJ's author `` and name `Geo` do not make one)",
            Told.Refused(() => HivePacker.NameOf(Project("N3", "chunk PROJ:\n   name: Geo\n"))));
        Assert.Equal("the package needs a name: set `package: Author/Name` in `chunk HIVE:` (PROJ's author `Ana & Luis` and name `My Geo` do not make one)",
            Told.Refused(() => HivePacker.NameOf(Project("N4", "chunk PROJ:\n   name: My Geo,\n   author: Ana & Luis\n"))));
    }

    [Fact]
    public void What_cannot_be_a_package_is_not_packed()
    {
        const string build = "chunk BUILD:\n   stdlib: none\n";
        Write("P/bin/P.lvo", "object");
        Assert.Equal("P is `type: exe`: packages are libraries, tools (`type: tool`) or profiles (`type: profile`)", NotPacked(Project("P", "chunk PROJ:\n   name: P,\n   version: v1.0,\n   author: T\n" + build)));
        Assert.Equal("P is private (`private: true` in HIVE)", NotPacked(Project("P", "chunk PROJ:\n   name: P,\n   type: library,\n   version: v1.0,\n   author: T\n" + build + "chunk HIVE:\n   private: true\n")));
        Assert.Equal("P has no `version` in PROJ: packages are published by version", NotPacked(Project("P", "chunk PROJ:\n   name: P,\n   type: library,\n   author: T\n" + build)));
        Assert.StartsWith("the package needs a name: ", NotPacked(Project("P", "chunk PROJ:\n   name: P,\n   type: library,\n   version: v1.0\n" + build)), StringComparison.Ordinal);

        // Nothing compiled: no folder, or a folder with no object in it.
        var empty = Project("Empty", "chunk PROJ:\n   name: Empty,\n   type: library,\n   version: v1.0,\n   author: T\n" + build);
        Assert.Equal($"nothing compiled to pack: no Larva library in {At("Empty/bin")} and no `assembly:` in DEPS", NotPacked(empty));
        Write("Empty/bin/readme.txt");
        Assert.Equal($"nothing compiled to pack: no Larva library in {At("Empty/bin")} and no `assembly:` in DEPS", NotPacked(empty));

        Assert.Equal("Shop is `type: profile` and has no profile to pack (profiles/<name>/template.tqueen)", NotPacked(Project("Shop", "chunk PROJ:\n   name: Shop,\n   type: profile,\n   version: v1.0,\n   author: T\n")));
        Assert.False(File.Exists(At("packed/never.hive")));
    }

    [Fact]
    public void Files_that_would_meet_or_could_not_be_in_a_package_are_refused()
    {
        const string head = "chunk PROJ:\n   name: P,\n   type: library,\n   version: v1.0,\n   author: T\nchunk BUILD:\n   stdlib: none\n";
        Write("P/bin/P.lvo", "object");
        Write("P/a/z.dll", "one");
        Write("P/b/z.dll", "another");
        Write("P/lib/x.txt", "x");
        Write("P/native/y.txt", "y");
        Write("P/src/s.txt", "s");
        Write("P/data.txt", "d");
        Assert.Equal("two files would be `native/z.dll` in the package", NotPacked(Project("P", head + "chunk DEPS:\n   lib: a/z.dll,\n   lib: b/z.dll\n")));
        // A resource is carried by its path: not where the package keeps its own.
        Assert.Equal("resource `lib/x.txt` would collide with the package's own files: rename it", NotPacked(Project("P", head + "chunk RESOURCES:\n   embed: lib/x.txt\n")));
        Assert.Equal("resource `native/y.txt` would collide with the package's own files: rename it", NotPacked(Project("P", head + "chunk RESOURCES:\n   embed: native/y.txt\n")));
        Assert.Equal("resource `src/s.txt` would collide with the package's own files: rename it", NotPacked(Project("P", head + "chunk RESOURCES:\n   embed: src/s.txt\n")));
        Assert.Equal("resource `package.queen` would collide with the package's own files: rename it", NotPacked(Project("P", head + "chunk RESOURCES:\n   package.queen: data.txt\n")));
        // A named resource goes to `named/<name>`: a name no file can have on every system is refused.
        Assert.Equal("`named/con` cannot be a path in a package (rename it)", NotPacked(Project("P", head + "chunk RESOURCES:\n   con: data.txt\n")));
        Assert.Equal("`named/aux` cannot be a path in a package (rename it)", NotPacked(Project("P", head + "chunk RESOURCES:\n   aux: data.txt\n")));
        // The same file named twice the same way is one file.
        var (manifest, _, _) = Pack(Project("P", head + "chunk DEPS:\n   lib: a/z.dll,\n   lib: a/../a/z.dll\n"));
        Assert.Equal(["lib/P.lvo", "native/z.dll", "package.queen"], manifest.Files.Select(f => f.Path));
    }
}
