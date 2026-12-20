using System.Globalization;
using System.Text;

namespace Larva.Views
{
    /// <summary>
    /// What HTML's syntax says of its elements and its character references (WHATWG HTML, the parsing and writing
    /// chapters): which elements have no content, which hold only text, which end without an end tag.
    /// </summary>
    internal static class HtmlSyntax
    {
        private static HashSet<string> Set(string names) => new(names.Split(' '), StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> Void = Set("area base br col embed hr img input link meta source track wbr");

        /// <summary>The elements whose end tag may be left out.</summary>
        private static readonly HashSet<string> OptionalEnd = Set("html head body p li dt dd option optgroup rb rp rt rtc caption colgroup thead tbody tfoot tr td th");

        /// <summary>The tags that end a <c>p</c> when they open right inside it.</summary>
        private static readonly HashSet<string> EndsParagraph = Set("address article aside blockquote center details dialog dir div dl fieldset figcaption figure footer form "
            + "h1 h2 h3 h4 h5 h6 header hgroup hr li dd dt listing main menu nav ol p plaintext pre search section summary table ul xmp");

        private static readonly HashSet<string> TableParts = Set("caption colgroup thead tbody tfoot tr");

        /// <summary>No content and no end tag.</summary>
        public static bool IsVoid(string tag) => Void.Contains(tag);

        /// <summary>Only text, up to its end tag: no elements, no character references (raw text).</summary>
        public static bool IsRaw(string tag) => Is(tag, "script") || Is(tag, "style");

        /// <summary>Only text and character references, up to its end tag (escapable raw text).</summary>
        public static bool IsEscapable(string tag) => Is(tag, "textarea") || Is(tag, "title");

        /// <summary>A line break right after its start tag is not part of its text.</summary>
        public static bool DropsFirstLine(string tag) => Is(tag, "pre") || Is(tag, "textarea") || Is(tag, "listing");

        /// <summary>SVG and MathML, whose elements are not HTML's (an SVG <c>title</c> holds elements).</summary>
        public static bool IsForeign(string tag) => Is(tag, "svg") || Is(tag, "math");

        /// <summary>Whether the end tag of <paramref name="tag"/> may be left out (a component's, as <c>Option</c>, may not).</summary>
        public static bool HasOptionalEnd(string tag) => !char.IsUpper(tag[0]) && OptionalEnd.Contains(tag);

        public static bool Is(string tag, string name) => tag.Equals(name, StringComparison.OrdinalIgnoreCase);

        /// <summary>Whether the tag <paramref name="next"/> opening ends the open element <paramref name="open"/>.</summary>
        public static bool Ends(string open, string next)
        {
            string tag = next.ToLowerInvariant();
            return open.ToLowerInvariant() switch
            {
                "p" => EndsParagraph.Contains(tag),
                "li" => tag == "li",
                "dt" or "dd" => tag is "dt" or "dd",
                "option" => tag is "option" or "optgroup" or "hr",
                "optgroup" => tag is "optgroup" or "hr",
                "rb" or "rt" or "rp" => tag is "rb" or "rt" or "rtc" or "rp",
                "rtc" => tag is "rb" or "rtc",
                "td" or "th" => tag is "td" or "th" || TableParts.Contains(tag),
                "tr" => TableParts.Contains(tag),
                "thead" or "tbody" or "tfoot" or "caption" => TableParts.Contains(tag) && tag != "tr" || tag == "tr" && Is(open, "caption"),
                "colgroup" => TableParts.Contains(tag),
                "head" => tag == "body",
                _ => false,
            };
        }

        /// <summary>HTML's white space (a no-break space is text).</summary>
        public static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\f' or '\r';

        // ── Character references ───────────────────────

        private static readonly Lazy<(Dictionary<string, string> Values, int Longest)> Named = new(() =>
        {
            using var stream = typeof(HtmlSyntax).Assembly.GetManifestResourceStream("Larva.Views.entities.txt")
                ?? throw new InvalidOperationException("Larva.Views was built without its entities.txt");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            while (reader.ReadLine() is { } line)
            {
                if (line.Length == 0 || line[0] == '#')
                    continue;
                string[] parts = line.Split(' ');
                values[parts[0]] = string.Concat(parts.Skip(1).Select(p => char.ConvertFromUtf32(int.Parse(p, NumberStyles.HexNumber, CultureInfo.InvariantCulture))));
            }
            return (values, values.Keys.Max(k => k.Length));
        });

        /// <summary>What 0x80-0x9F stand for in a numeric reference (they are Windows-1252's); 0: the number itself.</summary>
        private static readonly int[] Windows1252 =
        [
            0x20AC, 0, 0x201A, 0x0192, 0x201E, 0x2026, 0x2020, 0x2021, 0x02C6, 0x2030, 0x0160, 0x2039, 0x0152, 0, 0x017D, 0,
            0, 0x2018, 0x2019, 0x201C, 0x201D, 0x2022, 0x2013, 0x2014, 0x02DC, 0x2122, 0x0161, 0x203A, 0x0153, 0, 0x017E, 0x0178,
        ];

        /// <summary>
        /// The character reference at <paramref name="at"/> (an <c>&amp;</c>): the text it stands for and its length; null when
        /// it is not one (the <c>&amp;</c> is text). In an attribute, a name without its <c>;</c> before a letter, a digit or
        /// <c>=</c> is not one: <c>?a=1&amp;copy=2</c> is an address.
        /// </summary>
        public static (string Value, int Length)? Reference(string text, int at, bool attribute)
        {
            int i = at + 1;
            if (i < text.Length && text[i] == '#')
            {
                i++;
                bool hex = i < text.Length && text[i] is 'x' or 'X';
                if (hex)
                    i++;
                int digits = i, code = 0;
                while (i < text.Length && (hex ? char.IsAsciiHexDigit(text[i]) : char.IsAsciiDigit(text[i])))
                    code = Math.Min(code * (hex ? 16 : 10) + Convert.ToInt32(text[i++].ToString(), 16), 0x110000);
                if (i == digits)
                    return null;
                if (i < text.Length && text[i] == ';')
                    i++;
                if (code is >= 0x80 and <= 0x9F && Windows1252[code - 0x80] is > 0 and var mapped)
                    code = mapped;
                return (code is 0 or > 0x10FFFF or (>= 0xD800 and <= 0xDFFF) ? "\uFFFD" : char.ConvertFromUtf32(code), i - at);
            }
            if (i >= text.Length || !char.IsAsciiLetter(text[i]))
                return null;
            var (values, longest) = Named.Value;
            while (i < text.Length && i - at <= longest && char.IsAsciiLetterOrDigit(text[i]))
                i++;
            if (i < text.Length && text[i] == ';' && values.TryGetValue(text[(at + 1)..(i + 1)], out string? whole))
                return (whole, i + 1 - at);
            // The longest name read without its `;` (`&copy2026` is © and 2026).
            for (int end = i; end > at + 1; end--)
            {
                if (!values.TryGetValue(text[(at + 1)..end], out string? value))
                    continue;
                if (attribute && end < text.Length && (text[end] == '=' || char.IsAsciiLetterOrDigit(text[end])))
                    return null;
                return (value, end - at);
            }
            return null;
        }
    }
}
