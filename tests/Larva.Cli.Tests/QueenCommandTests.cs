using System.Text.Json.Nodes;

namespace Larva.Cli.Tests;

/// <summary><c>larva queen read</c>: a queen file checked against its profile, written as JSON (what tools read).</summary>
public sealed class QueenCommandTests
{
    [Fact]
    public void A_queen_file_is_read_with_its_profile_as_json()
    {
        string root = TestEnvironment.TempFolder("queen-read");
        // A repository with a profile of its own (.larva/profiles), and a file of that profile.
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        string profile = Path.Combine(root, ".larva", "profiles", "shop");
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(profile, "template.tqueen"), """
            tqueen 1.0;
            profile shop: "A shop's settings"
            chunk SHOP:
               name: TEXT = $folder
               size: INT(1..10) = 3
               tags: IDENTIFIER  many
            """);
        var larva = new LarvaProcess { WorkingDirectory = root, Config = Path.Combine(root, "defaults.json"), UserLanguages = Path.Combine(root, "user-languages") };

        File.WriteAllText(Path.Combine(root, "shop.queen"), "queen 1.0;\n\nchunk SHOP:\n   tags: a,\n   tags: b\n\nchunk NOTES:\n   seen: true\n");
        var (code, output) = larva.Run("queen", "read", "shop.queen");
        Assert.True(code == 0, output);
        var json = JsonNode.Parse(output[output.IndexOf('{')..])!;
        Assert.Equal("shop", (string?)json["profile"]);
        var shop = json["chunks"]!["SHOP"]!;
        Assert.Equal(Path.GetFileName(root), (string?)shop["name"]);
        Assert.Equal("3", (string?)shop["size"]);
        Assert.Equal(["a", "b"], shop["tags"]!.AsArray().Select(t => (string?)t));
        Assert.Equal("true", (string?)json["chunks"]!["NOTES"]!["seen"]);
        Assert.Contains(json["diagnostics"]!.AsArray(), d => (string?)d!["code"] == "QN141");

        File.WriteAllText(Path.Combine(root, "shop.queen"), "queen 1.0;\n\nchunk SHOP:\n   size: 40\n");
        (code, output) = larva.Run("queen", "read", "shop.queen");
        Assert.True(code == 1 && output.Contains("QN124"), output);

        File.WriteAllText(Path.Combine(root, "nothing.queen"), "queen 1.0;\n");
        (code, output) = larva.Run("queen", "read", "nothing.queen");
        Assert.True(code == 1 && output.Contains("QN140"), output);

