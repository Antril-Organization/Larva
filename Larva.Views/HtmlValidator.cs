using System.Globalization;
using System.Text.RegularExpressions;

namespace Larva.Views
{
    /// <summary>
    /// An element or a component as a view writes it: its tag, where its name is, what holds it (null at the top of the
    /// file) and the attributes HTML has (not <c>on:</c>, <c>bind:</c>, <c>ref</c>...).
    /// </summary>
    internal sealed class MarkupElement(string tag, int offset)
    {
        public string Tag { get; } = tag;
        public string Name { get; } = tag.ToLowerInvariant();
        public int Offset { get; } = offset;
        public MarkupElement? Parent { get; set; }
        public List<MarkupAttribute> Attributes { get; } = [];
        public bool Component => char.IsUpper(Tag[0]);
        public bool Custom => Tag.Contains('-');

        public MarkupAttribute? Attribute(string name) => Attributes.Find(a => HtmlSyntax.Is(a.Name, name));
    }

    /// <summary>An attribute: its value when it is text (null: some of it is code), and where each is.</summary>
    internal sealed record MarkupAttribute(string Name, int Offset, string? Value, int ValueOffset, int ValueLength, bool Valued);

    /// <summary>
    /// What a view's HTML has that HTML does not (<see cref="HtmlData"/>), as warnings: the page is drawn all the same.
    /// It says only what the file shows: nothing of a value written in code, of what a component holds or is held by, nor
    /// of the inside of SVG and MathML.
    /// </summary>
    internal sealed partial class HtmlValidator
    {
        private const string UnknownElement = "WV0101", UnknownAttribute = "WV0102", BadValue = "WV0103", Obsolete = "WV0104",
            Misplaced = "WV0105", Aria = "WV0106", NoSuchId = "WV0107";

        /// <summary>The warnings there are, what <c>@nowarn</c> may name.</summary>
        public static readonly string[] Codes = [UnknownElement, UnknownAttribute, BadValue, Obsolete, Misplaced, Aria, NoSuchId];

        /// <summary>RDFa's attributes (HTML+RDFa; <c>meta property="og:title"</c>), which HTML's own index leaves out.</summary>
        private static readonly HashSet<string> Rdfa = ["about", "content", "datatype", "inlist", "prefix", "property", "rel", "resource", "rev", "typeof", "vocab"];

        private readonly ViewDocument document;
        private readonly HtmlData data = HtmlData.Default;

        private HtmlValidator(ViewDocument document) => this.document = document;

        public static void Check(ViewDocument document)
        {
            if (document.Elements.Count == 0)
                return;
            var validator = new HtmlValidator(document);
            // With an element not closed, what holds what is a guess.
            bool nested = !document.HasErrors;
            foreach (var element in document.Elements)
            {
                if (element.Component || IsForeign(element))
                    continue;
                validator.Element(element);
                if (nested)
                    validator.Place(element);
            }
            if (nested)
                validator.Ids();
            // In the order of the file, after its errors.
            var found = document.Diagnostics.Where(d => d.Warning).OrderBy(d => d.Offset).ToList();
            document.Diagnostics.RemoveAll(d => d.Warning);
            document.Diagnostics.AddRange(found);
        }

        private void Warn(string code, string message, int at, int length)
        {
            if (!document.Silenced.Contains(code))
                document.Diagnostics.Add(new ViewDiagnostic(code, message, at, Math.Max(length, 1), Warning: true));
        }

        /// <summary>Inside an <c>svg</c> or a <c>math</c> (what a <c>foreignObject</c> holds is HTML again).</summary>
        private static bool IsForeign(MarkupElement element)
        {
            for (var parent = element.Parent; parent is not null; parent = parent.Parent)
            {
                if (parent.Name is "foreignobject" or "annotation-xml")
                    return false;
                if (HtmlSyntax.IsForeign(parent.Tag))
                    return true;
            }
            return false;
        }

        // ── The element and its attributes ─────────────

