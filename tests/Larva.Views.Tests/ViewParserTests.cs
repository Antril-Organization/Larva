using System.Text.Json.Nodes;

namespace Larva.Views.Tests;

/// <summary>
/// A .weave read: its markup becomes a template (what System.Web.Components draws), its code fragments numbered in it,
/// each with its kind, its text, where it is and the loops around it; what is wrong is said where it is.
/// </summary>
public sealed class ViewParserTests
{
    private static ViewDocument Read(string text, string path = "Card.weave", ViewSyntax? syntax = null)
    {
        var document = ViewParser.Parse(text.ReplaceLineEndings("\n"), path, syntax);
        return document;
    }

    private static ViewDocument ReadClean(string text, string path = "Card.weave")
    {
        var document = Read(text, path);
        Assert.True(!document.HasErrors, string.Join("\n", document.Messages()));
        return document;
    }

    private static string Template(ViewDocument document) => document.Template.ToJsonString();

    private static JsonObject Fragment(ViewDocument document, int id) => document.Fragments[id]!.AsObject();

    [Fact]
    public void The_lines_between_elements_are_text_only_in_a_pre()
    {
        var view = ReadClean("<div><pre><b>1</b>\n<b>2</b></pre>\n<p>x</p></div>");
        Assert.Equal("""[{"t":"el","v":"div","kids":[{"t":"el","v":"pre","kids":[{"t":"el","v":"b","kids":[{"t":"text","v":"1"}]},{"t":"text","v":"\n"},{"t":"el","v":"b","kids":[{"t":"text","v":"2"}]}]},{"t":"el","v":"p","kids":[{"t":"text","v":"x"}]}]}]""", Template(view));
    }

    [Fact]
    public void Text_and_values_become_nodes_and_expression_fragments()
    {
        var view = ReadClean("<h1 class=\"title\">Hola, {Name}!</h1>");
        Assert.Equal("""[{"t":"el","v":"h1","attrs":[{"k":"static","n":"class","v":"title"}],"kids":[{"t":"text","v":"Hola, "},{"t":"expr","f":0},{"t":"text","v":"!"}]}]""", Template(view));
        var name = Fragment(view, 0);
        Assert.Equal("expression", name["kind"]!.GetValue<string>());
        Assert.Equal("Name", name["text"]!.GetValue<string>());
        Assert.Equal("<h1 class=\"title\">Hola, {".Length, name["start"]!.GetValue<int>());
        Assert.Equal("Card", view.ClassName);
    }

    [Fact]
    public void Directives_name_the_language_namespace_base_imports_and_code()
    {
        var view = ReadClean("""
            @language antril
            @namespace Shop.Pages
            @inherits Page
            @using Shop.Model
            @code {
                i32 count;
                Add() { count++; }
            }
            @prelude { enum Size { Small, Large } }
            <p>{count}</p>
            """);
        Assert.Equal("antril", view.Language);
        Assert.Equal("Shop.Pages", view.Namespace);
        Assert.Equal("Page", view.Inherits!.Value.Name);
        Assert.Equal(["Shop.Model"], view.Imports.Select(i => i.Name));
        Assert.Contains("Add() { count++; }", view.Code.Single().Text);
        Assert.Equal(" enum Size { Small, Large } ", view.Prelude.Single().Text);
        Assert.Equal("""[{"t":"el","v":"p","kids":[{"t":"expr","f":0}]}]""", Template(view));
        var request = view.Request();
        Assert.Equal("Page", request["base"]!["name"]!.GetValue<string>());
        Assert.Equal(view.Template.ToJsonString(), request["template"]!.GetValue<string>());
    }

