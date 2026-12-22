using System.Text;
using System.Text.Json.Nodes;

namespace Larva.Views
{
    /// <summary>
    /// A problem in a view: its code (WV....), what is wrong and where (an offset in the file, and how much of it). A
    /// <paramref name="Warning"/> (<see cref="HtmlValidator"/>'s) does not stop the build; <c>@nowarn</c> silences it.
    /// </summary>
    public sealed record ViewDiagnostic(string Code, string Message, int Offset, int Length = 1, bool Warning = false);

    /// <summary>
    /// A .weave file read: its directives, its markup as a template (JSON, what System.Web.Components draws) and its code
    /// as fragments numbered in the template (each with its kind, its text and where it is, and the <c>@each</c> loops
    /// around it), for the language's pack to write as a class's members.
    /// </summary>
    public sealed class ViewDocument
    {
        public required string Path { get; init; }
        public required string Text { get; init; }
        public required string ClassName { get; init; }
        public string? Language { get; internal set; }
        public string? Namespace { get; internal set; }
        /// <summary>Where the text of <see cref="Namespace"/> starts (null: the file has no <c>@namespace</c>).</summary>
        public int? NamespaceStart { get; internal set; }
        public (string Name, int Start)? Inherits { get; internal set; }
        public List<(string Name, int Start)> Imports { get; } = [];
        /// <summary>The language's directives (<c>@import ...</c>, <c>@attribute ...</c>): name, text and where the text starts.</summary>
        public List<(string Name, string Text, int Start)> Directives { get; } = [];
        public List<(string Text, int Start)> Prelude { get; } = [];
        public List<(string Text, int Start)> Code { get; } = [];
        public JsonArray Template { get; internal set; } = [];
        public JsonArray Fragments { get; } = [];
        public List<ViewDiagnostic> Diagnostics { get; } = [];

        /// <summary>The warnings this file silences (<c>@nowarn WV0103</c>).</summary>
        public HashSet<string> Silenced { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The elements and components as they are written, each after the one that holds it.</summary>
        internal List<MarkupElement> Elements { get; } = [];

        /// <summary>Whether the file writes HTML that is not in it (<c>@html</c>).</summary>
        internal bool WritesHtml { get; set; }

        public bool HasErrors => Diagnostics.Any(d => !d.Warning);

        /// <summary>1-based line and column of <paramref name="offset"/>.</summary>
        public (int Line, int Column) LineColumn(int offset)
        {
            int line = 1, column = 1;
            for (int i = 0; i < offset && i < Text.Length; i++)
            {
                if (Text[i] == '\n')
                {
                    line++;
                    column = 1;
                }
                else
                    column++;
            }
            return (line, column);
        }

        /// <summary>Each diagnostic as larva prints it: <c>path(line,column): error WV0001: message</c> (or <c>warning</c>).</summary>
        public IEnumerable<string> Messages() => Diagnostics.Select(d =>
        {
            var (line, column) = LineColumn(d.Offset);
            return $"{Path}({line},{column}): {(d.Warning ? "warning" : "error")} {d.Code}: {d.Message}";
        });

        /// <summary>What the pack is given for this view (in <c>compile</c>'s <c>views</c>).</summary>
        public JsonObject Request()
        {
            var request = new JsonObject
            {
                ["path"] = System.IO.Path.GetFullPath(Path),
                ["text"] = Text,
                ["class"] = ClassName,
                ["imports"] = new JsonArray([.. Imports.Select(i => (JsonNode)new JsonObject { ["name"] = i.Name, ["start"] = i.Start })]),
                ["prelude"] = new JsonArray([.. Prelude.Select(p => (JsonNode)new JsonObject { ["text"] = p.Text, ["start"] = p.Start })]),
                ["code"] = new JsonArray([.. Code.Select(c => (JsonNode)new JsonObject { ["text"] = c.Text, ["start"] = c.Start })]),
                ["directives"] = new JsonArray([.. Directives.Select(d => (JsonNode)new JsonObject { ["name"] = d.Name, ["text"] = d.Text, ["start"] = d.Start })]),
                ["template"] = Template.ToJsonString(),
                ["fragments"] = Fragments.DeepClone(),
            };
            if (Namespace is not null)
                request["namespace"] = Namespace;
            if (Inherits is { } inherits)
                request["base"] = new JsonObject { ["name"] = inherits.Name, ["start"] = inherits.Start };
            return request;
        }
    }

    /// <summary>
    /// Reads a .weave file. Markup is HTML as the standard reads it, simplified (<see cref="HtmlSyntax"/>): elements
    /// without content, end tags left out (<c>li</c>, <c>p</c>, <c>td</c>, <c>option</c>...), elements of text only
    /// (<c>script</c>, <c>style</c>, <c>textarea</c>, <c>title</c>) and character references (<c>&amp;nbsp;</c>). <c>{code}</c> in text and attributes is the language's (its strings and comments
    /// skipped: <see cref="ViewSyntax"/>). <c>@if</c>, <c>@each</c>, <c>@html</c> and the file's own directives
    /// (<see cref="Own"/>: <c>@language</c>, <c>@namespace</c>, <c>@code</c>...) are Weave's; the other directives are the
    /// language's (<see cref="ViewSyntax.Directives"/>: <c>@import</c>, <c>@attribute</c>... for Antril), handed to its pack
    /// as they are written. An <c>@word</c> at the start of a line that is neither is an error (an @ in text is <c>@@</c>).
    /// A tag with a capital letter is a component.
    /// </summary>
    public sealed class ViewParser
    {
        /// <summary>The directives of every view, whatever its language: what Weave itself does with the file.</summary>
        public static IReadOnlyList<ViewDirective> Own { get; } =
        [
            new("language", "The language of the code in braces (a language pack's id)", "@language antril"),
            new("namespace", "The namespace of the component's class", "@namespace App.Widgets"),
            new("code", "The class's members, in the file's language (at the top or the bottom, as many as needed)", "@code { ... }"),
            new("prelude", "Code in the file's language before the class (outside it)", "@prelude { ... }"),
            new("style", "The component's CSS", "@style { ... }"),
            new("nowarn", "The warnings about its HTML this file does not want (all their codes, in one line or several)", "@nowarn WV0103"),
            new("page", "The page's route (for the router; accepted, not used yet)", "@page \"/\""),
        ];

