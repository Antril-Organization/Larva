using System.IO.Compression;
using System.Text.Json.Nodes;

namespace Larva.Cli.Tests;

/// <summary>
/// <c>larva languages publish</c> and <c>approve</c> given a folder that is not a publication (before anything is sent:
/// no registry is asked), a registry key that is not one, and a registry that already has other languages.
/// </summary>
public sealed class LanguagesPublishErrorsTests
{
    [Fact]
    public void A_folder_that_is_not_a_publication_is_refused_before_anything_is_sent()
    {
        var world = new LanguageWorld("languages-publish-folders");
        world.Larva.Token = "hive_test-token";
        // An https registry nothing is ever sent to: every case is refused before.
        const string provider = "https://localhost:9/languages-api/";
        (int Code, string Output) Publish(string folder) => world.Larva.Run("languages", "publish", folder, "--key", world.AuthorKey, "--provider", provider);

        string missing = Path.Combine(world.Root, "nowhere");
        var (code, output) = Publish(missing);
        Assert.Equal(1, code);
        Assert.Equal($"larva languages: {missing} does not exist", output.Trim());

        // A pack itself, not a folder of platforms.
        string pack = Path.Combine(world.Publication("0.8.0"), LanguageWorld.Platform);
        (code, output) = Publish(pack);
        Assert.Equal(1, code);
        Assert.StartsWith($"larva languages: {pack} is a pack: put each platform's pack in a subfolder named after it (", output);

        string odd = Path.Combine(world.Root, "odd");
        Directory.CreateDirectory(Path.Combine(odd, "amiga"));
        (code, output) = Publish(odd);
        Assert.Equal(1, code);
        Assert.StartsWith($"larva languages: {Path.Combine(odd, "amiga")}: `amiga` is not a platform (", output);

        string empty = Path.Combine(world.Root, "empty");
        Directory.CreateDirectory(empty);
        (code, output) = Publish(empty);
        Assert.Equal(1, code);
        Assert.StartsWith($"larva languages: {empty} has no platform folders (", output);
        Assert.Contains(LanguageWorld.Platform, output);
        // A pack that was not signed is as it was.
        Assert.Null(LanguageWorld.Manifest(pack)["signature"]);
    }

    [Fact]
    public void A_registry_key_that_is_not_one_approves_nothing()
    {
        var world = new LanguageWorld("languages-approve-key");
        string publication = world.Publication("0.8.0");
        LanguageWorld.Sign(Path.Combine(publication, LanguageWorld.Platform), world.AuthorKey);
        string notKey = Path.Combine(world.Root, "not-a-key.pem");
        File.WriteAllText(notKey, "not a key");
        foreach (string key in new[] { notKey, Path.Combine(world.Root, "no-such-key.pem") })
        {
            var (code, output) = world.Larva.Run("languages", "approve", publication, "--registry-key", key, "--into", world.Registry);
            Assert.Equal(1, code);
            Assert.StartsWith($"larva languages: {key} is not a signing key: ", output);
            Assert.Single(output.Trim().ReplaceLineEndings("\n").Split('\n'));
        }
        Assert.False(File.Exists(Path.Combine(world.Registry, "index.json")));
        // A platform there is not.
        var (platformCode, said) = world.Larva.Run("languages", "approve", Path.Combine(publication, LanguageWorld.Platform), "--registry-key", world.RegistryKey, "--into", world.Registry, "--platform", "amiga");
        Assert.Equal(1, platformCode);
        Assert.StartsWith("larva languages: `amiga` is not a platform (", said);
    }

    /// <summary>A registry holds many languages: approving one keeps the others in its index.</summary>
    [Fact]
    public void Approving_a_language_keeps_the_others_the_registry_has()
    {
        var world = new LanguageWorld("languages-two");
        world.Approve("0.8.0");
        string publication = world.Publication("1.0.0");
        string pack = Path.Combine(publication, LanguageWorld.Platform);
        var manifest = LanguageWorld.Manifest(pack);
        manifest["id"] = "zebra";
        manifest["name"] = "Zebra";
        manifest["extensions"] = new JsonArray(".zbr");
        LanguageWorld.WriteManifest(pack, manifest);
        LanguageWorld.Sign(pack, world.AuthorKey);
        world.Larva.Ok("languages", "approve", publication, "--registry-key", world.RegistryKey, "--into", world.Registry);

        var index = JsonNode.Parse(File.ReadAllText(Path.Combine(world.Registry, "index.json")))!;
        Assert.Equal(["antril", "zebra"], index["languages"]!.AsArray().Select(l => (string?)l!["id"]).Order(StringComparer.Ordinal));
        string found = world.Larva.Ok("languages", "search", "--provider", world.Registry);
        Assert.Contains("antril 0.8.0  Antril (.ant)", found);
        Assert.Contains("zebra 1.0.0  Zebra (.zbr)", found);
        Assert.True(found.IndexOf("antril 0.8.0", StringComparison.Ordinal) < found.IndexOf("zebra 1.0.0", StringComparison.Ordinal), "in the order of their ids");
        // By what its sources are called, with or without the dot; and what matches nothing.
        string zebra = world.Larva.Ok("languages", "search", "zbr", "--provider", world.Registry);
        Assert.Contains("zebra 1.0.0  Zebra (.zbr)", zebra);
        Assert.DoesNotContain("antril 0.8.0", zebra);
        Assert.Equal($"no language matches `cobol` in {world.Registry}", world.Larva.Ok("languages", "search", "cobol", "--provider", world.Registry).Trim());
    }

    /// <summary>A request holds one pack per platform: two zips of the same platform are not one request, and nothing is approved.</summary>
    [Fact]
    public void A_request_with_two_zips_of_one_platform_is_not_approved()
    {
        var world = new LanguageWorld("languages-two-zips-refused");
        string request = TwoZips(world);
        var (code, output) = world.Larva.Run("languages", "approve", request, "--registry-key", world.RegistryKey, "--into", world.Registry);
        Assert.Equal(1, code);
        Assert.StartsWith("larva languages: ", output);
        Assert.Single(output.Trim().ReplaceLineEndings("\n").Split('\n'));
        Assert.False(File.Exists(Path.Combine(world.Registry, "index.json")));
    }

    private static string TwoZips(LanguageWorld world)
    {
        string publication = world.Publication("0.8.0");
        string pack = Path.Combine(publication, LanguageWorld.Platform);
        LanguageWorld.Sign(pack, world.AuthorKey);
        string request = Path.Combine(world.Root, "request");
        Directory.CreateDirectory(request);
        ZipFile.CreateFromDirectory(pack, Path.Combine(request, $"{LanguageWorld.Platform}.zip"));
        ZipFile.CreateFromDirectory(pack, Path.Combine(request, $"antril-0.8.0-{LanguageWorld.Platform}.zip"));
        return request;
    }

    [Fact]
    public void A_request_with_two_zips_of_one_platform_is_refused_as_such()
    {
        var world = new LanguageWorld("languages-two-zips");
        string request = TwoZips(world);
        var (code, output) = world.Larva.Run("languages", "approve", request, "--registry-key", world.RegistryKey, "--into", world.Registry);
        Assert.Equal(1, code);
        Assert.Equal("larva languages: the request has two packs for one platform", output.Trim());
        Assert.False(File.Exists(Path.Combine(world.Registry, "index.json")));
    }
}