        private void Element(MarkupElement element)
        {
            if (element.Custom)
                return; // a custom element, with attributes of its own
            if (data.Element(element.Name) is not { } known)
            {
                // A piece of an SVG in a file of its own: its `svg` is in another.
                if (!data.Foreign.Contains(element.Tag))
                    Warn(UnknownElement, $"HTML has no element `<{element.Tag}>`{Suggestion(element.Name, data.Elements.Values.Where(e => !e.Obsolete).Select(e => e.Name), "<", ">")}"
                        + " (a component starts with a capital letter; a custom element has a hyphen)", element.Offset, element.Tag.Length);
                return;
            }
            if (known.Obsolete && known.Compat.Deprecated)
                Warn(Obsolete, $"`<{element.Tag}>` is obsolete: HTML no longer has it", element.Offset, element.Tag.Length);
            if (known.Obsolete || HtmlSyntax.IsForeign(element.Tag))
                return; // no list of its attributes
            foreach (var attribute in element.Attributes)
                Attribute(element, known, attribute);
        }

        private void Attribute(MarkupElement element, HtmlElement known, MarkupAttribute attribute)
        {
            string name = attribute.Name.ToLowerInvariant();
            if (name.StartsWith("data-", StringComparison.Ordinal) || name == "xmlns")
                return;
            if (name.StartsWith("aria-", StringComparison.Ordinal))
            {
                if (!data.AriaAttributes.Contains(name))
                    Warn(Aria, $"ARIA has no attribute `{attribute.Name}`{Suggestion(name, data.AriaAttributes)}", attribute.Offset, name.Length);
                return;
            }
            if (name == "role")
            {
                Role(element, known, attribute);
                return;
            }
            if (data.Attribute(known.Name, name) is { } definition)
            {
                if (attribute.Value is { } value && Wrong(definition.Value, name, value) is { } wrong)
                    Warn(BadValue, $"`{attribute.Name}` of `<{element.Tag}>` {wrong}", attribute.ValueOffset, attribute.ValueLength);
                return;
            }
            if (Rdfa.Contains(name) || data.Handlers.TryGetValue(name, out var holders) && (holders.Contains("*") || holders.Contains(known.Name)))
                return;
            bool own = known.AttributeNames.Contains(name);
            if (own || data.Global.ContainsKey(name))
            {
                if ((own ? known.AttributeCompat.GetValueOrDefault(name) : data.Global[name]) is { Deprecated: true })
                    Warn(Obsolete, $"`{attribute.Name}` of `<{element.Tag}>` is obsolete: HTML no longer has it", attribute.Offset, name.Length);
                return;
            }
            string bare = name.TrimStart('@', '(').TrimEnd(')');
            string hint = bare != name && data.Events.ContainsKey(bare) ? $": an event is `on:{bare}={{...}}`"
                : Suggestion(name, known.AttributeNames.Concat(data.Attributes.Where(a => a.Elements.Contains("*")).Select(a => a.Name)));
            Warn(UnknownAttribute, $"`<{element.Tag}>` has no attribute `{attribute.Name}`{hint} (one of your own is `data-...`)", attribute.Offset, name.Length);
        }

        // ── Values ─────────────────────────────────────

        /// <summary>What is wrong with an attribute's text, or null.</summary>
        private static string? Wrong(HtmlValue value, string name, string text)
        {
            string trimmed = text.Trim(' ', '\t', '\n', '\f', '\r');
            switch (value.Kind)
            {
                case HtmlValueKind.Enum:
                    if (value.Open || text.Length == 0 && value.EmptyAllowed || value.Values.Contains(text, StringComparer.OrdinalIgnoreCase))
                        return null;
                    return $"is {Listed(value.Values)}{(value.EmptyAllowed ? " (or empty)" : "")}, not {Quoted(text)}";
                case HtmlValueKind.Tokens when value.Values.Count > 0:
                    return Words(text).FirstOrDefault(w => !value.Values.Contains(w, StringComparer.OrdinalIgnoreCase)) is { } other
                        ? $"has no {Quoted(other)}{Suggestion(other, value.Values)}" : null;
                case HtmlValueKind.Boolean:
                    if (text.Length == 0 || HtmlSyntax.Is(text, name))
                        return null;
                    return $"is on by being there, whatever it says: write `{name}` alone, or `{name}={{condition}}`, not {Quoted(text)}";
                case HtmlValueKind.Integer:
                    if (!Integer().IsMatch(trimmed))
                        return $"is a whole number, not {Quoted(text)}";
                    if (!int.TryParse(trimmed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int number))
                        return null;
                    return number < value.Min ? $"is {value.Min} or more, not {number}" : number > value.Max ? $"is {value.Max} or less, not {number}" : null;
                case HtmlValueKind.Number:
                    return value.Open && HtmlSyntax.Is(trimmed, "any") || Number().IsMatch(trimmed) ? null : $"is a number, not {Quoted(text)}";
                case HtmlValueKind.Url:
                    if (trimmed.Length == 0)
                        return value.Text.Contains("non-empty", StringComparison.Ordinal) ? "is a URL, and is empty" : null;
                    // Scripts and data are written as they are; a browser escapes nothing in them.
                    return trimmed.Any(HtmlSyntax.IsSpace) && !Verbatim().IsMatch(trimmed) ? "is a URL, and has a space in it (written `%20`)" : null;
                case HtmlValueKind.Idref:
                    return text.Length == 0 ? "is the `id` of an element, and is empty" : text.Any(HtmlSyntax.IsSpace) ? $"is the `id` of one element, not {Quoted(text)}" : null;
                case HtmlValueKind.Hashref:
                    return text.StartsWith('#') && text.Length > 1 ? null : $"is `#` and a name, not {Quoted(text)}";
                case HtmlValueKind.Language:
                    return text.Length == 0 && value.EmptyAllowed || Language().IsMatch(text) ? null : $"is a language (`en`, `es-AR`), not {Quoted(text)}";
                case HtmlValueKind.Mime:
                    return Mime().IsMatch(trimmed) ? null : $"is a type as `text/css`, not {Quoted(text)}";
                default:
                    return null;
            }
        }

