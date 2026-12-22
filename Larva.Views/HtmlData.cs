using System.Text.Json;

namespace Larva.Views
{
    /// <summary>
    /// What Weave knows of HTML: its elements, attributes and their values, events, and ARIA, as tools/html-data
    /// generates them from WHATWG HTML, ARIA in HTML, webref, MDN's browser-compat-data and web-features (Data/html.json;
    /// Data/NOTICE says where each part comes from). Nothing of it is written by hand.
    /// </summary>
    internal sealed class HtmlData
    {
        private static readonly Lazy<HtmlData> Loaded = new(() => Parse(Resource("Larva.Views.html.json")));

        /// <summary>The data built into Larva.Views.</summary>
        public static HtmlData Default => Loaded.Value;

        /// <summary>Where the data comes from, with each source's license (Data/NOTICE).</summary>
        public static string Notice => Resource("Larva.Views.html-data.NOTICE");

        public required IReadOnlyList<HtmlSource> Sources { get; init; }
        public required IReadOnlyDictionary<string, HtmlElement> Elements { get; init; }
        public required IReadOnlyList<HtmlAttribute> Attributes { get; init; }

        /// <summary>The global attributes MDN knows, with what it says of each.</summary>
        public required IReadOnlyDictionary<string, HtmlCompat> Global { get; init; }

        /// <summary>The event handler attributes (<c>onclick</c>…) and the elements that have them (<c>*</c>: all).</summary>
        public required IReadOnlyDictionary<string, IReadOnlyList<string>> Handlers { get; init; }

        public required IReadOnlyDictionary<string, IReadOnlyList<HtmlEvent>> Events { get; init; }

        /// <summary>Each interface's parent (HTMLAnchorElement → HTMLElement → Element → Node → EventTarget).</summary>
        public required IReadOnlyDictionary<string, string> Interfaces { get; init; }

        /// <summary>The ARIA roles there are (DPub's <c>doc-</c> ones aside).</summary>
        public required IReadOnlySet<string> Roles { get; init; }

        /// <summary><c>aria-label</c> and the others.</summary>
        public required IReadOnlySet<string> AriaAttributes { get; init; }

        /// <summary>The elements of SVG and MathML, as they are written (<c>linearGradient</c>).</summary>
        public required IReadOnlySet<string> Foreign { get; init; }

        /// <summary>An element by its name (in any case), or null when HTML has none of that name.</summary>
        public HtmlElement? Element(string name) =>
            Elements.TryGetValue(name, out var element) || Elements.TryGetValue(name.ToLowerInvariant(), out element) ? element : null;

        /// <summary>The attribute <paramref name="name"/> on <paramref name="element"/>: its own, else a global one.</summary>
        public HtmlAttribute? Attribute(string element, string name)
        {
            string tag = element.ToLowerInvariant(), attribute = name.ToLowerInvariant();
            return Attributes.FirstOrDefault(a => a.Name == attribute && a.Elements.Contains(tag))
                ?? Attributes.FirstOrDefault(a => a.Name == attribute && a.Elements.Contains("*"));
        }

        /// <summary>An interface and those it inherits from, nearest first.</summary>
        public IEnumerable<string> Ancestry(string interfaceName)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (string? name = interfaceName; name is not null && seen.Add(name); name = Interfaces.GetValueOrDefault(name))
                yield return name;
        }

