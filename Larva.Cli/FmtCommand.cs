using System.Text;
using System.Text.Json.Nodes;

/// <summary>
/// <c>larva fmt</c>: source files written in their language's one style (its pack's <c>format</c>), in place; with
/// <c>--check</c>, nothing is written and the files that are not in that style are named (exit 1), for CI. A folder is
/// every source file under it, but its <c>bin</c>, <c>obj</c> and <c>out</c> folders.
/// </summary>
internal static class FmtCommand
{
    private const string Usage = """
        usage: larva fmt [--check] [<file or folder>...]    (none: the current folder)
               --check: write nothing; name the files not formatted (exit 1 when there is one)
        """;

    public static int Run(string[] args)
    {
        bool check = false;
        var targets = new List<string>();
        foreach (string arg in args)
        {
            if (arg == "--check")
                check = true;
            else if (!arg.StartsWith('-'))
                targets.Add(arg);
            else
                return Wrong($"unknown option `{arg}`");
        }
        if (targets.Count == 0)
            targets.Add(".");
        var files = new List<string>();
        foreach (string target in targets)
        {
            if (Directory.Exists(target))
                files.AddRange(SourcesUnder(target));
            else if (File.Exists(target))
                files.Add(target);
            else
            {
                Console.Error.WriteLine($"larva fmt: {target} not found");
                return 2;
            }
        }
        int unformatted = 0, written = 0;
        foreach (string file in files)
        {
            if (SourceBuild.Language([file]) is not { } pack)
                return 2; // SourceBuild.Language said what is wrong with the file
            try
            {
                string text = File.ReadAllText(file);
                if (pack.Call("format", new JsonObject { ["text"] = text })?["text"]?.GetValue<string>() is not { } formatted)
                {
                    Console.Error.WriteLine($"larva fmt: the {pack.Name} language does not format ({file})");
                    return 1;
                }
                if (formatted == text)
                    continue;
                unformatted++;
                if (check)
                    Console.WriteLine(file);
                else
                {
                    File.WriteAllText(file, formatted, new UTF8Encoding(false));
                    written++;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or LanguagePackException)
            {
                Console.Error.WriteLine($"larva: {e.Message}");
                return 1;
            }
        }
        if (check)
        {
            Console.Error.WriteLine(unformatted == 0 ? $"larva fmt: {Files(files.Count)} formatted" : $"larva fmt: {Files(unformatted)} of {files.Count} not formatted (larva fmt writes them)");
            return unformatted == 0 ? 0 : 1;
        }
        Console.Error.WriteLine($"larva fmt: {Files(written)} written, {files.Count - written} already formatted");
        return 0;
    }

    private static string Files(int count) => count == 1 ? "1 file" : $"{count} files";

    /// <summary>The source files of the installed languages under a folder (not its build output).</summary>
    private static IEnumerable<string> SourcesUnder(string folder)
    {
        var extensions = new HashSet<string>(LanguageRegistry.Extensions, StringComparer.OrdinalIgnoreCase);
        return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Where(f => extensions.Contains(Path.GetExtension(f)))
            .Where(f => !Path.GetRelativePath(folder, f).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(part => part is "bin" or "obj" or "out" or ".git"))
            .Order(StringComparer.Ordinal);
    }

    private static int Wrong(string message)
    {
        Console.Error.WriteLine($"larva fmt: {message}");
        Console.Error.WriteLine(Usage);
        return 2;
    }
}