        [GeneratedRegex(@"^-?[0-9]+$")]
        private static partial Regex Integer();

        [GeneratedRegex(@"^-?([0-9]+(\.[0-9]+)?|\.[0-9]+)([eE][+-]?[0-9]+)?$")]
        private static partial Regex Number();

        [GeneratedRegex(@"^(javascript|data):", RegexOptions.IgnoreCase)]
        private static partial Regex Verbatim();

        [GeneratedRegex(@"^[A-Za-z]{1,8}(-[A-Za-z0-9]{1,8})*$")]
        private static partial Regex Language();

        [GeneratedRegex(@"^[^\s/;]+/[^\s/;]+\s*(;.*)?$", RegexOptions.Singleline)]
        private static partial Regex Mime();

        // ── What goes inside what ──────────────────────

        /// <summary>The kinds of content WHATWG names in an element's list (the other words are elements).</summary>
        private static readonly HashSet<string> Kinds = ["flow", "heading", "metadata", "phrasing", "script-supporting"];

        /// <summary>Interactive only with some attribute (<c>controls</c>, <c>usemap</c>).</summary>
        private static readonly HashSet<string> Conditional = ["audio", "img", "object", "video"];

        private void Place(MarkupElement element)
        {
            if (element.Custom || data.Element(element.Name) is not { Obsolete: false } child)
                return;
            if (Holder(element) is { } holder && Forbids(holder, child) is { } model)
            {
                Warn(Misplaced, $"`<{element.Tag}>` does not go inside `<{model.Name}>`, which holds {Content(model)}", element.Offset, element.Tag.Length);
                return;
            }
            // What no element's list says: a link holds no other, nor a button or a form (WHATWG HTML, each one's content model).
            bool interactive = child.Categories.Contains("interactive") && !Conditional.Contains(child.Name)
                && (child.Name != "a" || element.Attribute("href") is not null)
                && (child.Name != "input" || element.Attribute("type") is not { Value: null } and not { Value: "hidden" });
            for (var outer = Holder(element); outer is not null; outer = Holder(outer))
            {
                bool same = outer.Name == element.Name && element.Name is "a" or "form";
                bool clicked = interactive && (outer.Name == "button" || outer.Name == "a" && outer.Attribute("href") is not null);
                if (same || clicked)
                {
                    Warn(Misplaced, $"`<{element.Tag}>` does not go inside `<{outer.Tag}>`{(outer.Name == "form" ? ", another form" : ": both answer to a click")}", element.Offset, element.Tag.Length);
                    return;
                }
            }
        }

        /// <summary>The HTML element that holds this one, or null when the file does not say (a component, a <c>template</c>, the top).</summary>
        private MarkupElement? Holder(MarkupElement element) =>
            element.Parent is { Component: false, Custom: false, Name: not "template" } parent && data.Element(parent.Name) is { Obsolete: false }
                && !HtmlSyntax.IsForeign(parent.Tag) ? parent : null;

