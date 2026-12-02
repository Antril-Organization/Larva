using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Larva.Cli.Tests;

/// <summary>
/// What <c>larva languages</c> says of an installed pack it will not use, each in one line after <c>NOT USABLE:</c>: what
/// the pack needs and this larva is not, a manifest that does not list its library or names files it does not have, and
/// a signature that is not its key's. And what a build says of a pack whose library is not a language's.
/// </summary>
public sealed class LanguagePackChecksTests
{
    /// <summary>A world with one local pack (signed by the author), and what <c>larva languages</c> says once its manifest is changed.</summary>
    private sealed class Pack
    {
        public LanguageWorld World { get; }
        public string Folder { get; }
        private readonly string original;

        public Pack(string name)
        {
            World = new LanguageWorld(name);
            Folder = World.LocalPack("Antril");
            original = File.ReadAllText(Path.Combine(Folder, "language.json"));
        }

        public string Entry => (string)LanguageWorld.Manifest(Folder)["entry"]!;

        /// <summary>The manifest as it was signed, changed (its signature left as it was, or taken away with its key).</summary>
        public (int Code, string Output) Said(Action<JsonObject> change, bool signed = false)
        {
            File.WriteAllText(Path.Combine(Folder, "language.json"), original);
            var manifest = LanguageWorld.Manifest(Folder);
            if (!signed)
            {
                foreach (string key in new[] { "signature", "publicKey", "fingerprint" })
                    manifest.Remove(key);
            }
            change(manifest);
            LanguageWorld.WriteManifest(Folder, manifest);
            return World.Larva.Run("languages");
        }

        public void NotUsable(string why, Action<JsonObject> change, bool signed = false)
        {
            var (code, output) = Said(change, signed);
            Assert.True(code == 1, $"larva languages exited {code}:\n{output}");
            Assert.Contains("  status:    NOT USABLE: " + why, output);
            Assert.DoesNotContain("Unhandled exception", output);
            Assert.DoesNotContain("   at ", output);
        }
    }

    private static string LarvaVersion(LarvaProcess larva) => larva.Ok("--version").Trim()["larva ".Length..];

    [Fact]
    public void A_pack_that_needs_another_larva_is_not_used()
    {
        var pack = new Pack("pack-needs");
        string version = LarvaVersion(pack.World.Larva);
        string numbers = version.Split('-', '+')[0];

        pack.NotUsable("its manifest has no `abi`", m => m.Remove("abi"));
        pack.NotUsable("it answers requests of version 99; this larva makes those of version 1", m => m["abi"] = 99);
        pack.NotUsable("it writes Larva libraries of format 9999; this larva reads format ", m => m["hir"] = 9999);
        pack.NotUsable("its manifest has no `entry`", m => m.Remove("entry"));
        pack.NotUsable($"it needs larva 999.0.0 or later (this is {version})", m => m["larva"] = "999.0.0");
        // One number more is a later version.
        pack.NotUsable($"it needs larva {numbers}.1 or later (this is {version})", m => m["larva"] = numbers + ".1");

        // The same version written shorter, or with build metadata (which orders nothing), is this larva's.
        foreach (string needed in new[] { string.Join('.', numbers.Split('.')[..2]), numbers + "+build.5", "v" + numbers, "0.1" })
        {
            var (code, output) = pack.Said(m => m["larva"] = needed);
            if (needed == numbers + "+build.5" && version != numbers)
                continue; // a prerelease larva is older than its release
            Assert.True(code == 0, $"a pack that needs larva {needed} is used by larva {version}:\n{output}");
            Assert.Contains("  status:    ok (files verified)", output);
        }
    }

    [Fact]
    public void A_pack_whose_files_are_not_what_its_manifest_lists_is_not_used()
    {
        var pack = new Pack("pack-files");
        string entry = pack.Entry;
        pack.NotUsable($"its library {entry} is not among its `files`", m => m["files"]!.AsObject().Remove(entry));
        pack.NotUsable("`files` names ../outside.txt, outside the pack", m => m["files"]!["../outside.txt"] = new string('0', 64));
        pack.NotUsable("gone.txt is missing", m => m["files"]!["gone.txt"] = new string('0', 64));
        pack.NotUsable("its manifest lists no `files` (with their SHA-256): it is not loaded", m => m["files"] = new JsonObject());
        pack.NotUsable("its manifest lists no `files` (with their SHA-256): it is not loaded", m => m.Remove("files"));
        Assert.False(File.Exists(Path.Combine(pack.World.Root, "packs", "outside.txt")));
    }

    [Fact]
    public void A_signature_that_is_not_its_keys_is_not_trusted()
    {
        var pack = new Pack("pack-signature");
        var (code, output) = pack.Said(_ => { }, signed: true);
        Assert.True(code == 0, output);
        Assert.Contains("  signature: signed, key ", output);

        pack.NotUsable("its signature has no `publicKey`", m => m.Remove("publicKey"), signed: true);
        pack.NotUsable("its `fingerprint` is not its key's", m => m["fingerprint"] = new string('0', 64), signed: true);
        pack.NotUsable("its signature does not match its manifest (changed since it was signed)", m => m["description"] = "another", signed: true);
        // A key that is not one (its fingerprint the right one for those bytes): nothing verifies with it.
        byte[] notKey = [1, 2, 3, 4, 5, 6, 7, 8];
        pack.NotUsable("its signature does not match its manifest (changed since it was signed)", m =>
        {
            m["publicKey"] = Convert.ToBase64String(notKey);
            m["fingerprint"] = Convert.ToHexStringLower(SHA256.HashData(notKey));
        }, signed: true);
    }

