using System.Text.Json;
using System.Text.Json.Nodes;
using Larva.Build;
using Larva.Build.Profiles;

/// <summary>
/// <c>larva queen read &lt;file.queen&gt;</c>: a queen file checked against its profile (the one its name chooses, as its
/// place sees it: its project's tools' profiles too), written as JSON for a tool or an API that uses queen files:
/// <code>
/// { "file": "…/nest.queen", "profile": "nest",
///   "chunks": { "NEST": { "model": "Shop.Data.ShopDb", "migrations": "migrations" } },
///   "diagnostics": [ { "code": "QN124", "message": "…", "line": 3, "column": 15, "error": true } ] }
/// </code>
/// Every key the profile declares is there, with the file's value or its default (a key without either is left out); a
/// <c>many</c> key's values are a list, a list value is a list; other values are text as written. Keys an open chunk
/// allows, and chunks an open profile allows, are there as written. A self-describing binary without its profile uses only
/// the names and values in the file; repeated chunks or keys are arrays. The exit code is 1 when the file has errors.
/// </summary>
internal static class QueenCommand
{
    private const string Usage =
        "usage: larva queen read <file.queen|file.qbin>                 the file checked against its profile, as JSON\n"
        + "       larva queen new <profile> [file.queen]                   a new queen file of that profile: its chunks and keys, with their defaults\n"
        + "       larva queen pack <file.queen> [-o file.qbin] [--self]    the file in binary (by its profile's numbers; --self: with its names)\n"
        + "       larva queen unpack <file.qbin> [-o file.queen]           a binary queen file as text";

    public static int Run(string[] args)
    {
        switch (args)
        {
            case ["new", var profileName, .. var rest] when rest.Length <= 1:
                return New(profileName, rest.Length == 1 ? rest[0] : null);
            case ["pack", var source, .. var options]:
                return Pack(source, Option(options, "-o"), options.Contains("--self"));
            case ["unpack", var source, .. var options]:
                return Unpack(source, Option(options, "-o"));
            case ["read", var file]:
                var (json, ok) = Read(file);
                Console.WriteLine(json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return ok ? 0 : 1;
            default:
                Console.Error.WriteLine(Usage);
                return 2;
        }
    }

    private static string? Option(string[] options, string name) =>
        Array.IndexOf(options, name) is >= 0 and var at && at + 1 < options.Length ? options[at + 1] : null;

    /// <summary>
    /// A queen file, text or binary (<c>.qbin</c>, or any file that starts like one), checked against its profile: the one
    /// its name chooses (a binary file's, the one its header names).
    /// </summary>
    internal static (QueenDocument? Document, QueenProfile? Profile) Load(string path, List<QueenDiagnostic> diagnostics)
    {
        if (!File.Exists(path))
        {
            diagnostics.Add(new QueenDiagnostic("QN101", $"`{Path.GetFileName(path)}` is not there", path, 1, 1));
            return (null, null);
        }
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add(new QueenDiagnostic("QN101", $"cannot read it: {e.Message}", path, 1, 1));
            return (null, null);
        }
        string folder = Path.GetDirectoryName(path)!;
        QueenDocument? document;
        QueenProfile? profile;
        if (QueenBinary.Is(bytes) || path.EndsWith(QueenBinary.Extension, StringComparison.OrdinalIgnoreCase))
            (document, profile) = QueenBinary.Read(bytes, path, name => ProfileCatalog.Get(name, folder), diagnostics);
        else
        {
            profile = ProfileCatalog.ForFile(path);
            if (profile is null)
            {
                diagnostics.Add(new QueenDiagnostic("QN140", $"no profile is named `{ProfileCatalog.NameOf(path) ?? Path.GetFileName(path)}` (a file's name chooses its profile: `project.queen`, or a tool's)", path, 1, 1));
                return (null, null);
            }
            document = QueenParser.Parse(System.Text.Encoding.UTF8.GetString(bytes), path, diagnostics);
        }
        if (document is not null && profile is not null)
            QueenValidator.Validate(document, profile, diagnostics);
        return (document, profile);
    }