        /// <summary>
        /// The element whose content <paramref name="child"/> is not (<paramref name="holder"/>, or the one around it when it
        /// holds what that one does: a link in a paragraph), or null when it goes there, or the data does not say.
        /// </summary>
        private HtmlElement? Forbids(MarkupElement holder, HtmlElement child)
        {
            var parent = data.Element(holder.Name)!;
            if (parent.Children.Count == 0 || child.Parents.Contains(parent.Name))
                return null;
            bool transparent = false;
            foreach (string item in parent.Children)
            {
                if (item == "transparent")
                {
                    transparent = true;
                    continue;
                }
                string[] words = item.Split(' ');
                if (words[0] is "varies" or "per" or "script,")
                    return null;
                if (words.Contains(child.Name) || Kinds.Contains(words[0]) && (child.Categories.Contains(words[0]) || child.Parents.Contains(words[0])))
                    return null;
            }
            if (!transparent)
                return parent;
            return Holder(holder) is { } outer ? Forbids(outer, child) : null;
        }

        private static string Content(HtmlElement element)
        {
            if (element.Empty)
                return "nothing";
            var kinds = element.Children.Where(c => c != "script-supporting elements").Select(c => c switch
            {
                "phrasing" => "text and what goes in a line of it",
                "flow" => "blocks and text",
                "text" => "text",
                "metadata content" => "what describes the page (title, meta, link...)",
                "heading content" => "headings",
                "transparent" => "what the element around it does",
                _ => $"`<{c[(c.LastIndexOf(' ') + 1)..]}>`",
            }).ToList();
            return kinds.Count == 1 ? kinds[0] : string.Join(", ", kinds.Take(kinds.Count - 1)) + " and " + kinds[^1];
        }

        // ── ARIA ───────────────────────────────────────

        private void Role(MarkupElement element, HtmlElement known, MarkupAttribute attribute)
        {
            if (attribute.Value is not { } text)
                return;
            bool Exists(string role) => data.Roles.Contains(role) || role.StartsWith("doc-", StringComparison.Ordinal) || role.StartsWith("graphics-", StringComparison.Ordinal);
            var roles = Words(text.ToLowerInvariant());
            if (roles.Find(r => !Exists(r)) is { } unknown)
            {
                Warn(Aria, $"ARIA has no role `{unknown}`{Suggestion(unknown, data.Roles)}", attribute.ValueOffset, attribute.ValueLength);
                return;
            }
            // What the element may be, by ARIA in HTML; when the file does not say which of its cases it is, any of them.
            var cases = known.Aria.Where(a => Applies(a.When, element)).ToList();
            if (roles.Count == 0 || cases.Count == 0)
                return;
            string first = roles[0];
            if (cases.Any(c => c.AnyRole || c.Roles is null || c.Role == first || c.Roles.Contains(first) || Says(c.Allowed, first) || Says(c.Semantics, first)))
                return;
            var allowed = cases.SelectMany(c => c.Roles!.Append(c.Role)).OfType<string>().Distinct().Order(StringComparer.Ordinal).ToList();
            Warn(Aria, $"`<{element.Tag}>` may not have the role `{first}`{(allowed.Count == 0 ? ": it takes none" : $" (it may be {Listed(allowed)})")}", attribute.ValueOffset, attribute.ValueLength);
        }

        private static bool Says(string? text, string role) => text is not null && Regex.IsMatch(text, $@"(?<![\w-]){Regex.Escape(role)}(?![\w-])");

        /// <summary>Whether a case of ARIA in HTML ("with href", "type=search, with no list attribute") may be this element's.</summary>
        private static bool Applies(string? when, MarkupElement element)
        {
            if (when is null)
                return true;
            if (when is "with href" or "without href")
                return element.Attribute("href") is not null == (when == "with href");
            if (!when.StartsWith("type=", StringComparison.Ordinal))
                return true;
            if (element.Attribute("type") is { Value: null })
                return true;
            bool list = element.Attribute("list") is not null;
            if (when.Contains("no list attribute", StringComparison.Ordinal) && list || when.Contains("a list attribute", StringComparison.Ordinal) && !list)
                return false;
            string type = element.Attribute("type")?.Value?.ToLowerInvariant() ?? "text";
            int end = when.IndexOf(" with", StringComparison.Ordinal);
            return when["type=".Length..(end < 0 ? when.Length : end)].Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Contains(type);
        }

