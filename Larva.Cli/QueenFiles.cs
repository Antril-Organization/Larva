using System.Text.Json.Nodes;
using ValueType = Larva.Build.Profiles.ValueType;
using System.Text.RegularExpressions;
using Larva.Build;
using Larva.Build.Profiles;

/// <summary>
/// Editor features of queen files, from the profile the file's name chooses (<c>project.queen</c>: the <c>project</c>
/// profile): completion of chunk names, of the keys of the chunk the cursor is in and of the values a key takes (the
/// words of its list, the files and folders there are for a path, the program's types for a <c>TYPE</c>), and hovers
/// that explain chunks, keys and types; and of profiles' own <c>.tqueen</c> templates (types, modifiers, the chunks and
/// keys a condition or a rule names, the values they compare with, the profiles one extends). Answers are LSP JSON.
/// </summary>
internal static class QueenFiles
{
    private static readonly Regex ChunkLine = new(@"^\s*chunk\s+([A-Z][A-Z0-9_]*)\b", RegexOptions.Compiled);

    // LSP completion item kinds.
    private const int KindValue = 12, KindKey = 10, KindChunk = 9, KindKeyword = 14, KindFile = 17, KindFolder = 19, KindClass = 7, KindInterface = 8, KindStruct = 22, KindEnum = 13, KindText = 1;

    /// <summary>The chunk the line <paramref name="line"/> belongs to (the last `chunk NAME:` at or above it).</summary>
    private static string? ChunkAt(string[] lines, int line)
    {
        for (int l = Math.Min(line, lines.Length - 1); l >= 0; l--)
        {
            if (ChunkLine.Match(lines[l]) is { Success: true } match)
                return match.Groups[1].Value;
        }
        return null;
    }

    private static string[] Lines(string text) => text.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();

    private static JsonObject List(JsonArray items) => new() { ["isIncomplete"] = false, ["items"] = items };

    /// <summary>
    /// Completion in the queen file at <paramref name="path"/> (null when no profile has its name). <paramref name="types"/>
    /// gives the program's types, asked only for a <c>TYPE</c> value.
    /// </summary>
    public static JsonNode? Complete(string path, string text, int line, int character, Func<ProgramTypes?>? types = null)
    {
        if (path.EndsWith(ProfileCatalog.TemplateExtension, StringComparison.OrdinalIgnoreCase))
            return CompleteTemplate(path, text, line, character);
        if (ProfileCatalog.ForFile(path) is not { } profile)
            return null;
        var lines = Lines(text);
        if (line >= lines.Length)
            return null;
        string before = lines[line][..Math.Min(character, lines[line].Length)];
        var items = new JsonArray();
        var chunks = profile.Chunks.ToList();
        // `chunk |`: the chunks.
        if (Regex.Match(before, @"^\s*chunk\s+([A-Z0-9_]*)$") is { Success: true })
        {
            foreach (var chunk in chunks)
                items.Add(Item(chunk.Name, chunk.Doc, KindChunk, chunk.Name + ":"));
            return List(items);
        }
        var spec = ChunkAt(lines, line) is { } name ? profile.Chunk(name) : null;
        // The entry the cursor is in: after the last `,` outside a list (`a: 1, b: [x, y]`).
        int entryStart = 0, depth = 0;
        for (int i = 0; i < before.Length; i++)
        {
            if (before[i] == '[')
                depth++;
            else if (before[i] == ']' && depth > 0)
                depth--;
            else if (before[i] == ',' && depth == 0)
                entryStart = i + 1;
        }
        string entry = before[entryStart..];
        // `key: |`, `key: [a, |`, `key: src/|`: the values the key takes, for what is written of it so far.
        if (Regex.Match(entry, @"^\s*(?<key>[A-Za-z_][\w.]*)\s*:\s*(?<value>.*)$") is { Success: true } valued
            && !valued.Groups["value"].Value.Contains("//", StringComparison.Ordinal))
        {
            if (spec is null)
                return null;
            var key = spec.Key(valued.Groups["key"].Value);
            var type = key?.Type ?? (spec.Open ? spec.OtherKeys : null);
            if (type is null)
                return null;
            string value = valued.Groups["value"].Value;
            // In a list: what follows its `[` or its last `,`.
            int listed = Math.Max(value.LastIndexOf('['), value.LastIndexOf(','));
            string written = (listed >= 0 ? value[(listed + 1)..] : value).TrimStart().TrimStart('"');
            int start = before.Length - written.Length;
            Values(items, type, key, written, line, start, character, path, types);
            if (key?.Default is { } fallback && !items.Any(i => (string?)i!["label"] == fallback))
            {
                string filled = QueenValidator.Fill(fallback, Path.GetFileName(Path.GetDirectoryName(path)) ?? "", path);
                items.Add(Item(filled, $"The default. {Explain(key)}", KindText, filled));
            }
            if (items.Count == 0 && key?.Example is { } example)
                items.Add(Item(example, $"Example. {Explain(key)}", KindText, example));
            return List(items);
        }
        // A key (or `chunk` itself at the start of a line).
        if (Regex.IsMatch(entry, @"^\s*[A-Za-z_]?[\w.]*$"))
        {
            if (spec is not null)
            {
                foreach (var key in spec.Keys)
                    items.Add(Item(key.Name, Explain(key), KindKey, key.Name + ": "));
            }
            if (before.IndexOf(',') < 0)
                items.Add(Item("chunk", $"A section of the file: {string.Join(", ", chunks.Select(c => c.Name))}.", KindKeyword, "chunk "));
            return List(items);
        }
        return null;
    }