        /// <summary>The blocks of markup: Weave's, anywhere in it.</summary>
        public static IReadOnlyList<ViewDirective> Blocks { get; } =
        [
            new("if", "Markup drawn while a condition holds: `@if {cond} { ... } else if {cond} { ... } else { ... }` (or `@if (cond)`)", "@if {Count > 0} { <p>{Count}</p> }"),
            new("each", "Markup for each item of a collection", "@each item, i in {Items} key={item.Id} { <li>{item.Name}</li> }"),
            new("html", "A value written as HTML (not as text)", "@html {Markdown}"),
        ];

        private static readonly HashSet<string> BlockWords = ["if", "each", "html", "switch"];

        private readonly string text;
        private readonly ViewSyntax syntax;
        private readonly ViewDocument document;
        private readonly List<JsonObject> scopes = [];
        private int pos;

        /// <summary>The elements open here, outermost first; <see cref="BlockMark"/> for a block, whose braces hold what is in it.</summary>
        private readonly List<string> open = [];
        private const string BlockMark = "{";

        /// <summary>How many of <see cref="open"/> stay open: fewer than there are, when a tag just read ended several.</summary>
        private int staying = int.MaxValue;

        /// <summary>Whether a <c>p</c> was just ended by the tag that opens after it (its <c>&lt;/p&gt;</c> may still come).</summary>
        private bool endedParagraph;

        /// <summary>The element being read, and the last one read whole.</summary>
        private MarkupElement? current, last;

        /// <summary>Inside a <c>title</c>: only text, code and blocks.</summary>
        private bool textOnly;

        /// <summary>How many <c>svg</c> and <c>math</c> are open here.</summary>
        private int foreign;

        private ViewParser(string text, string path, ViewSyntax syntax)
        {
            this.text = text;
            this.syntax = syntax;
            document = new ViewDocument { Path = path, Text = text, ClassName = System.IO.Path.GetFileNameWithoutExtension(path) };
        }

        public static ViewDocument Parse(string text, string path, ViewSyntax? syntax = null)
        {
            var parser = new ViewParser(text, path, syntax ?? ViewSyntax.C);
            if (!IsName(parser.document.ClassName))
                parser.Error("WV0010", $"a view's file name is its class's name: `{parser.document.ClassName}` is not a name (letters, digits, _)", 0);
            parser.document.Template = parser.Nodes(null, top: true);
            HtmlValidator.Check(parser.document);
            return parser.document;
        }

        private static bool IsName(string name) =>
            name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_') && name.All(c => char.IsLetterOrDigit(c) || c == '_');

        private void Error(string code, string message, int at) => document.Diagnostics.Add(new ViewDiagnostic(code, message, at));

        private bool At(string s) => string.CompareOrdinal(text, pos, s, 0, s.Length) == 0;

        private char Current => pos < text.Length ? text[pos] : '\0';

        private void SkipSpace()
        {
            while (pos < text.Length && char.IsWhiteSpace(text[pos]))
                pos++;
        }

        private string Word()
        {
            int start = pos;
            while (pos < text.Length && (char.IsLetterOrDigit(text[pos]) || text[pos] == '_'))
                pos++;
            return text[start..pos];
        }

        /// <summary>Whether only spaces are between the line's start and <paramref name="at"/>.</summary>
        private bool LineStart(int at)
        {
            for (int i = at - 1; i >= 0 && text[i] != '\n'; i--)
                if (!char.IsWhiteSpace(text[i]))
                    return false;
            return true;
        }

        /// <summary>
        /// A directive's value at <see cref="pos"/> (after its name): code in braces, or the rest of its line (a final
        /// <c>;</c> left out); its text and where it starts (null when there is none).
        /// </summary>
        private (string Text, int Start)? DirectiveValue()
        {
            while (pos < text.Length && text[pos] is ' ' or '\t')
                pos++;
            if (Current == '{')
            {
                if (Braced("its code") is not var (code, at))
                    return null;
                return code.Trim().Length == 0 ? null : (code, at);
            }
            int end = text.IndexOf('\n', pos);
            if (end < 0)
                end = text.Length;
            string rest = text[pos..end].TrimEnd();
            int start = pos;
            pos = end;
            if (rest.EndsWith(';'))
                rest = rest[..^1].TrimEnd();
            return rest.Length == 0 ? null : (rest, start);
        }

        /// <summary>Past a directive that is not there: its value (code in braces, or its line).</summary>
        private void SkipDirective()
        {
            int errors = document.Diagnostics.Count;
            DirectiveValue();
            document.Diagnostics.RemoveRange(errors, document.Diagnostics.Count - errors);
        }