        // ── Ids ────────────────────────────────────────

        /// <summary>
        /// A <c>for</c>, a <c>list</c>, an <c>aria-labelledby</c> that names no <c>id</c> of the file. The element may be in
        /// another component, so it is said only of a whole page with nothing of others in it, or when the file has an
        /// <c>id</c> written almost the same.
        /// </summary>
        private void Ids()
        {
            var written = document.Elements.SelectMany(e => e.Attributes).Where(a => HtmlSyntax.Is(a.Name, "id")).ToList();
            if (written.Exists(a => a.Value is null))
                return;
            var ids = written.Select(a => a.Value!).ToHashSet(StringComparer.Ordinal);
            bool whole = !document.WritesHtml && document.Elements.Exists(e => e.Name == "html") && !document.Elements.Exists(e => e.Component || e.Custom || e.Name == "slot");
            foreach (var element in document.Elements.Where(e => !e.Component && !e.Custom && !IsForeign(e)))
            {
                foreach (var attribute in element.Attributes.Where(a => a.Value is not null))
                {
                    string name = attribute.Name.ToLowerInvariant();
                    bool reference = name is "aria-activedescendant" or "aria-controls" or "aria-describedby" or "aria-details" or "aria-errormessage" or "aria-flowto" or "aria-labelledby" or "aria-owns"
                        || data.Attribute(element.Name, name)?.Value.Kind is HtmlValueKind.Idref or HtmlValueKind.Idrefs;
                    if (!reference)
                        continue;
                    foreach (string id in Words(attribute.Value!).Where(id => !ids.Contains(id)))
                    {
                        string near = Suggestion(id, ids);
                        if (whole || near.Length > 0)
                            Warn(NoSuchId, $"`{attribute.Name}` names `{id}`, and no element here has that `id`{near}", attribute.ValueOffset, attribute.ValueLength);
                    }
                }
            }
        }

        // ── Words ──────────────────────────────────────

        private static List<string> Words(string text) => [.. text.Split([' ', '\t', '\n', '\f', '\r'], StringSplitOptions.RemoveEmptyEntries)];

        private static string Quoted(string text) => $"\"{(text.Length > 40 ? text[..40] + "..." : text)}\"";

        private static string Listed(IReadOnlyList<string> values)
        {
            var shown = values.Take(values.Count > 9 ? 8 : 9).Select(v => $"`{v}`").ToList();
            if (values.Count > shown.Count)
                return string.Join(", ", shown) + "...";
            return shown.Count == 1 ? shown[0] : string.Join(", ", shown.Take(shown.Count - 1)) + " or " + shown[^1];
        }

        /// <summary>": is it `x`?" with the nearest name, when one is a letter or two away.</summary>
        private static string Suggestion(string word, IEnumerable<string> names, string before = "", string after = "")
        {
            int limit = word.Length < 3 ? 0 : word.Length < 6 ? 1 : 2;
            var near = names.Distinct().Select(n => (Name: n, Distance: Distance(word, n, limit))).Where(n => n.Distance <= limit)
                .OrderBy(n => n.Distance).ThenBy(n => n.Name, StringComparer.Ordinal).FirstOrDefault();
            return near.Name is null ? "" : $": is it `{before}{near.Name}{after}`?";
        }

        /// <summary>How many letters are to be written, left out, changed or swapped to get one from the other (more than <paramref name="limit"/>: too many).</summary>
        private static int Distance(string a, string b, int limit)
        {
            if (Math.Abs(a.Length - b.Length) > limit)
                return limit + 1;
            var rows = new int[a.Length + 1, b.Length + 1];
            for (int i = 0; i <= a.Length; i++)
            {
                for (int j = 0; j <= b.Length; j++)
                {
                    if (i == 0 || j == 0)
                    {
                        rows[i, j] = i + j;
                        continue;
                    }
                    int cost = char.ToLowerInvariant(a[i - 1]) == char.ToLowerInvariant(b[j - 1]) ? 0 : 1;
                    rows[i, j] = Math.Min(Math.Min(rows[i - 1, j] + 1, rows[i, j - 1] + 1), rows[i - 1, j - 1] + cost);
                    if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1])
                        rows[i, j] = Math.Min(rows[i, j], rows[i - 2, j - 2] + 1);
                }
            }
            return rows[a.Length, b.Length];
        }
    }
}