    /// <summary>The file as JSON, and whether it is free of errors.</summary>
    internal static (JsonObject Json, bool Ok) Read(string file)
    {
        string path = Path.GetFullPath(file);
        var diagnostics = new List<QueenDiagnostic>();
        var json = new JsonObject { ["file"] = path };
        var (document, profile) = Load(path, diagnostics);
        json["profile"] = profile?.Name;
        var chunks = new JsonObject();
        json["chunks"] = chunks;
        if (document is not null)
        {
            if (profile is not null)
                Fill(chunks, document, profile, path);
            else
            {
                string folder = Path.GetDirectoryName(path)!;
                foreach (var group in document.Chunks.GroupBy(c => c.Name))
                {
                    var instances = group.Select(c => WrittenEntries(c, folder)).ToArray();
                    chunks[group.Key] = instances.Length == 1 ? instances[0] : new JsonArray(instances);
                }
            }
        }
        json["diagnostics"] = Diagnostics(diagnostics);
        return (json, !diagnostics.Any(d => d.IsError));
    }

    private static JsonArray Diagnostics(List<QueenDiagnostic> diagnostics) => new([.. diagnostics.Select(d => (JsonNode)new JsonObject
    {
        ["code"] = d.Code,
        ["message"] = d.Message,
        ["line"] = d.Line,
        ["column"] = d.Column,
        ["error"] = d.IsError,
    })]);

    /// <summary>
    /// <c>larva queen pack</c>: a queen file in binary, checked first (a file with errors is not packed), its <c>@file</c>
    /// bytes read in. By its profile's numbers, or with its names (<c>--self</c>: read without the profile). Says how big
    /// it is next to its text and its JSON.
    /// </summary>
    internal static int Pack(string source, string? output, bool self)
    {
        string path = Path.GetFullPath(source);
        var diagnostics = new List<QueenDiagnostic>();
        var (document, profile) = Load(path, diagnostics);
        if (document is not null)
        {
            byte[] packed = QueenBinary.Write(document, profile, Path.GetDirectoryName(path)!, diagnostics, self);
            if (!diagnostics.Any(d => d.IsError))
            {
                string target = Path.GetFullPath(output ?? Path.ChangeExtension(path, QueenBinary.Extension));
                File.WriteAllBytes(target, packed);
                long text = new FileInfo(path).Length;
                int json = System.Text.Encoding.UTF8.GetByteCount(Read(path).Json["chunks"]!.ToJsonString());
                Console.WriteLine($"{target}: {packed.Length} bytes ({Percent(packed.Length, text)} of the text's {text}, {Percent(packed.Length, json)} of its JSON's {json}){(self ? ", with its names" : $", by the `{profile!.Name}` profile")}");
                foreach (var warning in diagnostics)
                    Console.WriteLine(warning);
                return 0;
            }
        }
        foreach (var problem in diagnostics)
            Console.Error.WriteLine(problem);
        return 1;
    }

    private static string Percent(long part, long whole) => whole == 0 ? "-" : $"{100.0 * part / whole:0}%";

    /// <summary><c>larva queen unpack</c>: a binary queen file as text (its bytes as <c>b64"…"</c>); never over a file that is there.</summary>
    internal static int Unpack(string source, string? output)
    {
        string path = Path.GetFullPath(source);
        var diagnostics = new List<QueenDiagnostic>();
        var (document, _) = Load(path, diagnostics);
        foreach (var problem in diagnostics)
            Console.Error.WriteLine(problem);
        if (document is null || diagnostics.Any(d => d.IsError))
            return 1;
        string target = Path.GetFullPath(output ?? Path.ChangeExtension(path, ".queen"));
        if (File.Exists(target))
        {
            Console.Error.WriteLine($"error QN101: `{target}` is there already (larva queen unpack never overwrites: -o names another)");
            return 1;
        }
        string text;
        try
        {
            text = QueenBinary.Text(document);
        }
        catch (FormatException e)
        {
            Console.Error.WriteLine(new QueenDiagnostic("QN163", e.Message, path, 1, 1));
            return 1;
        }
        File.WriteAllText(target, text);
        Console.WriteLine(target);
        return 0;
    }