    /// <summary>What no command caught ends larva with one line for the person, never a crash report.</summary>
    [Fact]
    public void A_pack_with_a_key_or_a_signature_that_is_not_base64_never_shows_a_crash_report()
    {
        var pack = new Pack("pack-no-crash-report");
        foreach (string field in new[] { "publicKey", "signature" })
        {
            var (code, output) = pack.Said(m => m[field] = "not base64!", signed: true);
            Assert.True(code == 1, $"larva languages exited {code}:\n{output}");
            Assert.DoesNotContain("Unhandled exception", output);
            Assert.DoesNotContain("   at ", output);
            Assert.DoesNotContain("FormatException", output);
        }
    }

    [Fact]
    public void A_key_that_is_not_base64_makes_the_pack_unusable_not_larva()
    {
        var pack = new Pack("pack-key-text");
        var (code, output) = pack.Said(m => m["publicKey"] = "not base64!", signed: true);
        Assert.True(code == 1, $"larva languages exited {code}:\n{output}");
        Assert.Contains("  status:    NOT USABLE: ", output);
        Assert.DoesNotContain("   at ", output);
    }

    [Fact]
    public void A_signature_that_is_not_base64_makes_the_pack_unusable_not_larva()
    {
        var pack = new Pack("pack-signature-text");
        var (code, output) = pack.Said(m => m["signature"] = "not base64!", signed: true);
        Assert.True(code == 1, $"larva languages exited {code}:\n{output}");
        Assert.Contains("  status:    NOT USABLE: ", output);
        Assert.DoesNotContain("   at ", output);
    }

    [Fact]
    public void A_manifest_whose_registry_signature_is_not_an_object_is_a_pack_skipped()
    {
        var pack = new Pack("pack-registry-kind");
        var (code, output) = pack.Said(m => m["registry"] = 5);
        Assert.Equal(1, code);
        Assert.Contains("warning: a language pack was skipped", output);
        Assert.Contains("language.json: `registry` is not an object", output);
        Assert.Contains("no language pack installed (looked in ", output);
    }

    /// <summary>A pack's library that is not a language's (it answers no requests) is said when a build needs it, in one line.</summary>
    [Fact]
    public void A_pack_whose_library_answers_no_requests_builds_nothing()
    {
        var pack = new Pack("pack-library");
        string entry = Path.Combine(pack.Folder, pack.Entry);
        File.WriteAllText(Path.Combine(pack.World.Root, "Main.ant"), "Main() : i32 => 0;\n");

        // A library of .NET code that is no language pack.
        File.Copy(typeof(Xunit.Assert).Assembly.Location, entry, overwrite: true);
        LanguageWorld.Sign(pack.Folder, pack.World.AuthorKey);
        var (code, output) = pack.World.Larva.Run("build", "--check", "Main.ant");
        Assert.True(code == 1, $"larva build exited {code}:\n{output}");
        Assert.Contains($"the language pack Antril: {entry} has no larva_language_call and larva_language_free", output);
        Assert.DoesNotContain("   at ", output);
    }

    [Fact]
    public void A_pack_whose_library_is_not_a_library_builds_nothing_and_says_so_in_one_line()
    {
        var pack = new Pack("pack-not-library");
        string entry = Path.Combine(pack.Folder, pack.Entry);
        File.WriteAllText(Path.Combine(pack.World.Root, "Main.ant"), "Main() : i32 => 0;\n");
        File.WriteAllText(entry, "this is not a library, managed or native: just some text long enough to be read as a file header by whoever looks at it");
        LanguageWorld.Sign(pack.Folder, pack.World.AuthorKey);
        var (code, output) = pack.World.Larva.Run("build", "--check", "Main.ant");
        Assert.True(code == 1, $"larva build exited {code}:\n{output}");
        Assert.StartsWith("larva: ", output);
        Assert.DoesNotContain("   at ", output);
        Assert.Single(output.Trim().ReplaceLineEndings("\n").Split('\n'));
    }

    /// <summary>A program is compiled from one language: sources of two are refused, naming both.</summary>
    [Fact]
    public void Sources_of_two_languages_are_not_one_program()
    {
        var pack = new Pack("pack-two-languages");
        var world = pack.World;
        string other = world.LocalPack("Other");
        var manifest = LanguageWorld.Manifest(other);
        manifest["id"] = "other";
        manifest["name"] = "Other";
        manifest["extensions"] = new JsonArray(".oth");
        LanguageWorld.WriteManifest(other, manifest);
        LanguageWorld.Sign(other, world.AuthorKey);
        File.WriteAllText(Path.Combine(world.Root, "Main.ant"), "Main() : i32 => 0;\n");
        File.WriteAllText(Path.Combine(world.Root, "Side.oth"), "Side() : i32 => 0;\n");

        const string refused = "larva: the sources are in Antril and Other: a program is compiled from one language (the others' code as libraries, .dll)";
        var (code, output) = world.Larva.Run("build", "--check", "Main.ant", "Side.oth");
        Assert.Equal(1, code);
        Assert.Contains(refused, output);
        (code, output) = world.Larva.Run("lib", "-o", "Both.dll", "Main.ant", "Side.oth");
        Assert.Equal(1, code);
        Assert.Contains(refused, output);
        Assert.False(File.Exists(Path.Combine(world.Root, "Both.dll")));
        // Each alone is a program of its language.
        Assert.Contains("no errors", world.Larva.Ok("build", "--check", "Side.oth"));
    }
}