        /// <summary>
        /// A directive of the language (<c>@import System.Text</c>, <c>@attribute [Obsolete]</c>): its text goes to the
        /// pack as it is, which writes it in its syntax.
        /// </summary>
        private void LanguageDirective(string word, int start)
        {
            if (DirectiveValue() is not var (value, at))
            {
                var example = syntax.Directive(word)?.Example;
                Error("WV0008", $"`@{word}` is followed by what it says{(example is null ? "" : $": `{example}`")}", start);
                return;
            }
            document.Directives.Add((word, value, at));
            // What packs before the language's directives were given.
            if (word == "using")
                document.Imports.Add((value, at));
            else if (word == "inherits")
                document.Inherits = (value, at);
        }

        // ── Code in braces ─────────────────────────────

        /// <summary>
        /// The <c>}</c> that closes the <c>{</c> at <paramref name="open"/> (brackets balanced; strings and comments skipped),
        /// or -1.
        /// </summary>
        private int Closing(int open)
        {
            var expected = new Stack<char>();
            for (int i = open; i < text.Length; i++)
            {
                if (syntax.LineComment is { } line && string.CompareOrdinal(text, i, line, 0, line.Length) == 0)
                {
                    int end = text.IndexOf('\n', i);
                    if (end < 0)
                        return -1;
                    i = end;
                    continue;
                }
                if (syntax.BlockComment is var (blockOpen, blockClose) && string.CompareOrdinal(text, i, blockOpen, 0, blockOpen.Length) == 0)
                {
                    int end = text.IndexOf(blockClose, i + blockOpen.Length, StringComparison.Ordinal);
                    if (end < 0)
                        return -1;
                    i = end + blockClose.Length - 1;
                    continue;
                }
                if (syntax.Quotes.FirstOrDefault(q => string.CompareOrdinal(text, i, q, 0, q.Length) == 0) is { } quote)
                {
                    int j = i + quote.Length;
                    while (j < text.Length && string.CompareOrdinal(text, j, quote, 0, quote.Length) != 0)
                        j += syntax.Escape is { } escape && text[j] == escape ? 2 : 1;
                    if (j >= text.Length)
                        return -1;
                    i = j + quote.Length - 1;
                    continue;
                }
                char c = text[i];
                if (c is '{' or '(' or '[')
                    expected.Push(c == '{' ? '}' : c == '(' ? ')' : ']');
                else if (c is '}' or ')' or ']')
                {
                    if (expected.Count == 0 || expected.Pop() != c)
                        return -1;
                    if (expected.Count == 0)
                        return i;
                }
            }
            return -1;
        }

        /// <summary>
        /// The code in the braces at <see cref="pos"/> (after them when done): its text and where it starts. With
        /// <paramref name="parentheses"/>, <c>(...)</c> is taken as well (a condition: <c>@if (Count > 0)</c>).
        /// </summary>
        private (string Text, int Start)? Braced(string what, bool parentheses = false)
        {
            if (Current != '{' && !(parentheses && Current == '('))
            {
                Error("WV0002", parentheses ? $"{what} is in braces or parentheses: `{{...}}`, `(...)`" : $"{what} is in braces: `{{...}}`", pos);
                return null;
            }
            int close = Closing(pos);
            if (close < 0)
            {
                Error("WV0001", $"this `{Current}` is not closed (or its brackets, strings or comments are not)", pos);
                pos = text.Length;
                return null;
            }
            var result = (text[(pos + 1)..close], pos + 1);
            pos = close + 1;
            return result;
        }

        // ── Fragments ──────────────────────────────────

        private int Fragment(string kind, string code, int start, Action<JsonObject>? more = null)
        {
            int id = document.Fragments.Count;
            var fragment = new JsonObject { ["id"] = id, ["kind"] = kind, ["text"] = code, ["start"] = start };
            if (scopes.Count > 0)
                fragment["scopes"] = new JsonArray([.. scopes.Select(s => (JsonNode)s.DeepClone())]);
            more?.Invoke(fragment);
            document.Fragments.Add((JsonNode)fragment);
            return id;
        }

        // ── Markup ─────────────────────────────────────

        /// <summary>How many <c>pre</c> elements are open here: inside one every space is the page's.</summary>
        private int preformatted;