    [Fact]
    public void Braces_in_strings_and_comments_of_the_code_do_not_close_it()
    {
        var view = ReadClean("""<p>{Join("}", items) /* } */}</p><b>{f('{')}</b>""");
        Assert.Equal("""Join("}", items) /* } */""", Fragment(view, 0)["text"]!.GetValue<string>());
        Assert.Equal("f('{')", Fragment(view, 1)["text"]!.GetValue<string>());
        // A language whose comments start with # (its manifest says so).
        var hash = Read("<p>{len(x) # }\n}</p>", syntax: new ViewSyntax(["\"", "'"], '\\', "#", null));
        Assert.False(hash.HasErrors, string.Join("\n", hash.Messages()));
        Assert.Equal("len(x) # }\n", hash.Fragments[0]!["text"]!.GetValue<string>());
    }

    [Fact]
    public void If_else_if_and_else_are_branches_with_their_conditions()
    {
        var view = ReadClean("""
            @if {Count == 0} {
              <p>Nada</p>
            } else if {Count == 1} {
              <p>Uno</p>
            } else {
              <p>{Count}</p>
            }
            """);
        Assert.Equal("""[{"t":"if","branches":[{"f":0,"kids":[{"t":"el","v":"p","kids":[{"t":"text","v":"Nada"}]}]},{"f":1,"kids":[{"t":"el","v":"p","kids":[{"t":"text","v":"Uno"}]}]},{"f":-1,"kids":[{"t":"el","v":"p","kids":[{"t":"expr","f":2}]}]}]}]""", Template(view));
        Assert.Equal(["Count == 0", "Count == 1", "Count"], view.Fragments.Select(f => f!["text"]!.GetValue<string>()));
    }

    [Fact]
    public void Each_gives_its_fragments_the_loops_around_them()
    {
        var view = ReadClean("""
            @each row, r in {Rows} key={row.Id} {
              @each cell in {row.Cells} {
                <td on:click={Pick(cell, r)}>{cell.Text}</td>
              }
            }
            """);
        Assert.Equal("""[{"t":"each","f":0,"key":1,"kids":[{"t":"each","f":2,"key":-1,"kids":[{"t":"el","v":"td","attrs":[{"k":"on","n":"click","f":3}],"kids":[{"t":"expr","f":4}]}]}]}]""", Template(view));
        Assert.Equal("items", Fragment(view, 0)["kind"]!.GetValue<string>());
        Assert.Null(Fragment(view, 0)["scopes"]); // what the outer loop goes over is outside it
        Assert.Equal("row", Fragment(view, 1)["scopes"]![0]!["item"]!.GetValue<string>()); // the key sees the item
        var click = Fragment(view, 3);
        Assert.Equal("handler", click["kind"]!.GetValue<string>());
        Assert.Equal("dom", click["event"]!.GetValue<string>());
        var scopes = click["scopes"]!.AsArray();
        Assert.Equal(2, scopes.Count);
        Assert.Equal("r", scopes[0]!["index"]!.GetValue<string>());
        Assert.Equal("row.Cells", scopes[1]!["collection"]!.GetValue<string>());
        Assert.Null(scopes[1]!["index"]);
    }

    [Fact]
    public void Attributes_bind_classes_styles_events_and_references()
    {
        var view = ReadClean("""<input type="text" title="{Count} left" disabled={Busy} class:wide={Wide} style:color={Color} bind:value={Name} on:keydown.prevent.once={Key(e)} ref={Box} autofocus>""");
        string attrs = view.Template[0]!["attrs"]!.ToJsonString();
        Assert.Equal("""[{"k":"static","n":"type","v":"text"},{"k":"attr","n":"title","parts":[{"f":0},{"v":" left"}]},{"k":"attr","n":"disabled","parts":[{"f":1}]},{"k":"class","n":"wide","f":2},{"k":"style","n":"color","f":3},{"k":"bind","n":"value","f":4,"s":5},{"k":"on","n":"keydown","f":6,"prevent":true,"once":true},{"k":"ref","f":7},{"k":"static","n":"autofocus","v":""}]""", attrs);
        Assert.Equal(["expression", "expression", "expression", "expression", "expression", "assign", "handler", "assign"], view.Fragments.Select(f => f!["kind"]!.GetValue<string>()));
        Assert.Equal("yes", Fragment(view, 5)["coerce"]!.GetValue<string>());
        Assert.Equal("no", Fragment(view, 7)["coerce"]!.GetValue<string>());
        Assert.Null(view.Template[0]!["kids"]); // input has no content
    }

