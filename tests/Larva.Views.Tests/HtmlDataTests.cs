namespace Larva.Views.Tests;

/// <summary>
/// The HTML data built into Larva.Views (tools/html-data): it reads, it says where it comes from, and what it says of
/// well-known elements, attributes and events is what HTML says.
/// </summary>
public sealed class HtmlDataTests
{
    private static HtmlData Data => HtmlData.Default;

    [Fact]
    public void Every_source_is_named_with_its_version_and_license_and_the_notice_credits_them()
    {
        Assert.Equal(["WHATWG HTML", "ARIA in HTML", "@webref/elements", "@webref/events", "@webref/idl", "@mdn/browser-compat-data", "web-features"],
            Data.Sources.Select(s => s.Name));
        Assert.All(Data.Sources, s => Assert.False(string.IsNullOrWhiteSpace(s.Version), s.Name));
        Assert.All(Data.Sources, s => Assert.Contains(s.Name, HtmlData.Notice));
        Assert.Contains("Creative Commons Attribution 4.0", HtmlData.Notice);
    }

    [Fact]
    public void The_elements_are_HTMLs_with_their_interfaces_and_the_obsolete_ones_are_known_as_such()
    {
        var a = Data.Element("A")!;
        Assert.Equal("Hyperlink", a.Description);
        Assert.Equal("HTMLAnchorElement", a.Interface);
        Assert.Contains("href", a.AttributeNames);
        Assert.Contains("phrasing", a.Categories);
        Assert.False(a.Obsolete);

        var marquee = Data.Element("marquee")!;
        Assert.True(marquee.Obsolete);
        Assert.True(marquee.Compat.Deprecated);
        Assert.Null(Data.Element("nothing-of-html"));
        Assert.Contains("align", Data.Element("div")!.AttributeNames);
        Assert.True(Data.Element("div")!.AttributeCompat["align"].Deprecated);
    }

    [Fact]
    public void The_void_elements_of_the_syntax_hold_nothing_in_the_data()
    {
        foreach (string tag in "area base br col embed hr img input link meta source track wbr".Split(' '))
        {
            Assert.True(HtmlSyntax.IsVoid(tag), tag);
            Assert.True(Data.Element(tag)!.Empty, tag);
        }
        // Empty is the content model, not the syntax: these hold nothing and have an end tag.
        Assert.True(Data.Element("iframe")!.Empty);
        Assert.False(HtmlSyntax.IsVoid("iframe"));
    }

    [Fact]
    public void Attribute_values_are_typed_from_WHATWGs_grammar()
    {
        Assert.Equal(HtmlValueKind.Url, Data.Attribute("a", "href")!.Value.Kind);
        Assert.Equal(HtmlValueKind.Boolean, Data.Attribute("input", "disabled")!.Value.Kind);
        Assert.Equal(HtmlValueKind.Idref, Data.Attribute("label", "for")!.Value.Kind);

        var button = Data.Attribute("button", "type")!.Value;
        Assert.Equal(HtmlValueKind.Enum, button.Kind);
        Assert.Equal(["submit", "reset", "button"], button.Values);

        var input = Data.Attribute("input", "type")!.Value;
        Assert.Equal(HtmlValueKind.Enum, input.Kind);
        Assert.Contains("email", input.Values);
        Assert.Contains("datetime-local", input.Values);

        var colspan = Data.Attribute("td", "colspan")!.Value;
        Assert.Equal(HtmlValueKind.Integer, colspan.Kind);
        Assert.Equal(1, colspan.Min);

        // A date, or a year alone: not an integer.
        Assert.Equal(HtmlValueKind.Other, Data.Attribute("time", "datetime")!.Value.Kind);

        // An element's own attribute first, then the global one.
        Assert.Equal(["*"], Data.Attribute("div", "class")!.Elements);
        Assert.Equal(["*"], Data.Attribute("SPAN", "HIDDEN")!.Elements);
        Assert.Null(Data.Attribute("div", "href"));
    }

    [Fact]
    public void Baseline_and_MDN_come_with_elements_and_attributes()
    {
        var dialog = Data.Element("dialog")!.Compat;
        Assert.Equal(HtmlBaseline.Widely, dialog.Baseline);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}$", dialog.Since);
        Assert.Equal("https://developer.mozilla.org/docs/Web/HTML/Reference/Elements/dialog", dialog.Mdn);
        Assert.Equal(HtmlBaseline.Widely, Data.Element("a")!.AttributeCompat["href"].Baseline);
        Assert.True(Data.Global.ContainsKey("class"));
    }

    [Fact]
    public void Events_have_their_interfaces_and_the_interfaces_their_ancestry()
    {
        var click = Assert.Single(Data.Events["click"]);
        Assert.Equal("PointerEvent", click.Interface);
        Assert.True(click.Bubbles);
        Assert.Contains("HTMLElement", click.Targets);
        Assert.Equal(["PointerEvent", "MouseEvent", "UIEvent", "Event"], Data.Ancestry("PointerEvent"));
        Assert.Equal(["HTMLAnchorElement", "HTMLElement", "Element", "Node", "EventTarget"], Data.Ancestry("HTMLAnchorElement"));
        Assert.Equal(["*"], Data.Handlers["onclick"]);
    }

    [Fact]
    public void The_names_of_ARIA_SVG_and_MathML_are_known()
    {
        Assert.Contains("img", Data.Roles);
        Assert.Contains("tabpanel", Data.Roles);
        Assert.All(Data.Roles, role => Assert.Matches("^[a-z]+$", role));
        Assert.Contains("aria-label", Data.AriaAttributes);
        Assert.Contains("linearGradient", Data.Foreign);
        Assert.Contains("mfrac", Data.Foreign);
        Assert.All("h1 h2 h3 h4 h5 h6".Split(' '), h => Assert.Equal("heading", Data.Element(h)!.Aria.Single().Role));
    }

    [Fact]
    public void ARIA_says_the_implicit_role_and_the_roles_allowed()
    {
        var link = Data.Element("a")!.Aria.Single(r => r.When == "with href");
        Assert.Equal("link", link.Role);
        Assert.Contains("button", link.Roles!);
        Assert.Contains("doc-noteref", link.Roles!);
        Assert.True(Data.Element("a")!.Aria.Single(r => r.When == "without href").AnyRole);
        Assert.Equal("button", Data.Element("button")!.Aria.Single().Role);
        Assert.Equal([], Data.Element("input")!.Aria.Single(r => r.When == "type=hidden").Roles);
    }
}