        private static string Resource(string name)
        {
            using var stream = typeof(HtmlData).Assembly.GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"Larva.Views was built without {name}");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        public static HtmlData Parse(string json)
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.GetProperty("format").GetInt32() != 1)
                throw new InvalidOperationException("html.json is of another format");
            return new HtmlData
            {
                Sources = root.GetProperty("sources").EnumerateArray().Select(s => new HtmlSource(
                    Text(s, "name")!, Text(s, "version"), Text(s, "license")!, Text(s, "url")!)).ToList(),
                Elements = root.GetProperty("elements").EnumerateObject().ToDictionary(e => e.Name, e => ElementOf(e.Name, e.Value), StringComparer.Ordinal),
                Attributes = root.GetProperty("attributes").EnumerateArray().Select(a => new HtmlAttribute(
                    Text(a, "name")!, Texts(a, "elements"), Text(a, "description") ?? "", ValueOf(a.GetProperty("value")))).ToList(),
                Global = root.GetProperty("global").EnumerateObject().ToDictionary(g => g.Name, g => CompatOf(g.Value), StringComparer.Ordinal),
                Handlers = root.GetProperty("handlers").EnumerateObject().ToDictionary(h => h.Name, h => Texts(h.Value, "elements"), StringComparer.Ordinal),
                Events = root.GetProperty("events").EnumerateObject().ToDictionary(e => e.Name,
                    e => (IReadOnlyList<HtmlEvent>)e.Value.EnumerateArray().Select(v => new HtmlEvent(
                        Text(v, "interface")!, Texts(v, "targets"), Flag(v, "bubbles"))).ToList(), StringComparer.Ordinal),
                Interfaces = root.GetProperty("interfaces").EnumerateObject().ToDictionary(i => i.Name, i => i.Value.GetString()!, StringComparer.Ordinal),
                Roles = Texts(root, "roles").ToHashSet(StringComparer.Ordinal),
                AriaAttributes = Texts(root, "ariaAttributes").ToHashSet(StringComparer.Ordinal),
                Foreign = Texts(root, "foreign").ToHashSet(StringComparer.OrdinalIgnoreCase),
            };
        }

        private static HtmlElement ElementOf(string name, JsonElement e) => new(
            name,
            Text(e, "description"),
            Texts(e, "categories"),
            Texts(e, "parents"),
            Texts(e, "children"),
            Texts(e, "attributes"),
            Text(e, "interface"),
            Flag(e, "empty"),
            Flag(e, "obsolete"),
            e.TryGetProperty("compat", out var compat) ? CompatOf(compat) : HtmlCompat.None,
            e.TryGetProperty("attributeCompat", out var own)
                ? own.EnumerateObject().ToDictionary(a => a.Name, a => CompatOf(a.Value), StringComparer.Ordinal)
                : new Dictionary<string, HtmlCompat>(),
            e.TryGetProperty("aria", out var aria)
                ? aria.EnumerateArray().Select(a => new HtmlAria(Text(a, "when"), Text(a, "role"),
                    a.TryGetProperty("roles", out _) ? Texts(a, "roles") : null, Flag(a, "anyRole"), Text(a, "allowed") ?? "", Text(a, "semantics"))).ToList()
                : []);

        private static HtmlValue ValueOf(JsonElement v) => new(
            Enum.Parse<HtmlValueKind>(Text(v, "kind")!, ignoreCase: true),
            Text(v, "text") ?? "",
            Texts(v, "values"),
            Flag(v, "open"),
            Flag(v, "empty"),
            v.TryGetProperty("min", out var min) ? min.GetInt32() : null,
            v.TryGetProperty("max", out var max) ? max.GetInt32() : null);

        private static HtmlCompat CompatOf(JsonElement c) => new(
            Text(c, "mdn") is { } page ? "https://developer.mozilla.org/docs/" + page : null,
            Flag(c, "deprecated"),
            Flag(c, "experimental"),
            Text(c, "baseline") switch { "high" => HtmlBaseline.Widely, "low" => HtmlBaseline.Newly, _ => HtmlBaseline.Limited },
            Text(c, "since"));

        private static string? Text(JsonElement e, string name) =>
            e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        private static IReadOnlyList<string> Texts(JsonElement e, string name) =>
            e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
                ? value.EnumerateArray().Select(v => v.GetString()!).ToList()
                : [];

        private static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
    }

    internal sealed record HtmlSource(string Name, string? Version, string License, string Url);

    /// <summary>
    /// An element: what WHATWG's index says of it, the attributes it has of its own (globals aside; obsolete ones
    /// too), and what MDN and ARIA in HTML say. <see cref="Empty"/>: it holds nothing (iframe and template too, which
    /// are not void: they have an end tag). <see cref="Obsolete"/>: no longer in HTML, only in MDN's data.
    /// </summary>
    internal sealed record HtmlElement(
        string Name,
        string? Description,
        IReadOnlyList<string> Categories,
        IReadOnlyList<string> Parents,
        IReadOnlyList<string> Children,
        IReadOnlyList<string> AttributeNames,
        string? Interface,
        bool Empty,
        bool Obsolete,
        HtmlCompat Compat,
        IReadOnlyDictionary<string, HtmlCompat> AttributeCompat,
        IReadOnlyList<HtmlAria> Aria);

    /// <summary>An attribute on some elements (<c>*</c>: every element), with WHATWG's description and its value.</summary>
    internal sealed record HtmlAttribute(string Name, IReadOnlyList<string> Elements, string Description, HtmlValue Value);

    internal enum HtmlValueKind { Enum, Tokens, Boolean, Url, Urls, Integer, Number, Idref, Idrefs, Hashref, Language, Mime, Media, Color, Text, Other }

    /// <summary>
    /// What an attribute's value may be: <see cref="Text"/> is WHATWG's wording; <see cref="Values"/> the keywords
    /// (enum, tokens); <see cref="Open"/> when other values are allowed too; <see cref="EmptyAllowed"/> when the empty
    /// string is one; <see cref="Min"/> and <see cref="Max"/> bound integers.
    /// </summary>
    internal sealed record HtmlValue(HtmlValueKind Kind, string Text, IReadOnlyList<string> Values, bool Open, bool EmptyAllowed, int? Min, int? Max);

    /// <summary>Baseline: widely available, newly available, or not yet in every major browser (or unknown).</summary>
    internal enum HtmlBaseline { Limited, Newly, Widely }

    /// <summary>What MDN's data says: its page, deprecated, experimental, Baseline and since when.</summary>
    internal sealed record HtmlCompat(string? Mdn, bool Deprecated, bool Experimental, HtmlBaseline Baseline, string? Since)
    {
        public static readonly HtmlCompat None = new(null, false, false, HtmlBaseline.Limited, null);
    }

    /// <summary>
    /// ARIA in HTML on an element (<see cref="When"/>: on which, as "with href"): its implicit role, and the roles
    /// allowed (<see cref="Roles"/>, or any with <see cref="AnyRole"/>; neither when it depends on more), in its words too
    /// (<see cref="Allowed"/>; <see cref="Semantics"/> of the implicit role, when it is not only a role).
    /// </summary>
    internal sealed record HtmlAria(string? When, string? Role, IReadOnlyList<string>? Roles, bool AnyRole, string Allowed, string? Semantics);

    internal sealed record HtmlEvent(string Interface, IReadOnlyList<string> Targets, bool Bubbles);
}