        (code, output) = larva.Run("queen", "read");
        Assert.Equal(2, code);
    }

    /// <summary>
    /// <c>larva queen new</c>: a new file of a profile, with its keys' defaults written (the rest as comments), that reads
    /// without problems; never over a file that is there, nor named for another profile, nor of a profile there is not.
    /// </summary>
    [Fact]
    public void A_new_queen_file_is_made_from_its_profile()
    {
        string root = TestEnvironment.TempFolder("queen-new");
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        string profile = Path.Combine(root, ".larva", "profiles", "shop");
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(profile, "template.tqueen"), """
            tqueen 1.0;
            profile shop: "A shop's settings"
            /// The shop.
            chunk SHOP required:
               /// Its name.
               name: TEXT = $folder
               size: INT(1..10) = 3
               owner: TEXT  example "Ana"
            chunk EXTRA:
               note: TEXT
            """);
        var larva = new LarvaProcess { WorkingDirectory = root, Config = Path.Combine(root, "defaults.json"), UserLanguages = Path.Combine(root, "user-languages") };

        var (code, output) = larva.Run("queen", "new", "shop");
        Assert.True(code == 0, output);
        string text = File.ReadAllText(Path.Combine(root, "shop.queen"));
        Assert.Contains($"   name: {Path.GetFileName(root)},", text);
        Assert.Contains("   size: 3\n", text);
        Assert.Contains("   // owner: Ana", text);
        Assert.Contains("// chunk EXTRA:", text);
        (code, output) = larva.Run("queen", "read", "shop.queen");
        Assert.True(code == 0 && !output.Contains("\"code\""), "the new file reads without problems: " + output);

        (code, output) = larva.Run("queen", "new", "shop");
        Assert.True(code == 1 && output.Contains("QN101"), "never over a file that is there: " + output);
        (code, output) = larva.Run("queen", "new", "shop", "other.queen");
        Assert.True(code == 1 && output.Contains("QN140"), "a file named for another profile: " + output);
        (code, output) = larva.Run("queen", "new", "nothing");
        Assert.True(code == 1 && output.Contains("QN140"), "a profile there is not: " + output);
    }

    /// <summary>
    /// <c>larva queen pack</c>: a queen file in binary (a `many` chunk, an enumeration, bytes from a file), smaller than its
    /// text; <c>larva queen read</c> reads it as it reads the text (bytes as base64), <c>unpack</c> writes it back. A file
    /// with errors is not packed.
    /// </summary>
    [Fact]
    public void A_queen_file_packs_into_binary_and_back()
    {
        string root = TestEnvironment.TempFolder("queen-pack");
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        string profile = Path.Combine(root, ".larva", "profiles", "api");
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(profile, "template.tqueen"), """
            tqueen 1.0;
            profile api: "An API"
            chunk API required:
               name: TEXT = $folder
               logo: BYTES(max 1KB)
               version: VERSION
            chunk ENDPOINT many:
               path: TEXT  required
               method: [get, post] = get
            """);
        File.WriteAllBytes(Path.Combine(root, "logo.png"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(root, "api.queen"), "queen 1.0;\n\nchunk API:\n   name: Shop,\n   logo: @logo.png\n\nchunk ENDPOINT:\n   path: /orders,\n   method: post\n\nchunk ENDPOINT:\n   path: /users\n");
        var larva = new LarvaProcess { WorkingDirectory = root, Config = Path.Combine(root, "defaults.json"), UserLanguages = Path.Combine(root, "user-languages") };

        var (code, output) = larva.Run("queen", "pack", "api.queen");
        Assert.True(code == 0 && output.Contains("by the `api` profile"), output);
        long packed = new FileInfo(Path.Combine(root, "api.qbin")).Length;
        Assert.True(packed < new FileInfo(Path.Combine(root, "api.queen")).Length / 2, $"{packed} bytes");

        (code, output) = larva.Run("queen", "read", "api.qbin");
        Assert.True(code == 0, output);
        var json = JsonNode.Parse(output[output.IndexOf('{')..])!;
        Assert.Equal("AQID", (string?)json["chunks"]!["API"]!["logo"]);
        Assert.Equal(["post", "get"], json["chunks"]!["ENDPOINT"]!.AsArray().Select(e => (string?)e!["method"]));

        (code, output) = larva.Run("queen", "unpack", "api.qbin", "-o", "back.queen");
        Assert.True(code == 0, output);
        Assert.Contains("logo: b64\"AQID\"", File.ReadAllText(Path.Combine(root, "back.queen")));
        (code, output) = larva.Run("queen", "unpack", "api.qbin", "-o", "back.queen");
        Assert.True(code == 1 && output.Contains("QN101"), "never over a file that is there: " + output);

        string extraTerms = string.Join('.', Enumerable.Repeat("1", 65));
        File.WriteAllText(Path.Combine(root, "api.queen"), $"queen 1.0;\n\nchunk API:\n   version: v{extraTerms}\n");
        (code, output) = larva.Run("queen", "pack", "api.queen", "-o", "too-many.qbin");
        Assert.True(code == 1 && output.Contains("QN162") && !File.Exists(Path.Combine(root, "too-many.qbin")), output);

        File.WriteAllText(Path.Combine(root, "api.queen"), "queen 1.0;\n\nchunk API:\n   logo: @missing.png\n");
        (code, output) = larva.Run("queen", "pack", "api.queen", "-o", "broken.qbin");
        Assert.True(code == 1 && output.Contains("QN127") && !File.Exists(Path.Combine(root, "broken.qbin")), "a file with errors is not packed: " + output);
    }

    [Fact]
    public void A_self_describing_binary_keeps_its_entries_without_the_profile()
    {
        string root = TestEnvironment.TempFolder("queen-read-self");
        string profile = Path.Combine(root, ".larva", "profiles", "events");
        Directory.CreateDirectory(profile);
        string template = Path.Combine(profile, "template.tqueen");
        File.WriteAllText(template, """
            tqueen 1.0;
            profile events: "Events"
            chunk HEADER:
               logo: BYTES
            chunk EVENT many:
               name: TEXT many
            """);
        File.WriteAllText(Path.Combine(root, "events.queen"), """
            queen 1.0;

            chunk HEADER:
               logo: hex"0102"

            chunk EVENT:
               name: first,
               name: second

            chunk EVENT:
               name: third
            """);
        var larva = new LarvaProcess { WorkingDirectory = root, Config = Path.Combine(root, "defaults.json"), UserLanguages = Path.Combine(root, "user-languages") };
        var (code, output) = larva.Run("queen", "pack", "events.queen", "--self");
        Assert.True(code == 0, output);
        File.Delete(template);

        (code, output) = larva.Run("queen", "read", "events.qbin");
        Assert.True(code == 0, output);
        var json = JsonNode.Parse(output[output.IndexOf('{')..])!;
        Assert.Null(json["profile"]);
        Assert.Empty(json["diagnostics"]!.AsArray());
        var chunks = json["chunks"]!;
        Assert.Equal("AQI=", (string?)chunks["HEADER"]!["logo"]);
        var events = chunks["EVENT"]!.AsArray();
        Assert.Equal(2, events.Count);
        Assert.Equal(["first", "second"], events[0]!["name"]!.AsArray().Select(n => (string?)n));
        Assert.Equal("third", (string?)events[1]!["name"]);
    }

    [Fact]
    public void Generated_quoted_defaults_round_trip_literal_backslashes()
    {
        string root = TestEnvironment.TempFolder("queen-new-backslashes");
        string profile = Path.Combine(root, ".larva", "profiles", "paths");
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(profile, "template.tqueen"), """
            tqueen 1.0;
            profile paths: "Paths"
            chunk PATHS required:
               windows: TEXT = "C:\Program Files\Larva"
               beforeQuote: TEXT = "literal \\\"quote"
            """);
        var larva = new LarvaProcess { WorkingDirectory = root, Config = Path.Combine(root, "defaults.json"), UserLanguages = Path.Combine(root, "user-languages") };
        var (code, output) = larva.Run("queen", "new", "paths");
        Assert.True(code == 0, output);
        string generated = File.ReadAllText(Path.Combine(root, "paths.queen"));
        Assert.Contains("""windows: "C:\Program Files\Larva" """.TrimEnd(), generated);
        Assert.Contains("""beforeQuote: "literal \\"quote" """.TrimEnd(), generated);

        (code, output) = larva.Run("queen", "read", "paths.queen");
        Assert.True(code == 0, output);
        var json = JsonNode.Parse(output[output.IndexOf('{')..])!;
        Assert.Empty(json["diagnostics"]!.AsArray());
        var paths = json["chunks"]!["PATHS"]!;
        Assert.Equal(@"C:\Program Files\Larva", (string?)paths["windows"]);
        Assert.Equal("""literal \"quote""", (string?)paths["beforeQuote"]);
    }

    [Fact]
    public void A_binary_text_value_with_a_line_break_does_not_create_an_unpack_output()
    {
        string root = TestEnvironment.TempFolder("queen-unpack-line-break");
        // A self describing QBIN: queen 1.0, no profile, names A and x, one text entry.
        File.WriteAllBytes(Path.Combine(root, "multi.qbin"),
            [.. "QBIN"u8, 1, 0, 2, 1, 0, 0, 2, 1, (byte)'A', 1, (byte)'x', 1, 0, 1, 1, 0, 7, .. "one\ntwo"u8]);
        var larva = new LarvaProcess { WorkingDirectory = root, Config = Path.Combine(root, "defaults.json"), UserLanguages = Path.Combine(root, "user-languages") };

        var (code, output) = larva.Run("queen", "unpack", "multi.qbin");
        Assert.Equal(1, code);
        Assert.Contains("QN163", output);
        Assert.False(File.Exists(Path.Combine(root, "multi.queen")));
    }
}
