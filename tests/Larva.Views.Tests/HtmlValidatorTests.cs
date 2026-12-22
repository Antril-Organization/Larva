namespace Larva.Views.Tests;

/// <summary>
/// What a view's HTML has that HTML does not, said as warnings: names, values, what is obsolete, what goes inside what,
/// ARIA and ids. They do not stop the build, a file silences them, and what the file does not show is not said.
/// </summary>
public sealed class HtmlValidatorTests
{
    /// <summary>The warnings of a view, as <c>code message</c>.</summary>
    private static string[] Warnings(string text)
    {
        var document = ViewParser.Parse(text.ReplaceLineEndings("\n"), "Card.weave");
        Assert.False(document.HasErrors, string.Join("\n", document.Messages()));
        return [.. document.Diagnostics.Select(d => $"{d.Code} {d.Message}")];
    }

    private static string Warning(string text) => Assert.Single(Warnings(text));

    private static void Clean(string text) => Assert.Equal([], Warnings(text));

    [Fact]
    public void An_unknown_element_is_said_with_the_nearest_and_is_no_error()
    {
        var document = ViewParser.Parse("<main>\n  <buton>x</buton>\n</main>", "Card.weave");
        Assert.False(document.HasErrors);
        var warning = Assert.Single(document.Diagnostics);
        Assert.Equal(("WV0101", 5, true), (warning.Code, warning.Length, warning.Warning));
        Assert.Equal("Card.weave(2,4): warning WV0101: HTML has no element `<buton>`: is it `<button>`? (a component starts with a capital letter; a custom element has a hyphen)",
            Assert.Single(document.Messages()));
    }

    [Theory]
    [InlineData("<Card Titel=\"x\"><p>a</p></Card>")] // a component
    [InlineData("<my-card shape=\"x\"><buy-now></buy-now></my-card>")] // custom elements
    [InlineData("<svg viewBox=\"0 0 1 1\" xmlns=\"http://www.w3.org/2000/svg\"><linearGradient id=\"g\" x1=\"0\"><stop offset=\"0\"/></linearGradient><path d=\"M0 0\"/></svg>")]
    [InlineData("<g><path d=\"M0 0\"/></g>")] // a piece of an SVG
    [InlineData("<math><mi>x</mi></math>")]
    public void Components_custom_elements_SVG_and_MathML_are_not_HTMLs_to_check(string view) => Clean(view);

    [Fact]
    public void What_a_foreignObject_holds_is_HTML_again() =>
        Assert.StartsWith("WV0101 HTML has no element `<dvi>`: is it `<div>`?", Warning("<svg><foreignObject><dvi>x</dvi></foreignObject></svg>"));

    [Theory]
    [InlineData("<a hreff=\"/\">x</a>", "WV0102 `<a>` has no attribute `hreff`: is it `href`?")]
    [InlineData("<div href=\"/\">x</div>", "WV0102 `<div>` has no attribute `href` (")]
    [InlineData("<img src=\"a.png\" atl={Text}>", "WV0102 `<img>` has no attribute `atl`: is it `alt`?")]
    [InlineData("<button @click={Go()}>x</button>", "WV0102 `<button>` has no attribute `@click`: an event is `on:click={...}`")]
    public void An_unknown_attribute_is_said_whatever_its_value(string view, string warning) => Assert.StartsWith(warning, Warning(view));

    [Theory]
    [InlineData("<div data-anything=\"1\" id=\"a\" class=\"b\" HIDDEN tabindex=\"-1\" itemprop=\"name\" aria-label=\"x\" onclick=\"go()\">x</div>")]
    [InlineData("<meta property=\"og:title\" content=\"x\">")]
    [InlineData("<div on:click={Go()} class:on={A} style:color={C} ref={El}><input bind:value={V}></div>")]
    [InlineData("<div popover part=\"a\">x</div>")]
    public void Global_attributes_data_RDFa_and_Weaves_own_are_known(string view) => Clean(view);

