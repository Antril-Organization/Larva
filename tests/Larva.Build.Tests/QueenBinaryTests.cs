using Larva.Build.Profiles;
using Larva.Testing;

namespace Larva.Build.Tests;

/// <summary>
/// Bytes in queen files (<c>BYTES</c>: <c>b64"…"</c>, <c>hex"…"</c>, <c>@file</c>) and binary queen files (<c>.qbin</c>):
/// a document packed by its profile's numbers or with its names, read back as it was, smaller than its text; a file
/// packed by another layout of the profile or broken is not read.
/// </summary>
public sealed class QueenBinaryTests : CheckedTest
{
    private const string Api = """
        tqueen 1.0;
        profile api: "An API"
        chunk API required:
           name: TEXT = $folder
           version: VERSION
           logo: BYTES(max 1KB)
           seed: BYTES
        chunk ENDPOINT many:
           path: TEXT  required
           method: [get, post, put, delete] = get
           auth: BOOL = false
           timeout: INT
           ratio: NUMBER
           tags: LIST(IDENTIFIER)
        """;

    private const string File = """
        queen 1.0;

        chunk API:
           name: "Shop, the API",
           version: v1.2.0,
           logo: @logo.png,
           seed: hex"00ff10"

        chunk ENDPOINT:
           path: /orders,
           method: post,
           auth: true,
           timeout: 30,
           ratio: 0.25,
           tags: [orders, write]

        chunk ENDPOINT:
           path: /users,
           method: delete,
           timeout: -5
        """;

    private static QueenProfile Profile(string text = Api) => ProfileParser.Parse(text, "api/template.tqueen", "api", [])!;

    private static (QueenDocument Document, List<QueenDiagnostic> Problems) Parse(string text, string folder)
    {
        var problems = new List<QueenDiagnostic>();
        var document = QueenParser.Parse(text, Path.Combine(folder, "api.queen"), problems)!;
        QueenValidator.Validate(document, Profile(), problems);
        return (document, problems);
    }

    [Fact]
    public void Bytes_are_written_three_ways_and_checked()
    {
        string folder = TestEnvironment.TempFolder("queen-bytes");
        System.IO.File.WriteAllBytes(Path.Combine(folder, "logo.png"), [0x89, 0x50, 0x4E, 0x47]);
        var (document, problems) = Parse(File, folder);
        Check("it reads", problems.Count == 0, string.Join("; ", problems));
        var api = document.Chunks[0];
        Check("hex\"…\": the bytes", api["seed"]?.Value is QueenBytes { Data: [0x00, 0xFF, 0x10], File: null });
        Check("@file: the file, read when asked", api["logo"]?.Value is QueenBytes { File: "logo.png" } logo && logo.Load(folder) is [0x89, 0x50, 0x4E, 0x47]);
        var b64 = QueenParser.Parse("queen 1.0;\nchunk API:\n   seed: b64\"AP8Q\"\n", "x.queen", [])!;
        Check("b64\"…\": the bytes", b64.Chunks[0]["seed"]?.Value is QueenBytes { Data: [0x00, 0xFF, 0x10] });

        var bad = new List<QueenDiagnostic>();
        QueenParser.Parse("queen 1.0;\nchunk API:\n   seed: hex\"0g\"\n", "x.queen", bad);
        Check("not hexadecimal: QN018", bad.Any(d => d.Code == "QN018"), string.Join("; ", bad));
        (_, problems) = Parse("queen 1.0;\nchunk API:\n   logo: @missing.png\n", folder);
        Check("a file that is not there: QN127", problems.Any(d => d.Code == "QN127"), string.Join("; ", problems));
        System.IO.File.WriteAllBytes(Path.Combine(folder, "big.png"), new byte[2048]);
        (_, problems) = Parse("queen 1.0;\nchunk API:\n   logo: @big.png\n", folder);
        Check("more than `max`: QN128", problems.Any(d => d.Code == "QN128" && d.Message.Contains("1KB")), string.Join("; ", problems));
        (_, problems) = Parse("queen 1.0;\nchunk API:\n   seed: plain\n", folder);
        Check("not bytes: QN124", problems.Any(d => d.Code == "QN124"), string.Join("; ", problems));
        var template = new List<QueenDiagnostic>();
        ProfileParser.Parse("tqueen 1.0;\nprofile p: \"\"\nchunk A:\n   b: BYTES(2MB)\n", "p/template.tqueen", "p", template);
        Check("BYTES(...) not `max SIZE`: TQ030", template.Any(d => d.Code == "TQ030"), string.Join("; ", template));
        Check("BYTES(max 2MB)", Profile().Chunk("API")?.Key("logo")?.Type is BytesType { Max: 1024 });
    }

