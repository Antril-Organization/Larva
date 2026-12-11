using System.Text.Json.Nodes;
using Larva.Views;

/// <summary>
/// The .weave files of a build (docs/design/web-components.md): read here (markup and numbered fragments) and given to
/// the language's pack in <c>compile</c>, which writes their code as its classes' members.
/// </summary>
internal static class ViewFiles
{
    public const string Extension = ".weave";

    public static bool Is(string path) => path.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The language of a build with views: the sources' (a view says `@language` when it has no sources beside it, or to
    /// check), null (said) when there is none or they differ.
    /// </summary>
    public static LanguagePack? Language(List<string> sources, List<string> views)
    {
        LanguagePack? language = null;
        if (sources.Count > 0)
        {
            if (LanguageRegistry.For(sources, out var problem) is not { } pack)
            {
                Console.Error.WriteLine($"larva: {problem}");
                return null;
            }
            language = pack;
        }
        foreach (string view in views)
        {
            if (!File.Exists(view))
            {
                Console.Error.WriteLine($"larva: {view} not found");
                return null;
            }
            if (Said(File.ReadAllText(view)) is not { } said)
                continue;
            if (LanguageRegistry.Named(said) is not { } named)
            {
                Console.Error.WriteLine($"larva: {view}: no installed language is `{said}` ({LanguageRegistry.Installed()})");
                return null;
            }
            if (language is not null && named != language)
            {
                Console.Error.WriteLine($"larva: {view} is in {named.Name} and the program in {language.Name}: a program's views are in its language (for now)");
                return null;
            }
            language = named;
        }
        if (language is null)
            Console.Error.WriteLine($"larva: {views[0]}: a view without sources beside it says its language: `@language antril`");
        return language;
    }

    /// <summary>
    /// The language of a view the editor has: the one its `@language` names, else its program's sources' (the first that
    /// is a language's). Null when neither says.
    /// </summary>
    public static LanguagePack? LanguageOf(string text, IEnumerable<string> sources) =>
        Said(text) is { } said ? LanguageRegistry.Named(said) : sources.Select(LanguageRegistry.ForFile).FirstOrDefault(p => p is not null);

    /// <summary>
    /// Views as the editor has them (<paramref name="texts"/>: path and text) read for <paramref name="language"/>'s pack:
    /// their requests, and what is wrong in each (its offset in it, code and message), problems and all.
    /// </summary>
    public static (JsonArray Requests, Dictionary<string, ViewDocument> Read) ReadTexts(IEnumerable<(string Path, string Text)> texts, LanguagePack language)
    {
        var syntax = Syntax(language);
        var requests = new JsonArray();
        var read = new Dictionary<string, ViewDocument>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, text) in texts)
        {
            // A view in another language is that language's (for now a program's views are in its language).
            if (Said(text) is { } said && LanguageRegistry.Named(said) != language)
                continue;
            var document = ViewParser.Parse(text, path, syntax);
            read[path] = document;
            requests.Add(document.Request());
        }
        return (requests, read);
    }

    /// <summary>
    /// How <paramref name="language"/> writes views: what it says of itself (<c>info</c>'s <c>views</c>: its strings,
    /// comments and directives, so a change to the language is a change to its views) over its manifest's <c>views</c>.
    /// </summary>
    public static ViewSyntax Syntax(LanguagePack language)
    {
        JsonObject? info = null;
        try
        {
            info = language.Info["views"] as JsonObject;
        }
        catch (LanguagePackException)
        {
            // A pack that does not load says so when it compiles; its manifest is enough to read the views.
        }
        return ViewSyntax.From(language.Manifest["views"] as JsonObject, info, language.Name);
    }

    /// <summary>The language a view's `@language` names, or null.</summary>
    private static string? Said(string text)
    {
        foreach (string line in text.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith("@language ", StringComparison.Ordinal))
                return trimmed["@language ".Length..].Trim().TrimEnd(';');
        }
        return null;
    }

    /// <summary>The views read for <paramref name="language"/>'s pack, or null (their problems printed).</summary>
    public static JsonArray? Read(List<string> views, LanguagePack language)
    {
        var syntax = Syntax(language);
        var result = new JsonArray();
        bool failed = false;
        foreach (string path in views)
        {
            var document = ViewParser.Parse(File.ReadAllText(path), path, syntax);
            foreach (string message in document.Messages())
                Console.Error.WriteLine(message);
            failed |= document.HasErrors;
            result.Add(document.Request());
        }
        return failed ? null : result;
    }
}