    [Fact]
    public void A_capital_tag_is_a_component_with_properties_events_and_content()
    {
        var view = ReadClean("""<Counter Value={Count} Label="Pendientes" on:clear={Clear()}>de <b>{Total}</b></Counter><slot/>""");
        Assert.Equal("""[{"t":"comp","f":0,"props":[{"f":1,"s":2},{"f":3,"s":4}],"events":[{"e":6,"h":5}],"kids":[{"t":"text","v":"de "},{"t":"el","v":"b","kids":[{"t":"expr","f":7}]}]},{"t":"slot"}]""", Template(view));
        Assert.Equal("Counter", Fragment(view, 0)["tag"]!.GetValue<string>());
        Assert.Equal("create", Fragment(view, 0)["kind"]!.GetValue<string>());
        Assert.Equal("Value", Fragment(view, 2)["member"]!.GetValue<string>());
        Assert.Equal("\"Pendientes\"", Fragment(view, 3)["text"]!.GetValue<string>()); // text as the language writes it
        Assert.Equal("component", Fragment(view, 5)["event"]!.GetValue<string>());
        Assert.Equal("clear", Fragment(view, 6)["member"]!.GetValue<string>());
    }

    [Fact]
    public void Layout_space_comments_and_escaped_braces()
    {
        var view = ReadClean("""
            <ul>
              <!-- a comment {not code} -->
              <li>{{literal}} and @@ and a@b.c</li>
            </ul>
            <script>if (a) { b(); }</script>
            """);
        Assert.Equal("""[{"t":"el","v":"ul","kids":[{"t":"el","v":"li","kids":[{"t":"text","v":"{literal} and @ and a@b.c"}]}]},{"t":"el","v":"script","kids":[{"t":"text","v":"if (a) { b(); }"}]}]""", Template(view));
        Assert.Empty(view.Fragments);
    }

    [Theory]
    [InlineData("<p>{Value</p>", "WV0001", 1, 4)]
    [InlineData("<p>\n  <b>x</p>", "WV0003", 2, 7)]
    [InlineData("<p>x}</p>", "WV0005", 1, 5)]
    [InlineData("@each in {Items} { }", "WV0006", 1, 1)]
    [InlineData("@if {Ok} <p>x</p>", "WV0002", 1, 10)]
    [InlineData("<a on:click=\"go()\">x</a>", "WV0009", 1, 4)]
    [InlineData("<a on:click.later={go()}>x</a>", "WV0009", 1, 4)]
    [InlineData("<Card class:x={y}/>", "WV0011", 1, 7)]
    [InlineData("@switch {x} { }", "WV0007", 1, 1)]
    public void What_is_wrong_is_said_where_it_is(string text, string code, int line, int column)
    {
        var view = Read(text);
        var first = view.Diagnostics.First();
        Assert.Equal(code, first.Code);
        Assert.Equal((line, column), view.LineColumn(first.Offset));
        Assert.StartsWith($"Card.weave({line},{column}): error {code}: ", view.Messages().First());
    }

    [Fact]
    public void A_file_name_that_is_not_a_name_is_said()
    {
        var view = Read("<p>x</p>", "my-card.weave");
        Assert.Equal("WV0010", view.Diagnostics.Single().Code);
    }

    [Fact]
    public void A_manifest_gives_the_syntax_and_c_fills_what_it_leaves_out()
    {
        var python = ViewSyntax.From(JsonNode.Parse("""{"quotes": ["\"\"\"", "\"", "'"], "lineComment": "#", "blockComment": null}""")!.AsObject());
        Assert.Equal(["\"\"\"", "\"", "'"], python.Quotes);
        Assert.Equal("#", python.LineComment);
        Assert.Null(python.BlockComment);
        Assert.Equal('\\', python.Escape);
        Assert.Same(ViewSyntax.C, ViewSyntax.From(null));
    }

