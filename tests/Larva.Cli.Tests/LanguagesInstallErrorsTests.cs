using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Larva.Cli.Tests;

/// <summary>
/// <c>larva languages install | update | remove</c> given a registry that does not hold what its index says, a version
/// this larva cannot use, or a name that is not one: each refused in one line, with nothing installed. And registries
/// reached over http on this machine: what they answer, and what larva says when they answer badly.
/// </summary>
public sealed class LanguagesInstallErrorsTests
{
    private static string OtherPlatform => LanguageWorld.Platform == "linux-x64" ? "win-x64" : "linux-x64";

    /// <summary>A world whose folder registry has antril 0.8.0, and its language index as approved (to change and put back).</summary>
    private sealed class Registry
    {
        public LanguageWorld World { get; }
        private readonly string indexPath, index;
        private readonly byte[] zip;

        public Registry(string name)
        {
            World = new LanguageWorld(name);
            World.Approve("0.8.0");
            indexPath = Path.Combine(World.Registry, "antril", "index.json");
            index = File.ReadAllText(indexPath);
            zip = File.ReadAllBytes(World.Zip("0.8.0"));
        }

        public void Restore()
        {
            File.WriteAllText(indexPath, index);
            File.WriteAllBytes(World.Zip("0.8.0"), zip);
        }

        /// <summary>What installing says with the language's index changed (and that nothing was installed).</summary>
        public string Refused(string reference, Action<JsonObject> change)
        {
            Restore();
            var changed = JsonNode.Parse(index)!.AsObject();
            change(changed);
            File.WriteAllText(indexPath, changed.ToJsonString());
            return Refused(reference);
        }

        public string Refused(string reference)
        {
            var (code, output) = World.Larva.Run("languages", "install", reference, "--provider", World.Registry);
            Assert.True(code == 1, $"larva languages install {reference} exited {code}:\n{output}");
            Assert.StartsWith("larva languages: ", output);
            Assert.DoesNotContain("   at ", output);
            Assert.False(Directory.Exists(Path.Combine(World.User, "antril")), "nothing is installed");
            return output;
        }

        public static JsonObject Version(JsonObject index) => index["versions"]!.AsArray().Single()!.AsObject();
    }

    [Fact]
    public void A_name_that_is_not_a_language_or_a_version_is_refused_before_the_registry_is_asked()
    {
        var world = new LanguageWorld("languages-names");
        string nowhere = Path.Combine(world.Root, "no-registry");
        var (code, output) = world.Larva.Run("languages", "install", "Antril_Lang", "--provider", nowhere);
        Assert.Equal(1, code);
        Assert.Equal("larva languages: `Antril_Lang` is not a language id (lowercase letters, digits and -)", output.Trim());
        (code, output) = world.Larva.Run("languages", "install", "antril@^1.0", "--provider", nowhere);
        Assert.Equal(1, code);
        Assert.Equal("larva languages: `^1.0` is not an exact version (1.2.0)", output.Trim());
        (code, output) = world.Larva.Run("languages", "remove", "../antril");
        Assert.Equal(1, code);
        Assert.Equal("larva languages: `../antril` is not a language id (lowercase letters, digits and -)", output.Trim());
        (code, output) = world.Larva.Run("languages", "update", "antril", "--provider", nowhere);
        Assert.Equal(1, code);
        Assert.Equal($"larva languages: antril is not installed in {world.User} (`larva languages install antril`)", output.Trim());
        // Nothing installed from a registry: nothing to update, and no registry is asked.
        Assert.Equal($"no language is installed from a registry ({world.User})", world.Larva.Ok("languages", "update", "--provider", nowhere).Trim());
        Directory.CreateDirectory(Path.Combine(world.User, "not-a-pack"));
        Assert.Equal($"no language is installed from a registry ({world.User})", world.Larva.Ok("languages", "update", "--provider", nowhere).Trim());
    }

