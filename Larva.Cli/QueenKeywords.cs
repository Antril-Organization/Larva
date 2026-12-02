/// <summary>
/// What each word of the queen formats does, for the editor's hovers and completions: the words of a <c>.tqueen</c>
/// template (declarations, chunk and key modifiers, types, conditions, rules) and of a <c>.queen</c> file. A word that
/// means one thing on a chunk's line and another on a key's (<c>required</c>, <c>many</c>, <c>open</c>) has both.
/// </summary>
internal static class QueenKeywords
{
    /// <summary>The words of a template, by what they are written as (<c>only when</c> as two words).</summary>
    public static readonly IReadOnlyDictionary<string, string> Template = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["tqueen"] = "**tqueen 1.0;** The header of a template: the format and its version. A template says what the queen files of a profile may say; the folder it is in names the profile (`profiles/shop/template.tqueen`: `shop.queen` files).",
        ["profile"] = "**profile NAME: \"what it is\"** The profile this template declares: its name (the folder's) and a line that says what its files are for.",
        ["extends"] = "**profile NAME extends BASE:** The profile has every chunk, key and rule of `BASE` too, and adds its own (a chunk of its own replaces the base's of that name).",
        ["open chunks"] = "**open chunks** A file of this profile may have chunks the template does not declare (they are not checked); without it they are QN141.",
        ["chunk"] = "**chunk NAME [required] [many] [open [TYPE]]:** A section of the file, in capitals, with the keys declared under it. The `///` lines above it are its documentation (the editor shows it).",
        ["chunk required"] = "**required** (of a chunk) Every file of the profile has this chunk: without it, QN120.",
        ["chunk many"] = "**many** (of a chunk) A file may have this chunk any number of times, each one on its own (a list of objects: `chunk ENDPOINT:` once for each endpoint); its keys are checked in each, and `larva queen read` gives a list. Without it, a chunk written twice is QN008.",
        ["chunk open"] = "**open [TYPE]** (of a chunk) The chunk may have keys the template does not declare (`Name: value`), each a value of `TYPE` (a path when it says none): DEPS's `Shared: ../Shared`.",
        ["required"] = "**required** (of a key) Every time its chunk is there, the key is set: without it, QN122.",
        ["many"] = "**many** (of a key) The key may be set any number of times in its chunk (`proj: ../A,` `proj: ../B`): `larva queen read` gives a list. Without it, a key set twice is QN011.",
        ["only when"] = "**only when CONDITION** The key does something only when the condition holds (`only when gc == custom`): set otherwise, it is QN126 (a warning: it does nothing).",
        ["required when"] = "**required when CONDITION** The key is required when the condition holds (`required when gc == custom`): without it then, QN125.",
        ["deprecated"] = "**deprecated \"why\"** The key is still read, but a file that sets it gets QN143 with the reason (what to use instead).",
        ["example"] = "**example \"value\"** A value to show: the editor offers it, the hover shows it, `larva queen new` writes it for a required key with no default.",
        ["="] = "**= DEFAULT** The key's value when the file does not set it (`larva queen read` gives it). `$folder` is the name of the file's folder, `$file` the file's own name.",
        ["$folder"] = "**$folder** In a default: the name of the folder the file is in (`project.queen` in `Shop/`: `Shop`).",
        ["$file"] = "**$file** In a default: the file's name without its extension.",
        ["rules"] = "**rules:** Checks across keys and chunks, one per line under it: `error when CONDITION: \"message\"` or `warning …`. They see every chunk, as `CHUNK.key`.",
        ["error when"] = "**error [CODE] when CONDITION: \"message\"** A rule: when the condition holds the file has an error with that message (and code: QN150 by default, or the one given). The build fails.",
        ["warning when"] = "**warning [CODE] when CONDITION: \"message\"** A rule: when the condition holds the file has a warning with that message. The build goes on.",
        ["when"] = "**when** What a condition follows: `only when`, `required when`, `error when`, `warning when`.",
        ["and"] = "**A and B** Both conditions hold.",
        ["or"] = "**A or B** One of the conditions holds (`and` binds first; parentheses group).",
        ["not"] = "**not A** The condition does not hold.",
        ["exists"] = "**exists(key)** The file sets the key (a default does not count): `exists(BUILD.output)`.",
        ["in"] = "**key in [a, b]** The key's value is one of those.",
        ["=="] = "**key == value** The key's value (the file's, else its default) is that one. `CHUNK.key` reads another chunk's key.",
        ["!="] = "**key != value** The key's value is not that one.",
        ["implements"] = "**TYPE(implements X)** The value is a type of the program that is `X`'s or derives from it or implements it.",
        ["true"] = "**true** A `BOOL` value.",
        ["false"] = "**false** A `BOOL` value.",
    };

    /// <summary>What a type of a template takes.</summary>
    public static string Type(string keyword) => keyword switch
    {
        "TEXT" => "**TEXT** Any text (in quotes when it has a comma).",
        "IDENTIFIER" => "**IDENTIFIER** A name: letters, digits and `_`.",
        "NAME" => "**NAME** A name with dots (`Namespace.Type`).",
        "BYTES" => "**BYTES** Bytes: `b64\"…\"` (base64), `hex\"…\"` or `@file` (a file's, relative to the queen file's folder); `BYTES(max 2MB)` no more than that (QN128). A binary queen file (`larva queen pack`) carries them as they are, with no base64.",
        "TYPE" => "**TYPE** A type of the program (its own or a library's): `TYPE`, or `TYPE(implements System.Runtime.IGarbageCollector)`. Completed and checked with the program's types (QN144, QN145).",
        "INT" => "**INT** A whole number; `INT(0..3)` within a range.",
        "NUMBER" => "**NUMBER** A number, whole or not.",
        "BOOL" => "**BOOL** `true` or `false`.",
        "VERSION" => "**VERSION** A version: `v1.0`, `1.2.3`.",
        "PATH" => "**PATH** A path, relative to the file's folder or absolute (completed with the files there are).",
        "RPATH" => "**RPATH** A path relative to the file's folder.",
        "APATH" => "**APATH** An absolute path.",
        "FILE" => "**FILE** A file: `FILE(.dll .lva)` with one of those extensions, `FILE(profile project)` a queen file of that profile.",
        "FOLDER" => "**FOLDER** A folder.",
        "GLOB" => "**GLOB** A file, a folder or a pattern (`*` within a folder, `**` across folders: `src/**`).",
        "URL" => "**URL** An address: `https://…`, `antril.org/hive`.",
        "REGEX" => "**REGEX(\"pattern\")** Text that matches the pattern.",
        "LIST" => "**LIST(TYPE)** A list of that type (`[a, b]`), or a single value.",
        _ => "",
    };

    /// <summary>The words of a queen file.</summary>
    public static readonly IReadOnlyDictionary<string, string> File = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["queen"] = "**queen 1.0;** The header of a queen file: the format and its version. The file's name chooses its profile (`project.queen`: the `project` profile), which says its chunks and keys.",
        ["chunk"] = "**chunk NAME:** A section of the file: the `key: value` entries under it, up to the next `chunk`. Entries end with a comma or the line.",
        ["$["] = "**$[expression]** A value computed when the project is loaded (by its language: `$[Env(\"HOME\")]`); it is not checked until then.",
        ["true"] = "**true**",
        ["false"] = "**false**",
        ["b64"] = "**b64\"…\"** Bytes written in base64 (for a `BYTES` key). `larva queen pack` writes them as they are, with no base64.",
        ["hex"] = "**hex\"…\"** Bytes written in hexadecimal, two digits a byte (for a `BYTES` key).",
    };

    /// <summary>
    /// The description of the word <c>line[start..end]</c> of a template, from the words around it (a modifier of a chunk's
    /// line or of a key's, the two words of <c>only when</c>); null when it is no keyword.
    /// </summary>
    public static string? AtTemplate(string line, int start, int end)
    {
        string word = line[start..end];
        string before = line[..start].TrimEnd(), after = line[end..].TrimStart();
        string? previous = LastWord(before), next = FirstWord(after);
        bool chunkLine = System.Text.RegularExpressions.Regex.IsMatch(line, @"^\s*chunk\s");
        if (Type(word) is { Length: > 0 } type)
            return type;
        switch (word)
        {
            case "when" when previous is "only" or "required" or "error" or "warning":
                return Template[previous + " when"];
            case "only" or "error" or "warning" when next == "when":
                return Template[word + " when"];
            case "error" or "warning" when System.Text.RegularExpressions.Regex.IsMatch(line, @"^\s*(error|warning)\b"):
                return Template[word + " when"];
            case "required" when next == "when" && !chunkLine:
                return Template["required when"];
            case "required" or "many" or "open" when chunkLine:
                return Template["chunk " + word];
            case "open" or "chunks" when System.Text.RegularExpressions.Regex.IsMatch(line, @"^\s*open\s+chunks\b"):
                return Template["open chunks"];
        }
        return Template.TryGetValue(word, out var doc) ? doc : null;
    }

    private static string? LastWord(string text) =>
        System.Text.RegularExpressions.Regex.Match(text, @"([\w$]+)$") is { Success: true } m ? m.Groups[1].Value : null;

    private static string? FirstWord(string text) =>
        System.Text.RegularExpressions.Regex.Match(text, @"^([\w$]+)") is { Success: true } m ? m.Groups[1].Value : null;
}