    private static void Fill(JsonObject chunks, QueenDocument document, QueenProfile profile, string path)
    {
        string folder = Path.GetFileName(Path.GetDirectoryName(path)) ?? "";
        string here = Path.GetDirectoryName(path)!;
        // The profile's chunks (each with every key it declares that has a value or a default), then the file's others.
        foreach (var spec in profile.Chunks)
        {
            // A `many` chunk: a list, one object for each time the file has it.
            if (spec.Many)
            {
                var each = new JsonArray();
                foreach (var instance in document.Named(spec.Name))
                    each.Add(Object(spec, instance.Entries));
                chunks[spec.Name] = each;
                continue;
            }
            var chunk = Object(spec, document.Named(spec.Name).SelectMany(c => c.Entries).ToList());
            if (chunk.Count > 0 || document.Named(spec.Name).Any())
                chunks[spec.Name] = chunk;
        }
        foreach (var chunk in document.Chunks.Where(c => profile.Chunk(c.Name) is null))
            chunks[chunk.Name] = WrittenEntries(chunk, here);

        JsonObject Object(ChunkSpec spec, List<QueenEntry> entries)
        {
            var chunk = new JsonObject();
            foreach (var key in spec.Keys)
            {
                var given = entries.Where(e => e.Key == key.Name).Select(e => e.Value).ToList();
                if (given.Count > 0)
                    chunk[key.Name] = key.Many ? new JsonArray([.. given.Select(v => Value(v, here))]) : Value(given[^1], here);
                else if (key.Default is { } fallback)
                    chunk[key.Name] = key.Many ? new JsonArray(JsonValue.Create(QueenValidator.Fill(fallback, folder, path))) : JsonValue.Create(QueenValidator.Fill(fallback, folder, path));
            }
            foreach (var other in entries.Where(e => spec.Key(e.Key) is null).GroupBy(e => e.Key))
                chunk[other.Key] = other.Count() > 1 ? new JsonArray([.. other.Select(e => Value(e.Value, here))]) : Value(other.Last().Value, here);
            return chunk;
        }
    }

    private static JsonObject WrittenEntries(QueenChunk chunk, string folder)
    {
        var written = new JsonObject();
        foreach (var entry in chunk.Entries.GroupBy(e => e.Key))
            written[entry.Key] = entry.Count() > 1 ? new JsonArray([.. entry.Select(e => Value(e.Value, folder))]) : Value(entry.First().Value, folder);
        return written;
    }

    /// <summary>
    /// <c>larva queen new &lt;profile&gt; [file]</c>: a new queen file of a profile (as the current folder sees it: its
    /// project's tools' and packages' profiles too), named for it (<c>&lt;profile&gt;.queen</c> in the current folder, or
    /// the file given, whose name must choose that profile). Each chunk of the profile is there with its doc; a required
    /// chunk written, the others as comments to uncomment. In a chunk, the keys with a value to write (their default, or
    /// their example when they are required) are written, the others as comments with what they take. Never overwrites.
    /// </summary>
    internal static int New(string profileName, string? file)
    {
        string path = Path.GetFullPath(file ?? profileName + ".queen");
        string folder = Path.GetDirectoryName(path)!;
        if (ProfileCatalog.Get(profileName, Directory.Exists(folder) ? folder : Directory.GetCurrentDirectory()) is not { } profile)
        {
            var known = ProfileCatalog.Names(Directory.Exists(folder) ? folder : null).ToList();
            Console.Error.WriteLine($"error QN140: no profile is named `{profileName}` here (profiles: {string.Join(", ", known)})");
            return 1;
        }
        if (ProfileCatalog.NameOf(path) != profile.Name)
        {
            Console.Error.WriteLine($"error QN140: a `{profile.Name}` file is named `{profile.Name}.queen` (a file's name chooses its profile), not `{Path.GetFileName(path)}`");
            return 1;
        }
        if (File.Exists(path))
        {
            Console.Error.WriteLine($"error QN101: `{path}` is there already (larva queen new never overwrites)");
            return 1;
        }
        Directory.CreateDirectory(folder);
        File.WriteAllText(path, Skeleton(profile, path));
        Console.WriteLine($"{path}: a `{profile.Name}` file");
        // What is still to fill in (a required key with neither a default nor an example).
        var (json, _) = Read(path);
        foreach (var problem in (json["diagnostics"] as JsonArray ?? []).OfType<JsonObject>())
            Console.WriteLine($"  {((bool?)problem["error"] == true ? "to fill in" : "note")} ({problem["line"]}): {problem["message"]}");
        return 0;
    }