    [Fact]
    public void A_version_this_larva_cannot_use_is_not_installed()
    {
        var registry = new Registry("languages-unusable");
        string platform = LanguageWorld.Platform;
        string version = registry.World.Larva.Ok("--version").Trim()["larva ".Length..];

        // Asked for by its version: why that one cannot be used.
        Assert.Contains("larva languages: antril 0.8.0: it answers requests of version 99; this larva makes those of version 1",
            registry.Refused("antril@0.8.0", index => Registry.Version(index)["abi"] = 99));
        Assert.Contains($"larva languages: antril 0.8.0: it needs larva 999.0.0 or later (this is {version})",
            registry.Refused("antril@0.8.0", index => Registry.Version(index)["larva"] = "999.0.0"));
        // The newest one: no version works here, and why the newest does not.
        Assert.Contains($"larva languages: no version of antril works here: 0.8.0 it needs larva 999.0.0 or later (this is {version})",
            registry.Refused("antril", index => Registry.Version(index)["larva"] = "999.0.0"));
        Assert.Contains("larva languages: no version of antril works here: 0.8.0 it answers requests of version 2; this larva makes those of version 1",
            registry.Refused("antril", index => Registry.Version(index)["abi"] = 2));

        // A version with no pack for this platform.
        void Elsewhere(JsonObject index) => Registry.Version(index)["packs"]![0]!["platform"] = OtherPlatform;
        Assert.Contains($"larva languages: no version of antril works here: 0.8.0 has no pack for {platform}", registry.Refused("antril", Elsewhere));
        Assert.Contains($"larva languages: antril 0.8.0 has no pack for {platform} (it has {OtherPlatform})", registry.Refused("antril@0.8.0", Elsewhere));

        // A language with no version, and a version it does not have.
        Assert.Contains("larva languages: antril has no published version", registry.Refused("antril", index => index["versions"] = new JsonArray()));
        Assert.Contains("has no antril 0.8.0 (it has none)", registry.Refused("antril@0.8.0", index => index["versions"] = new JsonArray()));
        Assert.Contains("has no antril 0.7.5 (it has 0.8.0)", registry.Refused("antril@0.7.5", _ => { }));
        // A language the registry does not have.
        Assert.Contains("has no language `cobol` (`larva languages search`)", registry.Refused("cobol"));
    }

    [Fact]
    public void A_registry_whose_index_is_not_what_it_holds_installs_nothing()
    {
        var registry = new Registry("languages-index");
        var world = registry.World;
        string platform = LanguageWorld.Platform, file = $"antril-0.8.0-{platform}.zip";

        Assert.Contains("larva languages: the registry lists `latest`, not an exact version", registry.Refused("antril", index => Registry.Version(index)["version"] = "latest"));
        long length = new FileInfo(world.Zip("0.8.0")).Length;
        Assert.Contains($"larva languages: {file} is {length} bytes; the registry's index says {length + 1}",
            registry.Refused("antril", index => Registry.Version(index)["packs"]![0]!["size"] = length + 1));
        Assert.Contains("the index says none)", registry.Refused("antril", index => Registry.Version(index)["packs"]![0]!.AsObject().Remove("sha256")));
        // The author key the registry lists for the language is not the one that signed the pack.
        Assert.Contains($", but the registry lists {new string('0', 16)} for antril", registry.Refused("antril", index => index["fingerprint"] = new string('0', 64)));

        // The index is not JSON, or not an object.
        registry.Restore();
        File.WriteAllText(Path.Combine(world.Registry, "antril", "index.json"), "{ not json");
        string output = registry.Refused("antril");
        Assert.Contains($"larva languages: {world.Registry} antril/index.json is not valid JSON: ", output);
        File.WriteAllText(Path.Combine(world.Registry, "antril", "index.json"), "[1, 2]");
        Assert.Contains($"larva languages: {world.Registry} antril/index.json is not a JSON object", registry.Refused("antril"));

        // The zip it lists is not there.
        registry.Restore();
        File.Delete(world.Zip("0.8.0"));
        Assert.Contains($"lists antril 0.8.0 for {platform} but does not have {file}", registry.Refused("antril"));
        registry.Restore();
        Assert.Contains("installed Antril 0.8.0", world.Larva.Ok("languages", "install", "antril", "--provider", world.Registry));
    }