        /// <summary>
        /// Nodes up to <paramref name="closingTag"/>'s end tag (its name), the <c>}</c> of a block (<c>"}"</c>), or the end
        /// of the file (null).
        /// </summary>
        private JsonArray Nodes(string? closingTag, bool top = false)
        {
            var nodes = new JsonArray();
            var pending = new StringBuilder();
            int paragraph = -1; // the `p` among these nodes that a tag ended
            MarkupElement? paragraphElement = null;
            int afterParagraph = 0; // how many elements there were when it ended
            void Flush()
            {
                string written = pending.ToString();
                pending.Clear();
                // Space between lines of markup is layout, not text (in a `<pre>` it is text: its lines are the page's).
                if (written.Length > 0 && (preformatted > 0 || !(written.All(HtmlSyntax.IsSpace) && written.Contains('\n'))))
                    nodes.Add((JsonNode)new JsonObject { ["t"] = "text", ["v"] = written });
            }
            while (pos < text.Length)
            {
                if (At("{{") || At("}}") || At("@@"))
                {
                    pending.Append(text[pos]);
                    pos += 2;
                    continue;
                }
                char c = Current;
                if (c == '}')
                {
                    if (closingTag == "}")
                        break;
                    if (open.LastIndexOf(BlockMark) is >= 0 and var block && open.Skip(block + 1).All(HtmlSyntax.HasOptionalEnd))
                    {
                        // The end of a block ends what is open in it: `@each item in {Items} { <li>{item} }`.
                        Flush();
                        staying = block + 1;
                        return nodes;
                    }
                    Error("WV0005", "this `}` closes nothing (a `}` in text is written `}}`)", pos);
                    pos++;
                    continue;
                }
                if (c == '{')
                {
                    Flush();
                    if (Braced("a value") is var (code, start))
                        nodes.Add((JsonNode)new JsonObject { ["t"] = "expr", ["f"] = Fragment("expression", code, start) });
                    continue;
                }
                if (c == '&' && HtmlSyntax.Reference(text, pos, attribute: false) is var (character, length))
                {
                    pending.Append(character);
                    pos += length;
                    continue;
                }
                if (textOnly && c == '<' && !EndTag("title", pos))
                {
                    pending.Append(c);
                    pos++;
                    continue;
                }
                if (At("<!") || At("<?"))
                {
                    Flush();
                    SkipComment();
                    continue;
                }
                if (At("</"))
                {
                    Flush();
                    int start = pos;
                    pos += 2;
                    string name = TagName();
                    SkipSpace();
                    if (Current == '>')
                        pos++;
                    else
                        Error("WV0003", $"`</{name}` is not finished: `>` expected", start);
                    int floor = open.LastIndexOf(BlockMark) + 1;
                    int closes = open.LastIndexOf(name); // as written first: `Option` is a component, `option` is not
                    if (closes < floor)
                        closes = open.FindLastIndex(o => HtmlSyntax.Is(o, name));
                    if (closes >= floor)
                    {
                        // What is open inside it ends with it; what needs an end tag of its own is missing it.
                        if (open.Skip(closes + 1).LastOrDefault(o => !HtmlSyntax.HasOptionalEnd(o)) is { } unclosed)
                            Error("WV0003", $"`</{name}>` where `</{unclosed}>` was expected", start);
                        staying = closes;
                        return nodes;
                    }
                    if (HtmlSyntax.Is(name, "p") && paragraph >= 0)
                    {
                        // `<p>a <div>b</div> c</p>`: what came after the tag that ended the `p` was written inside it, and
                        // is drawn there (HTML would leave it outside, and an empty `p` here).
                        var holder = nodes[paragraph]!.AsObject();
                        if (holder["kids"] is not JsonArray inside)
                            holder["kids"] = inside = [];
                        while (nodes.Count > paragraph + 1)
                        {
                            var moved = nodes[paragraph + 1];
                            nodes.RemoveAt(paragraph + 1);
                            inside.Add(moved);
                        }
                        foreach (var element in document.Elements.Skip(afterParagraph).Where(e => e.Parent == paragraphElement!.Parent))
                            element.Parent = paragraphElement;
                        paragraph = -1;
                        continue;
                    }
                    Error("WV0003", HtmlSyntax.IsVoid(name) ? $"`<{name}>` has no content: it takes no `</{name}>`"
                        : closingTag is null || closingTag == "}" || HtmlSyntax.HasOptionalEnd(closingTag)
                        ? $"`</{name}>` closes no element"
                        : $"`</{name}>` where `</{closingTag}>` was expected", start);
                    continue;
                }
                if (c == '<' && pos + 1 < text.Length && char.IsLetter(text[pos + 1]))
                {
                    Flush();
                    int ended = EndedBy(PeekTag());
                    if (ended < open.Count)
                    {
                        endedParagraph = ended == open.Count - 1 && HtmlSyntax.Is(open[ended], "p");
                        staying = ended;
                        return nodes;
                    }
                    endedParagraph = false;
                    nodes.Add((JsonNode)Element());
                    if (staying < open.Count)
                        return nodes;
                    staying = int.MaxValue;
                    if (endedParagraph && paragraph < 0)
                    {
                        paragraph = nodes.Count - 1;
                        paragraphElement = last;
                        afterParagraph = document.Elements.Count;
                    }
                    endedParagraph = false;
                    continue;
                }
                if (c == '@' && pos + 1 < text.Length && char.IsLetter(text[pos + 1]))
                {
                    int start = pos;
                    pos++;
                    string word = Word();
                    bool own = Own.Any(d => d.Name == word);
                    bool language = !own && syntax.Directive(word) is not null;
                    if (BlockWords.Contains(word) || top && (own || language))
                    {
                        Flush();
                        if (language)
                            LanguageDirective(word, start);
                        else if (Directive(word, start, top) is { } node)
                            nodes.Add((JsonNode)node);
                        continue;
                    }
                    if (LineStart(start))
                    {
                        // At the start of a line an @word is a directive: one that is not there is said, not drawn.
                        Flush();
                        if (own || language)
                            Error("WV0012", $"`@{word}` goes at the top level of the file, outside elements and blocks", start);
                        else
                            Error("WV0012", $"`@{word}` is not a directive of {(syntax.Language is { } name ? name + "'s views" : "this view's language")}: "
                                + $"the directives are {string.Join(", ", Own.Concat(syntax.Directives).Select(d => "@" + d.Name))}"
                                + " and the blocks @if, @each and @html (an @ in text is written @@)", start);
                        SkipDirective();
                        continue;
                    }
                    pending.Append(text, start, pos - start);
                    continue;
                }
                pending.Append(c);
                pos++;
            }
            Flush();
            if (closingTag == "}" && pos >= text.Length)
                Error("WV0004", "this block is not closed: `}` expected", text.Length);
            else if (closingTag is not null && closingTag != "}" && pos >= text.Length && !HtmlSyntax.HasOptionalEnd(closingTag))
                Error("WV0003", $"`<{closingTag}>` is not closed: `</{closingTag}>` expected", text.Length);
            if (closingTag == "}" && pos < text.Length)
                pos++;
            return nodes;
        }