    /// <summary>A language that gives views its own directives (as a pack says in <c>info</c>'s <c>views</c>).</summary>
    private static readonly ViewSyntax Antrilish = ViewSyntax.From(null,
        JsonNode.Parse("""{"directives": ["import", "using", "inherits", "implements", "attribute", {"name": "typeparam", "example": "@typeparam T"}]}""")!.AsObject(),
        "Antril");

    [Fact]
    public void The_language_directives_go_to_its_pack_as_written_wherever_the_code_is()
    {
        var view = Read("""
            @namespace Demo
            @code {
                public:
                    i32 Count;
            }
            @import System.Text;
            @import A, B from C.D
            @attribute [Route("/counter"), Tag("x")]
            @implements IDisposable
            @typeparam T
            <p>{Count}</p>
            @code { Reset() { Count = 0; } }
            """, syntax: Antrilish);
        Assert.False(view.HasErrors, string.Join("\n", view.Messages()));
        Assert.Equal(["import:System.Text", "import:A, B from C.D", "attribute:[Route(\"/counter\"), Tag(\"x\")]", "implements:IDisposable", "typeparam:T"],
            view.Directives.Select(d => d.Name + ":" + d.Text));
        var import = view.Directives[0];
        Assert.Equal("System.Text", view.Text.Substring(import.Start, import.Text.Length));
        Assert.Equal(2, view.Code.Count);
        var request = view.Request();
        Assert.Equal(5, request["directives"]!.AsArray().Count);
    }

    [Fact]
    public void Conditions_may_be_in_parentheses()
    {
        var view = ReadClean("@if (Count >= 10) { <b>{Count}</b> } else if (Count == 0) { <i>0</i> } else { x }\n@each item in (Items) { <li>{item}</li> }");
        Assert.Equal("Count >= 10", Fragment(view, 0)["text"]!.GetValue<string>());
        Assert.Equal("Count == 0", Fragment(view, 2)["text"]!.GetValue<string>());
        Assert.Equal("items", Fragment(view, 3)["kind"]!.GetValue<string>());
        Assert.Equal("Items", Fragment(view, 3)["text"]!.GetValue<string>());
    }

    [Fact]
    public void A_directive_no_one_gives_is_an_error_not_text()
    {
        var view = Read("@inject HttpClient Http\n<div>\n  @for {x} { }\n  @import System\n  write me@antril.org\n</div>", syntax: Antrilish);
        Assert.Equal(["WV0012", "WV0012", "WV0012"], view.Diagnostics.Select(d => d.Code));
        var messages = view.Messages().ToList();
        Assert.StartsWith("Card.weave(1,1): error WV0012: `@inject` is not a directive of Antril's views: the directives are @language,", messages[0]);
        Assert.Contains("@import, @using, @inherits, @implements, @attribute, @typeparam", messages[0]);
        Assert.StartsWith("Card.weave(3,3): error WV0012: `@for`", messages[1]);
        Assert.StartsWith("Card.weave(4,3): error WV0012: `@import` goes at the top level", messages[2]);
        var empty = Read("@typeparam\n<p/>", syntax: Antrilish);
        Assert.Equal("Card.weave(1,1): error WV0008: `@typeparam` is followed by what it says: `@typeparam T`", empty.Messages().Single());
    }

    [Fact]
    public void A_pack_that_names_no_directives_keeps_using_and_inherits()
    {
        var view = ReadClean("@using Shop.Model\n@inherits Page\n<p/>");
        Assert.Equal(["Shop.Model"], view.Imports.Select(i => i.Name));
        Assert.Equal("Page", view.Inherits!.Value.Name);
        Assert.Equal(["using", "inherits"], view.Directives.Select(d => d.Name));
        Assert.Equal("WV0012", Read("@import System\n<p/>").Diagnostics.Single().Code);
    }
}