    [Fact]
    public void A_zip_that_is_not_the_pack_its_name_says_is_refused()
    {
        var registry = new Registry("languages-zips");
        var world = registry.World;
        string file = $"antril-0.8.0-{LanguageWorld.Platform}.zip";

        // Another version's pack under this version's name (the index lists its bytes).
        world.Approve("0.9.0");
        world.ReplaceZip("0.8.0", File.ReadAllBytes(world.Zip("0.9.0")));
        Assert.Contains($"larva languages: {file} holds antril 0.9.0, not antril 0.8.0", registry.Refused("antril@0.8.0"));

        // A pack its author did not sign.
        world.Approve("0.9.1");
        world.ChangeZip("0.9.1", folder =>
        {
            var manifest = LanguageWorld.Manifest(folder);
            foreach (string key in new[] { "signature", "publicKey", "fingerprint" })
                manifest.Remove(key);
            LanguageWorld.WriteManifest(folder, manifest);
        });
        Assert.Contains("larva languages: antril 0.9.1 is not signed by its author", registry.Refused("antril@0.9.1"));

        // A registry signature with a part missing, or that is not base64.
        world.Approve("0.9.2");
        world.ChangeZip("0.9.2", folder =>
        {
            var manifest = LanguageWorld.Manifest(folder);
            manifest["registry"]!.AsObject().Remove("signature");
            LanguageWorld.WriteManifest(folder, manifest);
        });
        Assert.Contains("larva languages: antril 0.9.2 is refused: its `registry` signature is incomplete (`fingerprint` and `signature`)", registry.Refused("antril@0.9.2"));
        world.Approve("0.9.3");
        world.ChangeZip("0.9.3", folder =>
        {
            var manifest = LanguageWorld.Manifest(folder);
            manifest["registry"]!["signature"] = "not base64!";
            LanguageWorld.WriteManifest(folder, manifest);
        });
        Assert.Contains("larva languages: antril 0.9.3 is refused: its registry signature is not base64", registry.Refused("antril@0.9.3"));
        world.Approve("0.9.4");
        world.ChangeZip("0.9.4", folder =>
        {
            var manifest = LanguageWorld.Manifest(folder);
            manifest["registry"]!["signature"] = Convert.ToBase64String(new byte[70]);
            LanguageWorld.WriteManifest(folder, manifest);
        });
        Assert.Contains("larva languages: antril 0.9.4 is refused: its registry signature does not match its manifest (changed since the registry signed it)", registry.Refused("antril@0.9.4"));

        // A file whose name is not a plain relative path.
        world.Approve("0.9.5");
        var buffer = new MemoryStream();
        using (var original = ZipFile.OpenRead(world.Zip("0.9.5")))
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in original.Entries)
            {
                using var output = zip.CreateEntry(entry.FullName).Open();
                using var input = entry.Open();
                input.CopyTo(output);
            }
            using var evil = new StreamWriter(zip.CreateEntry("notes.txt:hidden").Open());
            evil.Write("a stream of another file");
        }
        world.ReplaceZip("0.9.5", buffer.ToArray());
        Assert.Contains("larva languages: the pack holds an unsafe path, `notes.txt:hidden`: refused", registry.Refused("antril@0.9.5"));
        Assert.Empty(Directory.Exists(Path.Combine(world.User, ".staging")) ? Directory.GetFileSystemEntries(Path.Combine(world.User, ".staging")) : []);
    }

    /// <summary>A zip may hold folders: an empty one is made, and what was left of an install that was stopped is cleared.</summary>
    [Fact]
    public void A_pack_with_a_folder_installs_and_leftovers_of_a_stopped_install_are_cleared()
    {
        var world = new LanguageWorld("languages-folders");
        world.Approve("0.8.0");
        var buffer = new MemoryStream();
        using (var original = ZipFile.OpenRead(world.Zip("0.8.0")))
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.CreateEntry("docs/");
            foreach (var entry in original.Entries)
            {
                using var output = zip.CreateEntry(entry.FullName).Open();
                using var input = entry.Open();
                input.CopyTo(output);
            }
        }
        world.ReplaceZip("0.8.0", buffer.ToArray());
        string leftover = Path.Combine(world.User, ".staging", "stopped");
        Directory.CreateDirectory(leftover);
        File.WriteAllText(Path.Combine(leftover, "half.dll"), "half a pack");

        // The registry named as an editor's file: address.
        string address = "file:///" + world.Registry.Replace('\\', '/');
        Assert.Contains("installed Antril 0.8.0", world.Larva.Ok("languages", "install", "antril", "--provider", address));
        Assert.True(Directory.Exists(Path.Combine(world.User, "antril", "docs")));
        Assert.False(Directory.Exists(leftover));
        Assert.Contains("ok (files verified)", world.Larva.Ok("languages"));
    }

    /// <summary>
    /// The author key pinned for a language outlives the language (a reinstall must be by the same author) unless it is
    /// forgotten with it; a trust file that cannot be read pins nothing, and what was installed is then not used.
    /// </summary>
    [Fact]
    public void Remove_forgets_the_author_key_only_when_asked()
    {
        var world = new LanguageWorld("languages-forget");
        world.Approve("0.8.0");
        string other = Path.Combine(world.Root, "registry-2");
        world.Approve("0.9.0", authorKey: world.NewKey("second-author.pem", out _), registry: other);

        world.Larva.Ok("languages", "install", "antril", "--provider", world.Registry);
        string removed = world.Larva.Ok("languages", "remove", "antril");
        Assert.Contains($"removed antril ({Path.Combine(world.User, "antril")})", removed);
        Assert.DoesNotContain("forgot", removed);
        Assert.Contains("not by the key antril was first installed with", world.Larva.Fails("languages", "install", "antril", "--provider", other));

        world.Larva.Ok("languages", "install", "antril", "--provider", world.Registry);
        removed = world.Larva.Ok("languages", "remove", "antril", "--forget-key");
        Assert.Contains("forgot the author key pinned for antril", removed);
        Assert.Null(JsonNode.Parse(File.ReadAllText(Path.Combine(world.User, "trust.json")))!["authors"]!["antril"]);
        string installed = world.Larva.Ok("languages", "install", "antril", "--provider", other);
        Assert.Contains("installed Antril 0.9.0", installed);
        Assert.Contains("(pinned)", installed);

        // The trust file unreadable: no key is pinned, and the installed language is not used.
        string trust = Path.Combine(world.User, "trust.json");
        File.WriteAllText(trust, "{ not json");
        var (code, output) = world.Larva.Run("languages");
        Assert.Equal(1, code);
        Assert.Contains($"NOT USABLE: no author key is pinned for `antril` ({trust}): install it with `larva languages install antril`", output);
        // Removed with --forget-key when no key is pinned: nothing to forget, and it does not say it did.
        File.WriteAllText(trust, "{}");
        removed = world.Larva.Ok("languages", "remove", "antril", "--forget-key");
        Assert.DoesNotContain("forgot", removed);
    }

    /// <summary>What is in the user's language folder came from a registry: without its signatures it is not used, whoever put it there.</summary>
    [Fact]
    public void An_installed_pack_that_lost_its_signatures_is_not_used()
    {
        var world = new LanguageWorld("languages-stripped");
        world.Approve("0.8.0");
        world.Larva.Ok("languages", "install", "antril", "--provider", world.Registry);
        string installed = Path.Combine(world.User, "antril");
        var signed = LanguageWorld.Manifest(installed);

        var manifest = (JsonObject)signed.DeepClone();
        manifest.Remove("registry");
        LanguageWorld.WriteManifest(installed, manifest);
        Assert.Contains("NOT USABLE: no registry signed it (its manifest has no `registry`)", world.Larva.Fails("languages"));

        manifest = (JsonObject)signed.DeepClone();
        foreach (string key in new[] { "signature", "publicKey", "fingerprint" })
            manifest.Remove(key);
        LanguageWorld.WriteManifest(installed, manifest);
        string output = world.Larva.Fails("languages");
        Assert.Contains("  signature: unsigned", output);
        Assert.Contains("NOT USABLE: it was installed from a registry, but its author did not sign it", output);

        LanguageWorld.WriteManifest(installed, signed);
        Assert.Contains("ok (files verified)", world.Larva.Ok("languages"));
    }

    /// <summary>A working copy's pack of the same language comes before the one installed from a registry: installing says which larva uses.</summary>
    [Fact]
    public void Install_notes_a_pack_that_comes_first()
    {
        var world = new LanguageWorld("languages-first");
        string local = world.LocalPack("Antril");
        world.Approve("0.8.0");
        string output = world.Larva.Ok("languages", "install", "antril", "--provider", world.Registry);
        Assert.Contains("installed Antril 0.8.0", output);
        Assert.Contains($"  note: Antril in {local} comes first; larva uses that one", output);
        Assert.Contains("is not installed", world.Larva.Fails("languages", "remove", "cobol"));
    }

    // ── Registries over http ───────────────────────

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>A registry on this machine: each request answered by <paramref name="answer"/> (status, content type, body; a body sent in chunks when asked).</summary>
    private static HttpListener Serve(out string root, Func<string, (int Status, string Type, byte[] Body, bool Chunked)> answer)
    {
        var server = new HttpListener();
        root = $"http://127.0.0.1:{FreePort()}/languages-api/";
        server.Prefixes.Add(root);
        server.Start();
        _ = Task.Run(() =>
        {
            while (server.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = server.GetContext();
                }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }
                try
                {
                    var (status, type, body, chunked) = answer(context.Request.Url!.AbsolutePath["/languages-api/".Length..]);
                    context.Response.StatusCode = status;
                    context.Response.ContentType = type;
                    if (chunked)
                        context.Response.SendChunked = true;
                    else
                        context.Response.ContentLength64 = body.Length;
                    context.Response.OutputStream.Write(body);
                    context.Response.Close();
                }
                catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException)
                {
                    // larva stopped reading (an answer larger than it accepts).
                }
            }
        });
        return server;
    }

    private static (int, string, byte[], bool) Text(int status, string text) => (status, "text/plain", Encoding.UTF8.GetBytes(text), false);

    /// <summary>A folder registry's files served over http: search, install and update work as they do from the folder.</summary>
    [Fact]
    public void A_registry_over_http_on_this_machine_is_searched_and_installed_from()
    {
        var world = new LanguageWorld("languages-http");
        world.Approve("0.8.0");
        var asked = new List<string>();
        using var server = Serve(out string root, path =>
        {
            lock (asked)
                asked.Add(path);
            string file = Path.Combine(world.Registry, path.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(file) ? (200, path.EndsWith(".json") ? "application/json" : "application/zip", File.ReadAllBytes(file), false) : Text(404, "not found");
        });

        Assert.Contains("antril 0.8.0  Antril (.ant)", world.Larva.Ok("languages", "search", "--provider", root));
        string installed = world.Larva.Ok("languages", "install", "antril", "--provider", root.TrimEnd('/'));
        Assert.Contains($"installed Antril 0.8.0 for {LanguageWorld.Platform} in {Path.Combine(world.User, "antril")}", installed);
        Assert.Contains($"antril/0.8.0/antril-0.8.0-{LanguageWorld.Platform}.zip", asked);
        Assert.Contains("ok (files verified)", world.Larva.Ok("languages"));
        Assert.Contains("antril 0.8.0 is up to date", world.Larva.Ok("languages", "update", "--provider", root));
        // What the registry does not have is said as from a folder.
        var (code, output) = world.Larva.Run("languages", "install", "cobol", "--provider", root);
        Assert.Equal(1, code);
        Assert.Equal($"larva languages: {root} has no language `cobol` (`larva languages search`)", output.Trim());
        server.Stop();
    }

    [Fact]
    public void What_a_registry_answers_badly_is_said_with_its_reason()
    {
        var world = new LanguageWorld("languages-http-errors");
        string page = "<html><body>" + new string('x', 200) + "</body></html>";
        using var server = Serve(out string root, path => path switch
        {
            "index.json" => Text(503, "the registry is being moved  \n"),
            "long/index.json" => Text(500, new string('r', 600)),
            "page/index.json" => (502, "text/html", Encoding.UTF8.GetBytes(page), false),
            "huge/index.json" => Text(500, new string('h', 100_000)),
            "requests/broken" => Text(500, "the database is away"),
            "requests/large" => (200, "application/json", new byte[2 * 1024 * 1024], false),
            "requests/endless" => (200, "application/json", Encoding.UTF8.GetBytes("{\"status\":\"" + new string('p', 2 * 1024 * 1024) + "\"}"), true),
            "requests/text" => Text(200, "pending"),
            _ => Text(404, "nothing here"),
        });

        (int Code, string Output) Run(params string[] arguments) => world.Larva.Run(["languages", .. arguments, "--provider", root]);

        var (code, output) = Run("search");
        Assert.Equal(1, code);
        Assert.Equal($"larva languages: {root}index.json: 503 the registry is being moved", output.Trim());
        // A long reason is cut; a page is not a reason (the status says it); one larger than larva reads is not read.
        (code, output) = Run("install", "long");
        Assert.Equal(1, code);
        Assert.Equal($"larva languages: {root}long/index.json: 500 {new string('r', 500)}…", output.Trim());
        (code, output) = Run("install", "page");
        Assert.Equal(1, code);
        Assert.Equal($"larva languages: {root}page/index.json: 502 Bad Gateway", output.Trim());
        (code, output) = Run("install", "huge");
        Assert.Equal(1, code);
        Assert.Equal($"larva languages: {root}huge/index.json: 500 Internal Server Error", output.Trim());

        // A publication request's status.
        (code, output) = Run("status", "broken");
        Assert.Equal(1, code);
        Assert.Equal($"larva languages: {root}requests/broken: 500 the database is away", output.Trim());
        foreach (string request in new[] { "large", "endless" })
        {
            (code, output) = Run("status", request);
            Assert.Equal(1, code);
            Assert.Equal("larva languages: the registry sent more than larva accepts", output.Trim());
        }
        (code, output) = Run("status", "text");
        Assert.Equal(1, code);
        Assert.StartsWith("larva languages: the registry's answer is not valid JSON: ", output);
        server.Stop();
    }

    [Fact]
    public void A_registry_that_is_not_reached_safely_or_not_at_all_is_said_in_one_line()
    {
        var world = new LanguageWorld("languages-unreachable");
        // Plain http to another machine is never tried.
        var (code, output) = world.Larva.Run("languages", "search", "--provider", "http://registry.example.org/languages");
        Assert.Equal(1, code);
        Assert.Equal("larva languages: `http://registry.example.org/languages/`: registries are reached over https (plain http only on this machine)", output.Trim());
        // Nothing listens there (a name without a scheme is an https address).
        (code, output) = world.Larva.Run("languages", "install", "antril", "--provider", $"localhost:{FreePort()}/languages");
        Assert.Equal(1, code);
        Assert.StartsWith("larva languages: cannot reach localhost: ", output);
        Assert.Single(output.Trim().ReplaceLineEndings("\n").Split('\n'));
        (code, output) = world.Larva.Run("languages", "status", "req-1", "--provider", $"http://127.0.0.1:{FreePort()}/");
        Assert.Equal(1, code);
        Assert.StartsWith("larva languages: cannot reach 127.0.0.1: ", output);
    }
}
