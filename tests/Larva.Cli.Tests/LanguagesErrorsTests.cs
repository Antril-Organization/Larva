using System.IO.Compression;

namespace Larva.Cli.Tests;

/// <summary>
/// <c>larva languages</c> given what it cannot use: a command it does not have, a key or a pack that is not one, and
/// the requests an administrator cannot approve or an author cannot publish (each said in one line, nothing published).
/// </summary>
public sealed class LanguagesErrorsTests
{
    private static string OtherPlatform => LanguageWorld.Platform == "linux-x64" ? "win-x64" : "linux-x64";

    private static (int Code, string Output) Approve(LanguageWorld world, string source, params string[] more) =>
        world.Larva.Run(["languages", "approve", source, "--registry-key", world.RegistryKey, "--into", world.Registry, .. more]);

    [Fact]
    public void A_command_languages_does_not_have_or_without_what_it_needs_shows_the_usage()
    {
        var world = new LanguageWorld("languages-usage");
        foreach (string[] arguments in new string[][] { ["frobnicate"], ["key"], ["key", "a.pem", "b.pem"], ["pack", "a", "b"], ["search", "a", "b"], ["install"], ["update", "a", "b"],
                     ["remove"], ["publish"], ["status"], ["approve", "request"], ["approve", "request", "--registry-key", world.RegistryKey] })
        {
            var (code, output) = world.Larva.Run(["languages", .. arguments]);
            Assert.True(code == 2, $"larva languages {string.Join(" ", arguments)} exited {code}: {output}");
            Assert.StartsWith("usage:", output);
            Assert.Contains("larva languages", output);
        }
    }

    [Fact]
    public void Without_a_language_installed_the_list_says_where_it_looked()
    {
        var world = new LanguageWorld("languages-none");
        var (code, output) = world.Larva.Run("languages");
        Assert.Equal(1, code);
        Assert.Contains("no language pack installed (looked in ", output);
        Assert.Contains(world.User, output);
    }

    [Fact]
    public void A_key_is_not_written_over_and_a_file_that_is_not_a_key_does_not_sign()
    {
        var world = new LanguageWorld("languages-keys");
        string written = File.ReadAllText(world.AuthorKey);
        var (code, output) = world.Larva.Run("languages", "key", world.AuthorKey);
        Assert.Equal(1, code);
        Assert.Contains($"larva languages: {world.AuthorKey} exists (a key is not written over)", output);
        Assert.Equal(written, File.ReadAllText(world.AuthorKey));

        string pack = Path.Combine(world.Publication("0.8.0"), LanguageWorld.Platform);
        string notKey = Path.Combine(world.Root, "not-a-key.pem");
        File.WriteAllText(notKey, "not a key");
        (code, output) = world.Larva.Run("languages", "pack", pack, "--key", notKey);
        Assert.Equal(1, code);
        Assert.Contains($"larva languages: {notKey} is not a signing key: ", output);
        Assert.Null(LanguageWorld.Manifest(pack)["signature"]);

        // A folder that is not a pack.
        (code, output) = world.Larva.Run("languages", "pack", Path.Combine(world.Root, "nowhere"));
        Assert.Equal(1, code);
        Assert.StartsWith("larva languages: ", output);
    }

    [Fact]
    public void A_folder_registry_has_no_requests_to_ask_about()
    {
        var world = new LanguageWorld("languages-status");
        Directory.CreateDirectory(world.Registry);
        var (code, output) = world.Larva.Run("languages", "status", "42", "--provider", world.Registry);
        Assert.Equal(1, code);
        Assert.Contains("larva languages: ", output);
        Assert.Contains(" is a folder: it has no requests", output);
    }

    [Fact]
    public void A_request_that_is_not_one_is_not_approved()
    {
        var world = new LanguageWorld("languages-requests");
        string nowhere = Path.Combine(world.Root, "nowhere");
        var (code, output) = Approve(world, nowhere);
        Assert.Equal(1, code);
        Assert.Contains($"larva languages: {nowhere} does not exist", output);

        // A pack by itself is of this machine's platform, or of the one named: a name that is one.
        string publication = world.Publication("0.8.0");
        string pack = Path.Combine(publication, LanguageWorld.Platform);
        LanguageWorld.Sign(pack, world.AuthorKey);
        (code, output) = Approve(world, pack, "--platform", "moon-x64");
        Assert.Equal(1, code);
        Assert.Contains("larva languages: `moon-x64` is not a platform (", output);

        // A request's zips are named after their platforms.
        string zips = Path.Combine(world.Root, "zips");
        Directory.CreateDirectory(zips);
        ZipFile.CreateFromDirectory(pack, Path.Combine(zips, "antril.zip"));
        (code, output) = Approve(world, zips);
        Assert.Equal(1, code);
        Assert.Contains("antril.zip: not named after a platform (", output);
        Assert.False(Directory.Exists(world.Registry) && Directory.EnumerateFileSystemEntries(world.Registry).Any(), "nothing was published");
    }