        /// <summary>The name of the tag at <see cref="pos"/> (a <c>&lt;</c>), which stays there.</summary>
        private string PeekTag()
        {
            int start = pos++;
            string tag = TagName();
            pos = start;
            return tag;
        }

        /// <summary>
        /// How many open elements stay open when the tag <paramref name="next"/> opens: a <c>li</c> ends the <c>li</c> before
        /// it (and a <c>p</c> open in that one), a <c>tr</c> the cell and the row. Only elements that may leave their end tag
        /// out, in the same block, component or element that cannot.
        /// </summary>
        private int EndedBy(string next)
        {
            int stay = open.Count;
            if (foreign > 0 || char.IsUpper(next[0]))
                return stay;
            for (int i = open.Count - 1; i >= 0 && HtmlSyntax.HasOptionalEnd(open[i]); i--)
            {
                if (HtmlSyntax.Ends(open[i], next))
                    stay = i;
            }
            return stay;
        }

        /// <summary>Whether the end tag of <paramref name="tag"/> is at <paramref name="at"/> (<c>&lt;/scripts</c> is not <c>script</c>'s).</summary>
        private bool EndTag(string tag, int at)
        {
            int end = at + 2 + tag.Length;
            return end <= text.Length && text[at] == '<' && text[at + 1] == '/' && string.Compare(text, at + 2, tag, 0, tag.Length, StringComparison.OrdinalIgnoreCase) == 0
                && (end == text.Length || HtmlSyntax.IsSpace(text[end]) || text[end] is '>' or '/');
        }

        /// <summary>Past a comment, a <c>&lt;!DOCTYPE&gt;</c> (the server writes the page's) or another declaration: none is drawn.</summary>
        private void SkipComment()
        {
            int start = pos, end;
            if (!At("<!--"))
                end = text.IndexOf('>', pos);
            else
            {
                // `<!-->` is a whole comment, and `--!>` ends one too.
                end = text.IndexOf("-->", pos + 2, StringComparison.Ordinal);
                int other = text.IndexOf("--!>", pos + 4, StringComparison.Ordinal);
                end = other >= 0 && (end < 0 || other < end) ? other + 3 : end < 0 ? -1 : end + 2;
            }
            if (end < 0)
                Error("WV0013", At("<!--") ? "this comment is not closed: `-->` expected" : $"`{text[pos..(pos + 2)]}` is not finished: `>` expected (a `<` in text is written `&lt;`)", start);
            pos = end < 0 ? text.Length : end + 1;
        }

        private string TagName()
        {
            int start = pos;
            while (pos < text.Length && (char.IsLetterOrDigit(text[pos]) || text[pos] is '-' or '_' or '.' or ':'))
                pos++;
            return text[start..pos];
        }

        /// <summary>A markup block: <c>{ nodes }</c>.</summary>
        private JsonArray Block(string what)
        {
            SkipSpace();
            if (Current != '{')
            {
                Error("WV0002", $"{what} is followed by its markup in braces: `{{ <p>...</p> }}`", pos);
                return [];
            }
            pos++;
            open.Add(BlockMark);
            var nodes = Nodes("}");
            Close();
            return nodes;
        }

        /// <summary>The innermost open element (or block) is done.</summary>
        private void Close()
        {
            open.RemoveAt(open.Count - 1);
            if (staying >= open.Count)
                staying = int.MaxValue;
        }