    [Theory]
    [InlineData("<button type=\"sumbit\">x</button>", "WV0103 `type` of `<button>` is `submit`, `reset` or `button`, not \"sumbit\"")]
    [InlineData("<input disabled=\"false\">", "WV0103 `disabled` of `<input>` is on by being there, whatever it says: write `disabled` alone, or `disabled={condition}`, not \"false\"")]
    [InlineData("<textarea rows=\"many\"></textarea>", "WV0103 `rows` of `<textarea>` is a whole number, not \"many\"")]
    [InlineData("<textarea rows=\"0\"></textarea>", "WV0103 `rows` of `<textarea>` is 1 or more, not 0")]
    [InlineData("<meter value=\"half\"></meter>", "WV0103 `value` of `<meter>` is a number, not \"half\"")]
    [InlineData("<a href=\"/my page\">x</a>", "WV0103 `href` of `<a>` is a URL, and has a space in it (written `%20`)")]
    [InlineData("<img src=\"\" alt=\"\">", "WV0103 `src` of `<img>` is a URL, and is empty")]
    [InlineData("<label for=\"a b\">x</label>", "WV0103 `for` of `<label>` is the `id` of one element, not \"a b\"")]
    [InlineData("<p lang=\"es_AR\">x</p>", "WV0103 `lang` of `<p>` is a language (`en`, `es-AR`), not \"es_AR\"")]
    [InlineData("<iframe src=\"/a\" sandbox=\"allow-script\"></iframe>", "WV0103 `sandbox` of `<iframe>` has no \"allow-script\": is it `allow-scripts`?")]
    public void A_value_is_checked_by_its_type(string view, string warning) => Assert.Equal(warning, Warning(view));

    [Theory]
    [InlineData("<button type={Kind}>x</button>")]
    [InlineData("<input disabled={Off} type=\"{Kind}\">")]
    [InlineData("<input type=\"EMAIL\" required=\"required\" step=\"any\" autocomplete=\"email\">")]
    [InlineData("<a href=\"javascript:void 0\">x</a>")]
    [InlineData("<a href=\"\" target=\"_blank\" hreflang=\"es-419\">x</a>")]
    [InlineData("<img src=\" /a.png \" alt=\"\" crossorigin loading=\"lazy\">")]
    [InlineData("<ol type=\"A\" start=\"-3\"><li value=\"2\">x</li></ol>")]
    [InlineData("<script type=\"application/ld+json\">{}</script>")]
    [InlineData("<p lang=\"\">x</p>")]
    public void A_right_value_or_one_in_code_is_not_said(string view) => Clean(view);

    [Theory]
    [InlineData("<center>x</center>", "WV0104 `<center>` is obsolete: HTML no longer has it")]
    [InlineData("<div align=\"center\">x</div>", "WV0104 `align` of `<div>` is obsolete: HTML no longer has it")]
    public void What_HTML_no_longer_has_is_said(string view, string warning) => Assert.Equal(warning, Warning(view));

    [Theory]
    [InlineData("<p>a <div>b</div> c</p>", "WV0105 `<div>` does not go inside `<p>`, which holds text and what goes in a line of it")]
    [InlineData("<span>@if {A} { <div>b</div> }</span>", "WV0105 `<div>` does not go inside `<span>`")]
    [InlineData("<h2><a href=\"/\"><div>b</div></a></h2>", "WV0105 `<div>` does not go inside `<h2>`")] // a link holds what is around it
    [InlineData("<ul><p>b</p></ul>", "WV0105 `<p>` does not go inside `<ul>`, which holds `<li>`")]
    [InlineData("<div><li>b</li></div>", "WV0105 `<li>` does not go inside `<div>`")]
    [InlineData("<table><td>b</td></table>", "WV0105 `<td>` does not go inside `<table>`")]
    [InlineData("<a href=\"/\"><button>b</button></a>", "WV0105 `<button>` does not go inside `<a>`: both answer to a click")]
    [InlineData("<a href=\"/\"><b><a href=\"/b\">b</a></b></a>", "WV0105 `<a>` does not go inside `<a>`: both answer to a click")]
    [InlineData("<form><div><form></form></div></form>", "WV0105 `<form>` does not go inside `<form>`, another form")]
    public void What_does_not_go_inside_an_element_is_said(string view, string warning) => Assert.StartsWith(warning, Warning(view));

