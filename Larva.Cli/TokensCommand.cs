using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// <c>larva tokens</c>: the parts of a text as its language's own lexer reads them, as JSON, for what colors code
/// somewhere else (a site, a terminal) or looks at it before building it. The text does not have to compile.
/// </summary>
internal static class TokensCommand
{
    private const string Usage = """
        usage: larva tokens [--lang <language>] <source file>...    (-: the standard input, with --lang when several languages are installed)
               JSON: [{ file, tokens: [{ start, length, kind, class }] }]: places in bytes of the text in UTF-8;
               class is keyword, type, string, number, literal, comment, doc, function, or null
        """;

    public static int Run(string[] args)
    {
        string? language = null;
        var files = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--lang" && i + 1 < args.Length)
                language = args[++i];
            else if (args[i] == "-" || !args[i].StartsWith('-'))
                files.Add(args[i]);
            else
                return Wrong($"unknown option `{args[i]}`");
        }
        if (files.Count == 0)
            return Wrong("which file?");
        var answer = new JsonArray();
        foreach (string file in files)
        {
            LanguagePack? pack = language is not null ? LanguageRegistry.Named(language)
                : file == "-" ? (LanguageRegistry.All.Count == 1 ? LanguageRegistry.All[0] : null)
                : SourceBuild.Language([file]);
            if (pack is null)
            {
                // SourceBuild.Language said what is wrong with a file.
                if (language is not null || file == "-")
                    Console.Error.WriteLine(language is not null ? $"larva: no language `{language}` ({LanguageRegistry.Installed()})" : "larva tokens: which language? (--lang)");
                return 2;
            }
            try
            {
                string text = file == "-" ? new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false)).ReadToEnd() : File.ReadAllText(file);
                var tokens = pack.Call("tokens", new JsonObject { ["text"] = text });
                answer.Add((JsonNode)new JsonObject { ["file"] = file, ["tokens"] = tokens?.DeepClone() });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or LanguagePackException)
            {
                Console.Error.WriteLine($"larva: {e.Message}");
                return 1;
            }
        }
        Console.OutputEncoding = new UTF8Encoding(false);
        Console.WriteLine(answer.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return 0;
    }

    private static int Wrong(string message)
    {
        Console.Error.WriteLine($"larva tokens: {message}");
        Console.Error.WriteLine(Usage);
        return 2;
    }
}
