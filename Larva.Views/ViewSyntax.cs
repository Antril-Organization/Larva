using System.Text.Json.Nodes;

namespace Larva.Views
{
    /// <summary>
    /// A directive a language gives views (<c>@import System.Text</c>, <c>@attribute [Route("/")]</c>): its name, what it
    /// does and an example, for errors and the editor. Its text (the rest of its line, or code in braces) is the
    /// language's: larva hands it to the pack, which writes it in its own syntax.
    /// </summary>
    public sealed record ViewDirective(string Name, string? Help = null, string? Example = null);

    /// <summary>
    /// What a language's code looks like to the view reader: where its strings and comments are (a brace in them does not
    /// open or close anything), and the directives it gives views. Read from what the pack says of itself (<c>info</c>'s
    /// <c>views</c>) over its manifest's <c>"views": {quotes, escape, lineComment, blockComment}</c>; C's habits otherwise.
    /// </summary>
    public sealed record ViewSyntax(string[] Quotes, char? Escape, string? LineComment, (string Open, string Close)? BlockComment)
    {
        // First: C (below) is made with them.
        public static IReadOnlyList<ViewDirective> Legacy { get; } =
        [
            new("using", "Names from a namespace, without writing it", "@using App.Model"),
            new("inherits", "The class the component derives from (a Component)", "@inherits Page"),
        ];

        public static ViewSyntax C { get; } = new(["\"", "'", "`"], '\\', "//", ("/*", "*/"));

        /// <summary>
        /// The directives the language gives views. A pack that names none keeps the first ones views had:
        /// <c>@using</c> (a namespace's names) and <c>@inherits</c> (the base class), which larva hands it as
        /// <c>imports</c> and <c>base</c>.
        /// </summary>
        public IReadOnlyList<ViewDirective> Directives { get; init; } = Legacy;

        /// <summary>The language's name, in messages (null: "the language").</summary>
        public string? Language { get; init; }

        public ViewDirective? Directive(string name) => Directives.FirstOrDefault(d => d.Name == name);

        /// <summary>
        /// The syntax a manifest's <c>views</c> object gives (C's for what it leaves out), with what the pack says of
        /// itself over it (<paramref name="info"/>: <c>info</c>'s <c>views</c>, the same keys and <c>directives</c>).
        /// </summary>
        public static ViewSyntax From(JsonObject? views, JsonObject? info = null, string? language = null)
        {
            var merged = new JsonObject();
            foreach (var source in new[] { views, info })
            {
                if (source is null)
                    continue;
                foreach (var (key, value) in source)
                    merged[key] = value?.DeepClone();
            }
            if (views is null && info is null)
                return language is null ? C : C with { Language = language };
            string[] quotes = merged["quotes"] is JsonArray q ? [.. q.Select(x => x!.GetValue<string>())] : C.Quotes;
            char? escape = merged["escape"] is JsonValue e ? e.GetValue<string>() is { Length: 1 } s ? s[0] : null : merged.ContainsKey("escape") ? null : C.Escape;
            string? line = merged["lineComment"] is JsonValue l ? l.GetValue<string>() : merged.ContainsKey("lineComment") ? null : C.LineComment;
            (string, string)? block = merged["blockComment"] is JsonArray { Count: 2 } b ? (b[0]!.GetValue<string>(), b[1]!.GetValue<string>())
                : merged.ContainsKey("blockComment") ? null : C.BlockComment;
            var directives = merged["directives"] is JsonArray list ? [.. list.Select(Read).OfType<ViewDirective>()] : Legacy;
            return new ViewSyntax(quotes, escape, line, block) { Directives = directives, Language = language };
        }

        /// <summary>A directive as a pack writes it: its name, or <c>{name, help?, example?}</c>.</summary>
        private static ViewDirective? Read(JsonNode? node) => node switch
        {
            JsonValue v when v.TryGetValue(out string? name) && name.Length > 0 => new ViewDirective(name),
            JsonObject o when o["name"]?.GetValue<string>() is { Length: > 0 } name =>
                new ViewDirective(name, o["help"]?.GetValue<string>(), o["example"]?.GetValue<string>()),
            _ => null,
        };
    }
}