        private JsonObject? Directive(string word, int start, bool top)
        {
            switch (word)
            {
                case "if":
                {
                    var branches = new JsonArray();
                    SkipSpace();
                    if (Braced("`@if`'s condition", parentheses: true) is not var (condition, at))
                        return null;
                    int id = Fragment("expression", condition, at);
                    branches.Add((JsonNode)new JsonObject { ["f"] = id, ["kids"] = Block("`@if {...}`") });
                    while (true)
                    {
                        int before = pos;
                        SkipSpace();
                        if (!At("else") || pos + 4 < text.Length && (char.IsLetterOrDigit(text[pos + 4]) || text[pos + 4] == '_'))
                        {
                            pos = before;
                            break;
                        }
                        pos += 4;
                        SkipSpace();
                        if (At("if") && !(pos + 2 < text.Length && char.IsLetterOrDigit(text[pos + 2])))
                        {
                            pos += 2;
                            SkipSpace();
                            if (Braced("`else if`'s condition", parentheses: true) is not var (other, otherAt))
                                return null;
                            int otherId = Fragment("expression", other, otherAt);
                            branches.Add((JsonNode)new JsonObject { ["f"] = otherId, ["kids"] = Block("`else if {...}`") });
                            continue;
                        }
                        branches.Add((JsonNode)new JsonObject { ["f"] = -1, ["kids"] = Block("`else`") });
                        break;
                    }
                    return new JsonObject { ["t"] = "if", ["branches"] = branches };
                }
                case "each":
                {
                    // `@each item in {Items} key={item.Id} { ... }`, `@each item, i in {Items} { ... }`.
                    SkipSpace();
                    int itemStart = pos;
                    string item = Word();
                    int indexStart = -1;
                    string? index = null;
                    SkipSpace();
                    if (Current == ',')
                    {
                        pos++;
                        SkipSpace();
                        indexStart = pos;
                        index = Word();
                        SkipSpace();
                    }
                    if (item.Length == 0 || index is { Length: 0 } || !At("in"))
                    {
                        Error("WV0006", "`@each` names its item (and index) and what it goes over: `@each item in {Items} { ... }`, `@each item, i in {Items} { ... }`", start);
                        return null;
                    }
                    pos += 2;
                    SkipSpace();
                    if (Braced("what `@each` goes over", parentheses: true) is not var (collection, collectionAt))
                        return null;
                    int items = Fragment("items", collection, collectionAt);
                    var scope = new JsonObject
                    {
                        ["item"] = item, ["itemStart"] = itemStart,
                        ["collection"] = collection, ["collectionStart"] = collectionAt,
                    };
                    if (index is not null)
                    {
                        scope["index"] = index;
                        scope["indexStart"] = indexStart;
                    }
                    scopes.Add(scope);
                    int key = -1;
                    SkipSpace();
                    if (At("key"))
                    {
                        pos += 3;
                        SkipSpace();
                        if (Current == '=')
                            pos++;
                        SkipSpace();
                        if (Braced("`key`") is var (keyCode, keyAt))
                            key = Fragment("expression", keyCode, keyAt);
                    }
                    var kids = Block("`@each ... in {...}`");
                    scopes.RemoveAt(scopes.Count - 1);
                    return new JsonObject { ["t"] = "each", ["f"] = items, ["key"] = key, ["kids"] = kids };
                }
                case "html":
                {
                    SkipSpace();
                    if (Braced("`@html`'s value", parentheses: true) is not var (code, at))
                        return null;
                    document.WritesHtml = true;
                    return new JsonObject { ["t"] = "html", ["f"] = Fragment("expression", code, at) };
                }
                case "switch":
                    Error("WV0007", "`@switch` is not there yet: use `@if {...} { } else if {...} { }`", start);
                    return null;
                case "language" or "namespace" or "page":
                {
                    if (DirectiveValue() is not var (value, at))
                    {
                        Error("WV0008", $"`@{word}` names something: `@{word} {(word == "language" ? "antril" : word == "page" ? "\"/path\"" : "Name")}`", start);
                        return null;
                    }
                    if (word == "language")
                        document.Language = value;
                    else if (word == "namespace")
                    {
                        document.Namespace = value;
                        document.NamespaceStart = at;
                    }
                    return null;
                }
                case "nowarn":
                {
                    string[] codes = DirectiveValue()?.Text.Split([' ', ',', '\t'], StringSplitOptions.RemoveEmptyEntries) ?? [];
                    if (codes.Length == 0 || codes.Any(c => !HtmlValidator.Codes.Contains(c, StringComparer.OrdinalIgnoreCase)))
                        Error("WV0008", $"`@nowarn` names the warnings to silence: `@nowarn WV0103` (there are {HtmlValidator.Codes[0]} to {HtmlValidator.Codes[^1]})", start);
                    document.Silenced.UnionWith(codes);
                    return null;
                }
                case "code" or "prelude":
                {
                    SkipSpace();
                    if (Braced($"`@{word}`'s code") is not var (code, at))
                        return null;
                    (word == "code" ? document.Code : document.Prelude).Add((code, at));
                    return null;
                }
                case "style":
                {
                    SkipSpace();
                    if (Braced("`@style`'s rules") is not var (css, _))
                        return null;
                    return new JsonObject { ["t"] = "el", ["v"] = "style", ["kids"] = new JsonArray(new JsonObject { ["t"] = "text", ["v"] = css }) };
                }
            }
            return null;
        }

        /// <summary>An element or a component, at its <c>&lt;</c>.</summary>
        private JsonObject Element()
        {
            int start = pos;
            pos++;
            int tagStart = pos;
            string tag = TagName();
            var outer = current;
            var element = new MarkupElement(tag, tagStart) { Parent = outer };
            document.Elements.Add(element);
            current = element;
            var node = Element(start, tagStart, tag);
            current = outer;
            last = element;
            return node;
        }

        private JsonObject Element(int start, int tagStart, string tag)
        {
            bool component = char.IsUpper(tag[0]);
            var attrs = new JsonArray();
            var props = new JsonArray();
            var events = new JsonArray();
            int create = component ? Fragment("create", tag, tagStart, f => f["tag"] = tag) : -1;
            bool closed = false;
            while (true)
            {
                SkipSpace();
                if (pos >= text.Length)
                {
                    Error("WV0003", $"`<{tag}` is not finished: `>` expected", start);
                    break;
                }
                if (At("/>"))
                {
                    pos += 2;
                    closed = true;
                    break;
                }
                if (Current == '>')
                {
                    pos++;
                    break;
                }
                Attribute(tag, tagStart, component, attrs, props, events);
            }
            if (tag == "slot")
            {
                if (!closed)
                {
                    open.Add(tag);
                    Nodes(tag);
                    Close();
                }
                return new JsonObject { ["t"] = "slot" };
            }
            JsonArray kids;
            if (closed || !component && HtmlSyntax.IsVoid(tag))
                kids = [];
            else if (!component && (HtmlSyntax.IsRaw(tag) || HtmlSyntax.Is(tag, "textarea")))
            {
                int end = text.IndexOf("</" + tag, pos, StringComparison.OrdinalIgnoreCase);
                while (end >= 0 && !EndTag(tag, end))
                    end = text.IndexOf("</" + tag, end + 2, StringComparison.OrdinalIgnoreCase);
                if (end < 0)
                {
                    Error("WV0003", $"`<{tag}>` is not closed: `</{tag}>` expected", start);
                    end = text.Length;
                }
                if (HtmlSyntax.DropsFirstLine(tag))
                    SkipLineBreak();
                string raw = text[pos..end];
                if (HtmlSyntax.IsEscapable(tag))
                    raw = Unescaped(raw);
                pos = end;
                if (pos < text.Length)
                {
                    pos += 2 + tag.Length;
                    SkipSpace();
                    if (Current == '>')
                        pos++;
                }
                kids = raw.Length > 0 ? [(JsonNode)new JsonObject { ["t"] = "text", ["v"] = raw }] : [];
            }
            else
            {
                int pre = HtmlSyntax.Is(tag, "pre") ? 1 : 0, other = !component && HtmlSyntax.IsForeign(tag) ? 1 : 0;
                bool title = !component && foreign == 0 && HtmlSyntax.Is(tag, "title");
                if (!component && HtmlSyntax.DropsFirstLine(tag))
                    SkipLineBreak();
                preformatted += pre;
                foreign += other;
                textOnly = title;
                open.Add(tag);
                kids = Nodes(tag);
                Close();
                textOnly = false;
                foreign -= other;
                preformatted -= pre;
            }
            if (component)
                return new JsonObject { ["t"] = "comp", ["f"] = create, ["props"] = props, ["events"] = events, ["kids"] = kids };
            var element = new JsonObject { ["t"] = "el", ["v"] = tag };
            if (attrs.Count > 0)
                element["attrs"] = attrs;
            if (kids.Count > 0)
                element["kids"] = kids;
            return element;
        }

        private void SkipLineBreak()
        {
            if (At("\r\n"))
                pos += 2;
            else if (Current == '\n')
                pos++;
        }

        /// <summary>
        /// A text with its character references read; in a <paramref name="literal"/> of the language (a component's
        /// property), a quote or an escape character they stand for is escaped.
        /// </summary>
        private string Unescaped(string raw, bool literal = false)
        {
            if (!raw.Contains('&'))
                return raw;
            var read = new StringBuilder();
            for (int i = 0; i < raw.Length;)
            {
                if (raw[i] == '&' && HtmlSyntax.Reference(raw, i, attribute: literal) is var (value, length))
                {
                    if (literal && syntax.Escape is { } escape && (value == "\"" || value == escape.ToString()))
                        read.Append(escape);
                    read.Append(value);
                    i += length;
                }
                else
                    read.Append(raw[i++]);
            }
            return read.ToString();
        }

        private void Attribute(string tag, int tagStart, bool component, JsonArray attrs, JsonArray props, JsonArray events)
        {
            int nameStart = pos;
            while (pos < text.Length && !char.IsWhiteSpace(text[pos]) && text[pos] is not ('=' or '>' or '/' or '"' or '\'' or '{'))
                pos++;
            string name = text[nameStart..pos];
            if (name.Length == 0)
            {
                Error("WV0009", $"`{Current}` here is not an attribute", pos);
                pos++;
                return;
            }
            SkipSpace();
            bool valued = Current == '=';
            if (valued)
            {
                pos++;
                SkipSpace();
            }
            int colon = name.IndexOf(':');
            string prefix = colon > 0 ? name[..colon] : "";
            string rest = colon > 0 ? name[(colon + 1)..] : name;

            // A value in braces (the code), or null (a text value or none: read into `parts`).
            (string Code, int At)? Code(string what)
            {
                if (!valued || Current != '{')
                {
                    Error("WV0009", $"`{name}` takes {what} in braces: `{name}={{...}}`", nameStart);
                    if (valued)
                        TextValue();
                    return null;
                }
                return Braced(what);
            }

            if (prefix == "on")
            {
                string[] parts = rest.Split('.');
                string evt = parts[0];
                if (Code("code to run") is not var (code, at))
                    return;
                int handler = Fragment("handler", code, at, f => f["event"] = component ? "component" : "dom");
                if (component)
                {
                    int emitter = Fragment("emitter", evt, nameStart + 3, f => { f["tag"] = tag; f["tagStart"] = tagStart; f["member"] = evt; });
                    events.Add((JsonNode)new JsonObject { ["e"] = emitter, ["h"] = handler });
                    return;
                }
                var attr = new JsonObject { ["k"] = "on", ["n"] = evt, ["f"] = handler };
                foreach (string modifier in parts.Skip(1))
                {
                    if (modifier is "prevent" or "stop" or "once")
                        attr[modifier] = true;
                    else
                        Error("WV0009", $"`.{modifier}`: an event's modifiers are .prevent, .stop and .once", nameStart);
                }
                attrs.Add((JsonNode)attr);
                return;
            }
            if (component)
            {
                if (prefix.Length > 0 || name == "ref")
                {
                    Error("WV0011", $"`{name}` goes on an element; a component takes its properties (`Name={{...}}`) and `on:event`", nameStart);
                    if (valued)
                        SkipValue();
                    return;
                }
                int value;
                if (valued && Current == '{')
                {
                    if (Braced("a value") is not var (code, at))
                        return;
                    value = Fragment("expression", code, at);
                }
                else if (valued && Current is '"' or '\'')
                {
                    // A text value: written as the language writes a string (its quotes).
                    int quoteStart = pos;
                    var (literal, parts) = TextValue();
                    if (parts.Count > 1 || parts.Count == 1 && parts[0]?["f"] is not null)
                    {
                        Error("WV0011", $"a component's property takes text or a value in braces: `{name}={{...}}`", nameStart);
                        return;
                    }
                    value = Fragment("expression", Unescaped(text[quoteStart..pos].Replace('\'', '"'), literal: true), quoteStart);
                }
                else
                {
                    Error("WV0011", $"`{name}` is given a value: `{name}={{...}}` or `{name}=\"text\"`", nameStart);
                    return;
                }
                int set = Fragment("set", name, nameStart, f => { f["tag"] = tag; f["tagStart"] = tagStart; f["member"] = name; });
                props.Add((JsonNode)new JsonObject { ["f"] = value, ["s"] = set });
                return;
            }
            switch (prefix)
            {
                case "class" or "style":
                {
                    if (Code("a value") is var (code, at))
                        attrs.Add((JsonNode)new JsonObject { ["k"] = prefix, ["n"] = rest, ["f"] = Fragment("expression", code, at) });
                    return;
                }
                case "bind":
                {
                    if (rest is not ("value" or "checked"))
                        Error("WV0009", $"`bind:{rest}`: an element binds `value` or `checked`", nameStart);
                    if (Code("what it binds (a field or property)") is var (code, at))
                    {
                        int read = Fragment("expression", code, at);
                        int write = Fragment("assign", code, at, f => f["coerce"] = "yes");
                        attrs.Add((JsonNode)new JsonObject { ["k"] = "bind", ["n"] = rest, ["f"] = read, ["s"] = write });
                    }
                    return;
                }
                case "":
                    break;
                default:
                    Error("WV0009", $"`{prefix}:`: an element's attributes are `on:`, `class:`, `style:` and `bind:`", nameStart);
                    if (valued)
                        SkipValue();
                    return;
            }
            if (name == "ref")
            {
                if (Code("the field it is kept in") is var (code, at))
                    attrs.Add((JsonNode)new JsonObject { ["k"] = "ref", ["f"] = Fragment("assign", code, at, f => f["coerce"] = "no") });
                return;
            }
            if (!valued)
            {
                current!.Attributes.Add(new MarkupAttribute(name, nameStart, "", nameStart, name.Length, Valued: false));
                attrs.Add((JsonNode)new JsonObject { ["k"] = "static", ["n"] = name, ["v"] = "" });
                return;
            }
            if (Current == '{')
            {
                current!.Attributes.Add(new MarkupAttribute(name, nameStart, null, pos, 1, Valued: true));
                if (Braced("a value") is var (code, at))
                    attrs.Add((JsonNode)new JsonObject { ["k"] = "attr", ["n"] = name, ["parts"] = new JsonArray(new JsonObject { ["f"] = Fragment("expression", code, at) }) });
                return;
            }
            int valueStart = pos;
            var (plain, pieces) = TextValue();
            bool computed = pieces.Any(p => p!["f"] is not null);
            current!.Attributes.Add(new MarkupAttribute(name, nameStart, computed ? null : plain, valueStart, pos - valueStart, Valued: true));
            if (pieces.All(p => p!["f"] is null))
                attrs.Add((JsonNode)new JsonObject { ["k"] = "static", ["n"] = name, ["v"] = plain });
            else
                attrs.Add((JsonNode)new JsonObject { ["k"] = "attr", ["n"] = name, ["parts"] = pieces });
        }