    /// <summary>The values of a type for what is written so far (<paramref name="written"/>, from <paramref name="start"/>).</summary>
    private static void Values(JsonArray items, ValueType type, KeySpec? key, string written, int line, int start, int end, string path, Func<ProgramTypes?>? types)
    {
        switch (type)
        {
            case UnionType union:
                foreach (var alternative in union.Alternatives)
                    Values(items, alternative, key, written, line, start, end, path, types);
                return;
            case ListType list:
                Values(items, list.Item, key, written, line, start, end, path, types);
                return;
            case TypeType wanted:
                if (types?.Invoke() is { } program)
                {
                    foreach (var candidate in program.Candidates(wanted).Take(200))
                    {
                        var item = Item(candidate.FullName, TypeDoc(candidate), candidate.Kind switch { "interface" => KindInterface, "value" => KindStruct, "enum" => KindEnum, _ => KindClass }, candidate.FullName);
                        item["detail"] = candidate.Own ? $"{candidate.Kind} of the program" : $"{candidate.Kind} of a library";
                        item["sortText"] = (candidate.Own ? "0" : "1") + candidate.FullName;
                        items.Add(Edit(item, line, start, end));
                    }
                }
                return;
            case PathType or FileType or FolderType or GlobType:
                Paths(items, type, written, line, start, end, path);
                return;
            case BytesType bytes:
                // `@` then a file; else the ways bytes are written.
                if (written.StartsWith('@'))
                {
                    Paths(items, new PathType(PathKind.Any), written[1..], line, start + 1, end, path);
                    return;
                }
                foreach (var (form, doc) in new[]
                {
                    ("@", "The bytes of a file, relative to this file's folder (read when the file is packed or read)."),
                    ("b64\"\"", "Bytes in base64."),
                    ("hex\"\"", "Bytes in hexadecimal: two digits a byte."),
                })
                {
                    var item = Edit(Item(form, $"{doc}\n\n{(key is null ? "" : Explain(key))}", KindValue, form), line, start, end);
                    if (form == "@")
                        item["command"] = new JsonObject { ["title"] = "Suggest", ["command"] = "editor.action.triggerSuggest" };
                    items.Add(item);
                }
                return;
        }
        foreach (string value in type.Values)
            items.Add(Item(value, key is null ? "" : Explain(key), KindValue, value));
    }