    [Theory]
    [InlineData("<p>a<div>b</div>")] // the div ends the paragraph
    [InlineData("<li>x</li>")] // the list is in another component
    [InlineData("<Row><td>x</td></Row>")]
    [InlineData("<template><tr><td>x</td></tr></template>")]
    [InlineData("<a href=\"/\"><div>b</div></a>")]
    [InlineData("<ul>@each i in {Items} { <li>{i}</li> }<Item/></ul>")]
    [InlineData("<table><tr><td><p>x</p><ul><li>y</ul></table>")]
    [InlineData("<dl><div><dt>a<dd>b</div></dl>")]
    [InlineData("<fieldset><legend>a</legend><label>b <input type=\"checkbox\"></label></fieldset>")]
    [InlineData("<select><optgroup label=\"a\"><option>b</optgroup><hr></select>")]
    [InlineData("<picture><source srcset=\"a\"><img src=\"b\" alt=\"\"></picture>")]
    [InlineData("<video controls src=\"a\"><track src=\"b\"><p>c</p></video>")]
    [InlineData("<details><summary><h2>a</h2></summary><p>b</p></details>")]
    [InlineData("<html lang=\"en\"><head><title>a</title><meta charset=\"utf-8\"><link rel=\"stylesheet\" href=\"/a.css\"><script src=\"/a.js\"></script></head><body><main>b</main></body></html>")]
    public void What_goes_there_or_the_file_does_not_show_is_not_said(string view) => Clean(view);

    [Theory]
    [InlineData("<div aria-lable=\"x\">x</div>", "WV0106 ARIA has no attribute `aria-lable`: is it `aria-label`?")]
    [InlineData("<div role=\"buton\">x</div>", "WV0106 ARIA has no role `buton`: is it `button`?")]
    [InlineData("<main role=\"button\">x</main>", "WV0106 `<main>` may not have the role `button` (it may be `main`)")]
    [InlineData("<h3 role=\"link\">x</h3>", "WV0106 `<h3>` may not have the role `link` (it may be `doc-subtitle`, `heading`, `none`, `presentation` or `tab`)")]
    public void ARIA_is_checked_by_ARIA_in_HTML(string view, string warning) => Assert.Equal(warning, Warning(view));

    [Theory]
    [InlineData("<div role=\"button\" tabindex=\"0\">x</div>")]
    [InlineData("<div role=\"img\" aria-label=\"x\">x</div>")]
    [InlineData("<img src=\"a.svg\" alt=\"x\" role=\"img\">")]
    [InlineData("<nav role=\"navigation\">x</nav>")]
    [InlineData("<ul role=\"list\"><li>x</ul>")]
    [InlineData("<input type=\"checkbox\" role=\"button\" aria-pressed=\"true\">")]
    [InlineData("<input type={Kind} role=\"switch\">")]
    [InlineData("<section role=\"doc-chapter\">x</section>")]
    [InlineData("<a role={Kind} href=\"/\">x</a>")]
    public void A_role_the_element_may_have_is_not_said(string view) => Clean(view);

    [Fact]
    public void An_id_nobody_has_is_said_when_the_file_shows_it()
    {
        Assert.Equal("WV0107 `for` names `emial`, and no element here has that `id`: is it `email`?", Warning("<label for=\"emial\">a</label><input id=\"email\">"));
        Assert.StartsWith("WV0107 `for` names `other`", Warning("<html><body><label for=\"other\">a</label><input id=\"email\"></body></html>"));
        Clean("<label for=\"email\">a</label><input id=\"email\">");
        Clean("<label for=\"other\">a</label><input id=\"email\">"); // it may be in the component that holds this one
        Clean("<label for=\"emial\">a</label><input id={Name}><b id=\"email\">b</b>");
        Clean("<html><body><label for=\"other\">a</label><Field/></body></html>");
    }

    [Fact]
    public void A_file_silences_the_warnings_it_names()
    {
        const string body = "<center><div align=\"left\"><buton>x</buton></div></center>";
        Assert.Equal(["WV0104", "WV0104", "WV0101"], Warnings(body).Select(w => w[..6]));
        Assert.Equal(["WV0101"], Warnings("@nowarn WV0104\n" + body).Select(w => w[..6]));
        Clean("@nowarn wv0104, WV0101;\n" + body);
        Clean(body + "\n@nowarn WV0101\n@nowarn WV0104\n"); // anywhere in the file
        Assert.Contains("error WV0008: `@nowarn` names the warnings to silence", Assert.Single(ViewParser.Parse("@nowarn WV0003\n<p>x</p>", "Card.weave").Messages()));
        Assert.Contains("error WV0008", Assert.Single(ViewParser.Parse("@nowarn\n<p>x</p>", "Card.weave").Messages()));
    }

    [Fact]
    public void With_an_error_what_holds_what_is_not_guessed()
    {
        var document = ViewParser.Parse("<p><span><div>x</p><buton></buton>", "Card.weave");
        Assert.True(document.HasErrors);
        Assert.DoesNotContain(document.Diagnostics, d => d.Code == "WV0105");
        Assert.Contains(document.Diagnostics, d => d.Code == "WV0101");
    }
}