        /// <summary>A quoted (or bare) attribute value: its text, and its parts (text and <c>{code}</c>).</summary>
        private (string Text, JsonArray Parts) TextValue()
        {
            var parts = new JsonArray();
            var whole = new StringBuilder();
            var pending = new StringBuilder();
            char quote = Current is '"' or '\'' ? Current : '\0';
            if (quote != '\0')
                pos++;
            while (pos < text.Length)
            {
                char c = Current;
                if (quote != '\0' ? c == quote : char.IsWhiteSpace(c) || c == '>' || At("/>"))
                    break;
                if (At("{{") || At("}}"))
                {
                    pending.Append(c);
                    whole.Append(c);
                    pos += 2;
                    continue;
                }
                if (c == '{')
                {
                    if (pending.Length > 0)
                        parts.Add((JsonNode)new JsonObject { ["v"] = pending.ToString() });
                    pending.Clear();
                    if (Braced("a value") is var (code, at))
                        parts.Add((JsonNode)new JsonObject { ["f"] = Fragment("expression", code, at) });
                    continue;
                }
                if (c == '&' && HtmlSyntax.Reference(text, pos, attribute: true) is var (character, length))
                {
                    pending.Append(character);
                    whole.Append(character);
                    pos += length;
                    continue;
                }
                pending.Append(c);
                whole.Append(c);
                pos++;
            }
            if (quote != '\0')
            {
                if (pos >= text.Length)
                    Error("WV0009", $"this value is not closed: `{quote}` expected", pos);
                else
                    pos++;
            }
            if (pending.Length > 0 || parts.Count == 0)
                parts.Add((JsonNode)new JsonObject { ["v"] = pending.ToString() });
            return (whole.ToString(), parts);
        }

        private void SkipValue()
        {
            if (Current == '{')
                Braced("a value");
            else
                TextValue();
        }
    }
}