    /// <summary>The text of a new file of <paramref name="profile"/>.</summary>
    internal static string Skeleton(QueenProfile profile, string path)
    {
        string folder = Path.GetFileName(Path.GetDirectoryName(path)) ?? "";
        var text = new System.Text.StringBuilder("queen 1.0;\n");
        if (profile.Description.Length > 0)
            text.Append($"\n// {profile.Name}: {profile.Description}\n");
        foreach (var chunk in profile.Chunks)
        {
            string lead = chunk.Required ? "" : "// ";
            text.Append('\n');
            foreach (string line in Lines(chunk.Doc))
                text.Append($"/// {line}\n");
            text.Append($"{lead}chunk {chunk.Name}:\n");
            var written = new List<(KeySpec Key, string Value)>();
            var commented = new List<(KeySpec Key, string Value)>();
            foreach (var key in chunk.Keys.Where(k => k.Deprecated is null))
            {
                string? value = key.Default is { } fallback ? QueenValidator.Fill(fallback, folder, path)
                    : key.Required ? key.Example
                    : null;
                // A key that only some files have (`only when`) waits as a comment.
                if (value is not null && key.OnlyWhen is null && chunk.Required)
                    written.Add((key, Quote(value)));
                else
                    commented.Add((key, value is not null ? Quote(value) : key.Example ?? $"<{key.Type.Describe()}>"));
            }
            for (int i = 0; i < written.Count; i++)
            {
                foreach (string line in Lines(written[i].Key.Doc))
                    text.Append($"   // {line}\n");
                text.Append($"{lead}   {written[i].Key.Name}: {written[i].Value}{(i < written.Count - 1 ? "," : "")}\n");
            }
            foreach (var (key, value) in commented)
            {
                string why = key.OnlyWhen is { } only ? $" (only when {only.Text})" : key.Required ? " (required)" : "";
                text.Append($"   // {key.Name}: {value}{why}{(Lines(key.Doc).FirstOrDefault() is { } doc ? "   — " + doc : "")}\n");
            }
        }
        return text.ToString();
    }

    private static IEnumerable<string> Lines(string? doc) =>
        (doc ?? "").Split('\n').Select(l => l.TrimEnd('\r').Trim()).Where(l => l.Length > 0);

    /// <summary>A value as a queen file writes it: a list, a word or a path as it is; other text in quotes.</summary>
    private static string Quote(string value) =>
        value.StartsWith('[') || value.StartsWith('"') || System.Text.RegularExpressions.Regex.IsMatch(value, @"^[\w./\\:@*$-]+$")
            ? value
            // Queen only consumes a backslash immediately before the delimiter. If one is already
            // before a quote, it stays literal and the added backslash escapes the quote.
            : "\"" + value.Replace("\"", "\\\"") + "\"";

    /// <summary>
    /// A value as JSON: a list as a list, bytes as base64 (a <c>@file</c>'s read from <paramref name="folder"/>), anything
    /// else as its text.
    /// </summary>
    private static JsonNode? Value(QueenValue value, string folder) => value switch
    {
        QueenList list => new JsonArray([.. list.Items.Select(i => Value(i, folder))]),
        QueenBytes bytes => JsonValue.Create(bytes.Load(folder) is { } data ? Convert.ToBase64String(data) : null),
        _ => JsonValue.Create(value.Display),
    };
}