    /// <summary>
    /// The files and folders there are for a path being written: under the queen file's folder (or the absolute folder
    /// written), the part after its last <c>/</c> replaced. A folder ends with <c>/</c> (completion goes on into it).
    /// </summary>
    private static void Paths(JsonArray items, ValueType type, string written, int line, int start, int end, string path)
    {
        string normal = written.Replace('\\', '/');
        bool absolute = PathType.Rooted(normal);
        if (type is PathType { Kind: PathKind.Relative } && absolute || type is PathType { Kind: PathKind.Absolute } && !absolute && normal.Length > 0)
            return;
        int slash = normal.LastIndexOf('/');
        string typedFolder = slash >= 0 ? normal[..(slash + 1)] : "";
        string baseFolder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string folder;
        try
        {
            folder = absolute ? Path.GetFullPath(typedFolder.Length > 0 ? typedFolder : normal) : Path.GetFullPath(Path.Combine(baseFolder, typedFolder));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return;
        }
        if (!Directory.Exists(folder))
            return;
        int segment = start + (slash + 1);
        var (extensions, profile) = type is FileType file ? (file.Extensions, file.Profile) : ([], null);
        bool files = type is not FolderType;
        try
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(folder).Order(StringComparer.OrdinalIgnoreCase).Take(500))
            {
                string name = Path.GetFileName(entry);
                if (name.StartsWith('.') && !normal.EndsWith('.'))
                    continue;
                bool isFolder = Directory.Exists(entry);
                if (isFolder ? name is "bin" or "obj" && type is not FolderType : !files)
                    continue;
                if (!isFolder && extensions.Length > 0 && !extensions.Any(x => name.EndsWith(x, StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (!isFolder && profile is not null && ProfileCatalog.NameOf(name) != profile)
                    continue;
                // A path in a project file is written relative to its folder, with `/`.
                string text = isFolder ? name + "/" : name;
                var item = Item(text, isFolder ? "A folder." : "A file.", isFolder ? KindFolder : KindFile, text);
                if (isFolder)
                    item["command"] = new JsonObject { ["title"] = "Suggest", ["command"] = "editor.action.triggerSuggest" };
                items.Add(Edit(item, line, segment, end));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>An item that replaces the text from <paramref name="start"/> to <paramref name="end"/> on its line.</summary>
    private static JsonObject Edit(JsonObject item, int line, int start, int end)
    {
        item["textEdit"] = new JsonObject
        {
            ["range"] = new JsonObject
            {
                ["start"] = new JsonObject { ["line"] = line, ["character"] = start },
                ["end"] = new JsonObject { ["line"] = line, ["character"] = end },
            },
            ["newText"] = (string?)item["insertText"],
        };
        item["filterText"] = (string?)item["insertText"];
        return item;
    }

    private static string TypeDoc(ProgramType type) =>
        $"**{type.Kind} {type.FullName}**"
        + (type.Is.Count > 0 ? $"\n\nIs: {string.Join(", ", type.Is.Order(StringComparer.Ordinal).Select(i => $"`{i}`"))}" : "")
        + (type.Doc is { Length: > 0 } doc ? $"\n\n{doc}" : "")
        + (type.File is { } file ? $"\n\n{Path.GetFileName(file)}:{type.Line}" : "");

    // ── .tqueen ──

    /// <summary>
    /// Completion in a <c>.tqueen</c>: the words at the start of a line; a key's type after its <c>:</c>, then its modifiers;
    /// in a condition (after <c>when</c>, <c>and</c>, <c>or</c>, <c>not</c>, <c>(</c>) the keys of the chunk and the
    /// chunks (in a rule, <c>CHUNK.</c>); after <c>CHUNK.</c> its keys; after <c>key ==</c>, <c>!=</c> or <c>in [</c> the
    /// values the key takes; the profiles after <c>extends</c> and <c>FILE(profile</c>.
    /// </summary>
    private static JsonNode? CompleteTemplate(string path, string text, int line, int character)
    {
        var lines = Lines(text);
        if (line >= lines.Length)
            return null;
        string before = lines[line][..Math.Min(character, lines[line].Length)];
        var items = new JsonArray();
        if (before.TrimStart().StartsWith("//", StringComparison.Ordinal))
            return null;
        // What the template says so far (its chunks and keys), read as it is.
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        string name = Path.GetFileName(folder);
        var profile = ProfileParser.Parse(text, path, name, [], other => ProfileCatalog.Get(other, folder));
        var chunks = profile?.Chunks.ToList() ?? [];
        bool inRules = false;
        string? chunkName = null;
        for (int l = 0; l <= line && l < lines.Length; l++)
        {
            string trimmed = lines[l].TrimStart();
            if (Regex.Match(trimmed, @"^chunk\s+([A-Z][A-Z0-9_]*)") is { Success: true } opened)
            {
                chunkName = opened.Groups[1].Value;
                inRules = false;
            }
            else if (Regex.IsMatch(trimmed, @"^rules\s*:"))
                inRules = true;
        }
        var own = chunkName is null ? null : chunks.FirstOrDefault(c => c.Name == chunkName);

        // `extends |`, `FILE(profile |`: profiles.
        if (Regex.IsMatch(before, @"(\bextends|\bFILE\(\s*profile)\s+[\w-]*$"))
        {
            foreach (string profileName in ProfileCatalog.Names(folder).Where(n => n != name))
                items.Add(Item(profileName, ProfileCatalog.Get(profileName, folder)?.Description ?? "", KindChunk, profileName));
            return List(items);
        }
        // `CHUNK.|`: its keys.
        if (Regex.Match(before, @"\b([A-Z][A-Z0-9_]*)\.([\w.]*)$") is { Success: true } dotted && chunks.FirstOrDefault(c => c.Name == dotted.Groups[1].Value) is { } named)
        {
            foreach (var key in named.Keys)
                items.Add(Item(key.Name, Explain(key), KindKey, key.Name));
            return List(items);
        }
        // `key == |`, `CHUNK.key != |`, `key in [a, |`: the values of that key.
        if (Regex.Match(before, @"(?<ref>[A-Za-z_][\w.]*)\s*(?:==|!=|in\s*\[(?:[^\]]*,)?)\s*[\w.-]*$") is { Success: true } compared)
        {
            var reference = ProfileParser.Reference(compared.Groups["ref"].Value);
            var chunk = reference.Chunk is { } c ? chunks.FirstOrDefault(x => x.Name == c) : own;
            if (chunk?.Key(reference.Key) is { } key)
            {
                foreach (string value in key.Type.Values)
                    items.Add(Item(value, Explain(key), KindValue, value));
            }
            return List(items);
        }
        // In a condition: keys (of this chunk; in a rule, of every chunk as CHUNK.key) and chunks, and `exists(`, `not`.
        if (Regex.IsMatch(before, @"(\bwhen|\band|\bor|\bnot|\()\s+[\w.]*$|\(\s*[\w.]*$|\bexists\(\s*[\w.]*$"))
        {
            if (!inRules && own is not null)
                foreach (var key in own.Keys)
                    items.Add(Item(key.Name, Explain(key), KindKey, key.Name));
            foreach (var chunk in chunks)
                items.Add(Item(chunk.Name + ".", chunk.Doc, KindChunk, chunk.Name + "."));
            foreach (string word in new[] { "not ", "exists(" })
                items.Add(Item(word.Trim(), QueenKeywords.Template[word.Trim(' ', '(')], KindKeyword, word));
            return List(items);
        }
        // A rule's line: `error` or `warning`, then `when`.
        if (inRules && Regex.IsMatch(before, @"^\s*[a-z]*$"))
        {
            foreach (string word in new[] { "error when ", "warning when " })
                items.Add(Item(word.Trim(), QueenKeywords.Template[word.Trim()], KindKeyword, word));
            return List(items);
        }
        bool keyLine = !inRules && Regex.IsMatch(before, @"^\s*[A-Za-z_][\w.]*\s*:") && !Regex.IsMatch(before, @"^\s*(chunk|profile|rules)\b");
        if (keyLine && Regex.IsMatch(before, @"(:|\|)\s*[A-Z]*$"))
        {
            foreach (string keyword in ProfileParser.TypeKeywords)
                items.Add(Item(keyword, QueenKeywords.Type(keyword), KindKeyword, keyword));
        }
        else if (keyLine)
        {
            foreach (string modifier in new[] { "required", "many", "only when ", "required when ", "deprecated \"\"", "example \"\"", "= " })
                items.Add(Item(modifier.Trim(), QueenKeywords.Template[modifier.Split(' ', 2) is [var w, var rest] && rest.StartsWith("when") ? w + " when" : modifier.Split(' ')[0]], KindKeyword, modifier));
        }
        else if (Regex.IsMatch(before, @"^\s*[a-z]*$"))
        {
            foreach (string word in new[] { "chunk ", "profile ", "rules:", "open chunks" })
                items.Add(Item(word.Trim(), QueenKeywords.Template[word.Trim().TrimEnd(':')], KindKeyword, word));
        }
        else if (Regex.IsMatch(before, @"^\s*chunk\s+[A-Z][A-Z0-9_]*(\s+\w+)*\s+\w*$"))
        {
            foreach (string word in new[] { "required", "many", "open" })
                items.Add(Item(word, QueenKeywords.Template["chunk " + word], KindKeyword, word));
        }
        return List(items);
    }

    // ── Hover ──

    /// <summary>
    /// A hover in the queen file at <paramref name="path"/>: a keyword's description, a chunk's or a key's explanation, or a
    /// TYPE value's type; in a template, its keywords and types, and the chunks and keys it declares (`CHUNK.key` in a rule).
    /// </summary>
    public static JsonNode? Hover(string path, string text, int line, int character, Func<ProgramTypes?>? types = null)
    {
        var lines = Lines(text);
        if (line >= lines.Length)
            return null;
        string current = lines[line];
        if (current.TrimStart().StartsWith("//", StringComparison.Ordinal))
            return null;
        int start = Math.Min(character, current.Length), end = start;
        while (start > 0 && (char.IsLetterOrDigit(current[start - 1]) || current[start - 1] is '_' or '.' or '$'))
            start--;
        while (end < current.Length && (char.IsLetterOrDigit(current[end]) || current[end] is '_' or '.'))
            end++;
        // An operator (`==`, `!=`, `=`) is a word of its own.
        if (start == end || current[start..end].Trim('.', '$').Length == 0)
        {
            start = end = Math.Min(character, current.Length);
            while (start > 0 && current[start - 1] is '=' or '!')
                start--;
            while (end < current.Length && current[end] is '=' or '!')
                end++;
        }
        bool template = path.EndsWith(ProfileCatalog.TemplateExtension, StringComparison.OrdinalIgnoreCase);
        if (start == end && template)
            return null;
        if (template)
            return Hovered(HoverTemplate(path, text, lines, line, current, start, end), line, start, end);
        if (ProfileCatalog.ForFile(path) is not { } profile)
            return null;
        // `$[…]` around the cursor: a computed value.
        int at = Math.Min(character, current.Length);
        int open = at > 0 ? current.LastIndexOf("$[", at - 1, StringComparison.Ordinal) : -1;
        if (open >= 0 && (current.IndexOf(']', open) is var close && (close < 0 || close + 1 >= at)))
            return Hovered(QueenKeywords.File["$["], line, open, close < 0 ? current.Length : close + 1);
        if (start == end)
            return null;
        string word = current[start..end];
        string? markdown = null;
        var spec = ChunkAt(lines, line) is { } name ? profile.Chunk(name) : null;
        if (word is "queen" && line == 0 || word is "true" or "false" || word is "b64" or "hex" && end < current.Length && current[end] == '"')
            markdown = QueenKeywords.File[word];
        else if (word is "chunk" && ChunkLine.IsMatch(current))
            markdown = QueenKeywords.File["chunk"] + $"\n\nThe chunks of a `{profile.Name}` file: {string.Join(", ", profile.Chunks.Select(c => $"`{c.Name}`" + (c.Many ? " (many)" : "")))}.";
        else if (profile.Chunk(word) is { } chunk && ChunkLine.IsMatch(current))
            markdown = $"**chunk {chunk.Name}**\n\n{chunk.Doc}\n\nKeys: {string.Join(", ", chunk.Keys.Select(k => $"`{k.Name}`"))}";
        else if (spec?.Key(word) is { } key && Regex.IsMatch(current[end..], @"^\s*:"))
            markdown = $"**{spec.Name} {key.Name}**\n\n{Explain(key)}";
        else if (spec is not null && Regex.Match(current[..start], @"(?:^|,)\s*([A-Za-z_][\w.]*)\s*:\s*\[?[^,]*$") is { Success: true } owner
                 && QueenValidator.TypeOf(spec.Key(owner.Groups[1].Value)?.Type) is not null && types?.Invoke()?.Find(word) is { } type)
            markdown = TypeDoc(type);
        return Hovered(markdown, line, start, end);
    }

    /// <summary>A hover in a template: a keyword or a type; a chunk it declares; a key (its own chunk's, or `CHUNK.key`).</summary>
    private static string? HoverTemplate(string path, string text, string[] lines, int line, string current, int start, int end)
    {
        if (QueenKeywords.AtTemplate(current, start, end) is { } keyword)
            return keyword;
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var profile = ProfileParser.Parse(text, path, Path.GetFileName(folder), [], other => ProfileCatalog.Get(other, folder));
        if (profile is null)
            return null;
        string word = current[start..end];
        var reference = ProfileParser.Reference(word);
        if (reference.Chunk is null && profile.Chunk(word) is { } chunk)
            return $"**chunk {chunk.Name}**" + (chunk.Required ? " required" : "") + (chunk.Many ? " many" : "") + (chunk.Open ? " open" : "")
                + $"\n\n{chunk.Doc}\n\nKeys: {string.Join(", ", chunk.Keys.Select(k => $"`{k.Name}`"))}";
        string? own = null;
        for (int l = Math.Min(line, lines.Length - 1); l >= 0 && own is null; l--)
        {
            if (Regex.IsMatch(lines[l], @"^\s*rules\s*:"))
                break;
            if (ChunkLine.Match(lines[l]) is { Success: true } opened)
                own = opened.Groups[1].Value;
        }
        var spec = reference.Chunk is { } named ? profile.Chunk(named) : own is null ? null : profile.Chunk(own);
        return spec?.Key(reference.Key) is { } key ? $"**{spec.Name} {key.Name}**\n\n{Explain(key)}" : null;
    }

    private static JsonObject? Hovered(string? markdown, int line, int start, int end)
    {
        if (markdown is null)
            return null;
        return new JsonObject
        {
            ["contents"] = new JsonObject { ["kind"] = "markdown", ["value"] = markdown },
            ["range"] = new JsonObject
            {
                ["start"] = new JsonObject { ["line"] = line, ["character"] = start },
                ["end"] = new JsonObject { ["line"] = line, ["character"] = end },
            },
        };
    }

    private static string Explain(KeySpec key) =>
        key.Doc
        + $"\n\nTakes {key.Type.Describe()}."
        + (key.Default is { } fallback ? $" Default: `{fallback}`." : "")
        + (key.Required ? " Required." : "")
        + (key.RequiredWhen is { } required ? $" Required when {required.Text}." : "")
        + (key.OnlyWhen is { } only ? $" Only when {only.Text}." : "")
        + (key.Many ? " Any number of times." : "")
        + (key.Deprecated is { } why ? $"\n\nDeprecated: {why}" : "")
        + (key.Example is { } example ? $"\n\nExample: `{key.Name}: {example}`" : "");

    private static JsonObject Item(string label, string documentation, int kind, string insert) => new()
    {
        ["label"] = label,
        ["kind"] = kind,
        ["insertText"] = insert,
        ["documentation"] = new JsonObject { ["kind"] = "markdown", ["value"] = documentation },
    };
}