    [Fact]
    public void A_pack_by_itself_and_a_request_of_zips_are_approved_and_never_twice()
    {
        var world = new LanguageWorld("languages-approve");
        string pack = Path.Combine(world.Publication("0.8.0"), LanguageWorld.Platform);
        LanguageWorld.Sign(pack, world.AuthorKey);
        var (code, output) = Approve(world, pack, "--platform", OtherPlatform);
        Assert.True(code == 0, output);
        Assert.True(File.Exists(Path.Combine(world.Registry, "antril", "0.8.0", $"antril-0.8.0-{OtherPlatform}.zip")), "published for the platform named");

        // The version is there: not again.
        (code, output) = Approve(world, pack);
        Assert.Equal(1, code);
        Assert.Contains("larva languages: antril 0.8.0 is already published", output);

        // A request whose packs are zips named after their platforms.
        string next = Path.Combine(world.Publication("0.8.1"), LanguageWorld.Platform);
        LanguageWorld.Sign(next, world.AuthorKey);
        string zips = Path.Combine(world.Root, "zips");
        Directory.CreateDirectory(zips);
        ZipFile.CreateFromDirectory(next, Path.Combine(zips, $"antril-0.8.1-{LanguageWorld.Platform}.zip"));
        (code, output) = Approve(world, zips);
        Assert.True(code == 0, output);
        Assert.True(File.Exists(world.Zip("0.8.1")));
        Assert.Contains("0.8.1", world.Larva.Ok("languages", "search", "antril", "--provider", world.Registry));
    }

    [Fact]
    public void A_pack_that_is_not_signed_or_not_well_named_is_not_approved()
    {
        var world = new LanguageWorld("languages-packs");
        // Not signed.
        string unsigned = world.Publication("0.8.0");
        var (code, output) = Approve(world, unsigned);
        Assert.Equal(1, code);
        Assert.Contains($"larva languages: {LanguageWorld.Platform}: the pack is not signed (--key author.pem signs it)", output);

        // A version that is not exact, an id that is not an id.
        string loose = world.Publication("0.8");
        LanguageWorld.Sign(Path.Combine(loose, LanguageWorld.Platform), world.AuthorKey);
        (code, output) = Approve(world, loose);
        Assert.Equal(1, code);
        Assert.Contains($"larva languages: {LanguageWorld.Platform}: `version` must be exact (1.2.0)", output);

        string named = world.Publication("0.8.0");
        string pack = Path.Combine(named, LanguageWorld.Platform);
        var manifest = LanguageWorld.Manifest(pack);
        manifest["id"] = "Not_An_Id";
        LanguageWorld.WriteManifest(pack, manifest);
        LanguageWorld.Sign(pack, world.AuthorKey);
        (code, output) = Approve(world, named);
        Assert.Equal(1, code);
        Assert.Contains($"larva languages: {LanguageWorld.Platform}: `id` must be lowercase letters, digits and -", output);

        // Changed after it was signed.
        string changed = world.Publication("0.8.0");
        LanguageWorld.Sign(Path.Combine(changed, LanguageWorld.Platform), world.AuthorKey);
        File.AppendAllText(Path.Combine(changed, LanguageWorld.Platform, "ant-file.ico"), "x");
        (code, output) = Approve(world, changed);
        Assert.Equal(1, code);
        Assert.Contains($"larva languages: {LanguageWorld.Platform}: the pack cannot be used: ", output);
        Assert.False(Directory.Exists(Path.Combine(world.Registry, "antril")), "nothing was published");
    }

    [Fact]
    public void The_packs_of_a_request_are_one_version_by_one_author()
    {
        var world = new LanguageWorld("languages-platforms");
        // Two platforms at two versions.
        string versions = world.Publication("0.8.0", LanguageWorld.Platform, OtherPlatform);
        var other = LanguageWorld.Manifest(Path.Combine(versions, OtherPlatform));
        other["version"] = "0.9.0";
        LanguageWorld.WriteManifest(Path.Combine(versions, OtherPlatform), other);
        foreach (string platform in new[] { LanguageWorld.Platform, OtherPlatform })
            LanguageWorld.Sign(Path.Combine(versions, platform), world.AuthorKey);
        var (code, output) = Approve(world, versions);
        Assert.Equal(1, code);
        Assert.Contains("is antril 0.9.0", output);
        Assert.Contains("is antril 0.8.0", output);

        // Two platforms signed by two authors.
        string authors = world.Publication("0.8.0", LanguageWorld.Platform, OtherPlatform);
        LanguageWorld.Sign(Path.Combine(authors, LanguageWorld.Platform), world.AuthorKey);
        LanguageWorld.Sign(Path.Combine(authors, OtherPlatform), world.NewKey("second-author.pem", out _));
        (code, output) = Approve(world, authors);
        Assert.Equal(1, code);
        Assert.Contains("are signed by different author keys", output);
        Assert.False(Directory.Exists(Path.Combine(world.Registry, "antril")), "nothing was published");
    }

    [Fact]
    public void A_folder_registry_takes_no_requests_from_authors()
    {
        var world = new LanguageWorld("languages-publish");
        Directory.CreateDirectory(world.Registry);
        string publication = world.Publication("0.8.0");
        var (code, output) = world.Larva.Run("languages", "publish", publication, "--key", world.AuthorKey, "--provider", world.Registry);
        Assert.Equal(1, code);
        Assert.Contains($"larva languages: {world.Registry} is a folder: requests are sent to an https registry (an administrator adds to a folder registry with `larva languages approve`)", output);
        Assert.Empty(Directory.EnumerateFileSystemEntries(world.Registry));
        // Nothing of the publication was signed for a request that was not sent.
        Assert.Null(LanguageWorld.Manifest(Path.Combine(publication, LanguageWorld.Platform))["signature"]);
    }
}