    [Fact]
    public void A_document_packs_and_reads_back_as_it_was()
    {
        string folder = TestEnvironment.TempFolder("queen-binary");
        System.IO.File.WriteAllBytes(Path.Combine(folder, "logo.png"), [0x89, 0x50, 0x4E, 0x47]);
        var (document, _) = Parse(File, folder);
        var profile = Profile();
        foreach (bool self in new[] { false, true })
        {
            var problems = new List<QueenDiagnostic>();
            byte[] packed = QueenBinary.Write(document, profile, folder, problems, self);
            Check($"packed (self: {self})", problems.Count == 0 && QueenBinary.Is(packed), string.Join("; ", problems));
            Check($"smaller than its text (self: {self}): {packed.Length} of {File.Length}", packed.Length < File.Length * (self ? 0.8 : 0.5));
            var (read, readProfile) = QueenBinary.Read(packed, "api.qbin", name => name == "api" ? profile : null, problems);
            Check($"read back (self: {self})", read is not null && readProfile?.Name == "api" && problems.Count == 0, string.Join("; ", problems));
            string text = QueenBinary.Text(read!);
            var again = QueenParser.Parse(text, Path.Combine(folder, "api.queen"), problems)!;
            Check($"as it was (self: {self})", Same(document, again, folder), text);
            QueenValidator.Validate(again, profile, problems);
            Check($"its text checks (self: {self})", problems.Count == 0, string.Join("; ", problems) + "\n" + text);
        }

        // Another layout of the profile (an option more), no profile, a broken file.
        byte[] byProfile = QueenBinary.Write(document, profile, folder, []);
        var other = Profile(Api.Replace("[get, post, put, delete]", "[get, post, put, delete, patch]"));
        var diagnostics = new List<QueenDiagnostic>();
        Check("another layout: QN161", QueenBinary.Read(byProfile, "api.qbin", _ => other, diagnostics).Document is null && diagnostics.Any(d => d.Code == "QN161"));
        diagnostics.Clear();
        Check("no profile of that name: QN161", QueenBinary.Read(byProfile, "api.qbin", _ => null, diagnostics).Document is null && diagnostics.Any(d => d.Code == "QN161"));
        diagnostics.Clear();
        byte[] selfPacked = QueenBinary.Write(document, profile, folder, [], self: true);
        Check("with its names: read without the profile", QueenBinary.Read(selfPacked, "api.qbin", _ => null, diagnostics).Document is not null && diagnostics.Count == 0, string.Join("; ", diagnostics));
        foreach (int cut in new[] { 3, 10, byProfile.Length / 2, byProfile.Length - 1 })
        {
            diagnostics.Clear();
            Check($"cut at {cut}: QN160", QueenBinary.Read(byProfile[..cut], "api.qbin", _ => profile, diagnostics).Document is null && diagnostics.Any(d => d.Code == "QN160"));
        }
    }

    /// <summary>The same chunks, keys and values (bytes by what they are: a file's read).</summary>
    private static bool Same(QueenDocument a, QueenDocument b, string folder) =>
        a.Chunks.Count == b.Chunks.Count && a.Chunks.Zip(b.Chunks).All(p => p.First.Name == p.Second.Name
            && p.First.Entries.Count == p.Second.Entries.Count
            && p.First.Entries.Zip(p.Second.Entries).All(e => e.First.Key == e.Second.Key && Value(e.First.Value, folder) == Value(e.Second.Value, folder)));

    private static string Value(QueenValue value, string folder) => value switch
    {
        QueenBytes bytes => Convert.ToHexString(bytes.Load(folder) ?? []),
        QueenList list => "[" + string.Join(",", list.Items.Select(i => Value(i, folder))) + "]",
        _ => value.GetType().Name + ":" + value.Display,
    };
}
