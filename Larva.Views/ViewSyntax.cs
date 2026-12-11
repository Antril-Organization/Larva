using System.Text.Json.Nodes;

namespace Larva.Views
{
    /// <summary>
    /// What a language's code looks like to the view reader: where its strings and comments are (a brace in them does not
    /// open or close anything). Read from the pack's manifest, <c>"views": {quotes, escape, lineComment, blockComment}</c>;
    /// C's habits otherwise.
    /// </summary>
    public sealed record ViewSyntax(string[] Quotes, char? Escape, string? LineComment, (string Open, string Close)? BlockComment)
    {
        public static ViewSyntax C { get; } = new(["\"", "'", "`"], '\\', "//", ("/*", "*/"));

        /// <summary>The syntax a manifest's <c>views</c> object gives (C's for what it leaves out).</summary>
        public static ViewSyntax From(JsonObject? views)
        {
            if (views is null)
                return C;
            string[] quotes = views["quotes"] is JsonArray q ? [.. q.Select(x => x!.GetValue<string>())] : C.Quotes;
            char? escape = views["escape"] is JsonValue e ? e.GetValue<string>() is { Length: 1 } s ? s[0] : null : C.Escape;
            string? line = views["lineComment"] is JsonValue l ? l.GetValue<string>() : views.ContainsKey("lineComment") ? null : C.LineComment;
            (string, string)? block = views["blockComment"] is JsonArray { Count: 2 } b ? (b[0]!.GetValue<string>(), b[1]!.GetValue<string>())
                : views.ContainsKey("blockComment") ? null : C.BlockComment;
            return new ViewSyntax(quotes, escape, line, block);
        }
    }
}
