using System.Text.Json.Nodes;

namespace Larva.Cli.Tests;

/// <summary>
/// Components for the web (docs/design/web-components.md): System.Web.Components draws a component's template into the
/// DOM and, after each event, writes only what changed; a .weave file's markup is read by larva and its code written by the
/// language as the class of its name (with the class's own code, when there is one). In Node, over a small DOM.
/// </summary>
public sealed class WebComponentsTests
{
    /// <summary>A small DOM for Node: elements, text, comments, attributes, classes, styles and events.</summary>
    private const string FakeDom = """"
// A small DOM for tests: elements, text, comments, attributes, classes, styles, events, querySelector by #id.
class Node {
  constructor(type) { this.nodeType = type; this.childNodes = []; this.parentNode = null; }
  insertBefore(node, before) {
    if (node.parentNode) node.parentNode.removeChild(node);
    const i = before ? this.childNodes.indexOf(before) : -1;
    if (i < 0) this.childNodes.push(node); else this.childNodes.splice(i, 0, node);
    node.parentNode = this; return node;
  }
  appendChild(node) { return this.insertBefore(node, null); }
  get firstChild() { return this.childNodes[0] ?? null; }
  get nodeName() { return this.nodeType === 1 ? this.tagName.toUpperCase() : this.nodeType === 3 ? "#text" : "#comment"; }
  get nextSibling() { const p = this.parentNode; return p ? p.childNodes[p.childNodes.indexOf(this) + 1] ?? null : null; }
  append(...nodes) { for (const n of nodes) this.appendChild(n); }
  removeChild(node) { const i = this.childNodes.indexOf(node); if (i >= 0) this.childNodes.splice(i, 1); node.parentNode = null; return node; }
  remove() { if (this.parentNode) this.parentNode.removeChild(this); }
  get textContent() { return this.childNodes.map(c => c.textContent).join(""); }
}
class Text extends Node { constructor(v) { super(3); this.nodeValue = v; } get textContent() { return this.nodeValue; } toString() { return this.nodeValue.replace(/</g, "&lt;"); } }
class Comment extends Node { constructor(v) { super(8); this.nodeValue = v; } get textContent() { return ""; } toString() { return ""; } }
class Element extends Node {
  constructor(tag) {
    super(1); this.tagName = tag; this.attributes = new Map(); this.listeners = {}; this.value = ""; this.checked = false;
    const self = this, styles = new Map();
    this.classList = {
      add: c => { const s = self.classes(); s.add(c); self.setAttribute("class", [...s].join(" ")); },
      remove: c => { const s = self.classes(); s.delete(c); if (s.size) self.setAttribute("class", [...s].join(" ")); else self.removeAttribute("class"); },
      contains: c => self.classes().has(c),
    };
    this.style = {
      setProperty: (k, v) => { styles.set(k, v); self.attributes.set("style", [...styles].map(([a, b]) => `${a}: ${b}`).join("; ")); },
      removeProperty: k => { styles.delete(k); if (styles.size) self.attributes.set("style", [...styles].map(([a, b]) => `${a}: ${b}`).join("; ")); else self.attributes.delete("style"); },
    };
  }
  classes() { return new Set((this.attributes.get("class") ?? "").split(" ").filter(Boolean)); }
  setAttribute(k, v) { this.attributes.set(k, String(v)); }
  removeAttribute(k) { this.attributes.delete(k); }
  getAttribute(k) { return this.attributes.get(k) ?? null; }
  addEventListener(type, f, options) { (this.listeners[type] ??= []).push({ f, once: options?.once }); }
  dispatch(type, extra = {}) {
    let prevented = false;
    const event = { type, target: this, key: extra.key ?? "", preventDefault() { prevented = true; }, stopPropagation() {} };
    for (const l of [...(this.listeners[type] ?? [])]) { l.f(event); if (l.once) this.listeners[type].splice(this.listeners[type].indexOf(l), 1); }
    return prevented;
  }
  set innerHTML(v) { this.childNodes = []; if (v) this.appendChild(new Text(v)); }
  get innerHTML() { return this.childNodes.map(String).join(""); }
  set textContent(v) { this.childNodes = []; if (v) this.appendChild(new Text(v)); }
  get textContent() { return super.textContent; }
  find(test) { for (const c of this.childNodes) { if (c instanceof Element) { if (test(c)) return c; const f = c.find(test); if (f) return f; } } return null; }
  findAll(test, into = []) { for (const c of this.childNodes) if (c instanceof Element) { if (test(c)) into.push(c); c.findAll(test, into); } return into; }
  querySelector(s) { return s.startsWith("#") ? this.find(e => e.getAttribute("id") === s.slice(1)) : this.find(e => e.tagName === s); }
  toString() {
    const attrs = [...this.attributes].map(([k, v]) => ` ${k}="${v}"`).join("");
    return `<${this.tagName}${attrs}>${this.innerHTML}</${this.tagName}>`;
  }
}
export function install() {
  const body = new Element("body");
  globalThis.document = {
    body, title: "",
    createElement: t => new Element(t), createTextNode: v => new Text(v), createComment: v => new Comment(v),
    getElementById: id => body.find(e => e.getAttribute("id") === id),
    querySelector: s => body.querySelector(s),
  };
  return body;
}
"""";

    /// <summary>Components written by hand over System.Web.Components (what a view compiles to): their templates as JSON.</summary>
    private const string HandWritten = """"
import System;
import System.Collections;
import System.Web;
import System.Web.Components;

into namespace Demo
{
	public class Task
	{
		public:
			i32 Id;
			str Text;
			bool Done;
			new(i32 id, str text) { Id = id; Text = text; Done = false; }
	}

	public class Badge : Component
	{
		public:
			i32 Value;
			Emitter Reset = new Emitter();

			override ViewTemplate() : str => "[{\"t\":\"el\",\"v\":\"span\",\"attrs\":[{\"k\":\"static\",\"n\":\"class\",\"v\":\"badge\"},{\"k\":\"attr\",\"n\":\"title\",\"parts\":[{\"v\":\"valor \"},{\"f\":0}]}],\"kids\":[{\"t\":\"expr\",\"f\":0},{\"t\":\"slot\"}]},{\"t\":\"el\",\"v\":\"button\",\"attrs\":[{\"k\":\"static\",\"n\":\"id\",\"v\":\"reset\"},{\"k\":\"on\",\"n\":\"click\",\"f\":1}],\"kids\":[{\"t\":\"text\",\"v\":\"reset\"}]}]";
			override ViewEval(i32 id, List<any> locals) : any?
			{
				if (id == 0) return Value;
				return null;
			}
			override ViewHandle(i32 id, List<any> locals, any? e)
			{
				if (id == 1) { Reset.Emit(); return; }
			}
	}

	public class TodoApp : Component
	{
		public:
			str Title = "Tareas";
			i32 Count;
			str NewText = "";
			i32 next = 1;
			List<Task> Items = new List<Task>();

			Add()
			{
				Items.Add(new Task(next, NewText));
				next++;
				NewText = "";
			}

			override ViewTemplate() : str => "[{\"t\":\"el\",\"v\":\"h1\",\"attrs\":[],\"kids\":[{\"t\":\"expr\",\"f\":0}]},{\"t\":\"el\",\"v\":\"button\",\"attrs\":[{\"k\":\"static\",\"n\":\"id\",\"v\":\"plus\"},{\"k\":\"on\",\"n\":\"click\",\"f\":2}],\"kids\":[{\"t\":\"text\",\"v\":\"+1 \"},{\"t\":\"expr\",\"f\":1}]},{\"t\":\"el\",\"v\":\"form\",\"attrs\":[{\"k\":\"static\",\"n\":\"id\",\"v\":\"form\"},{\"k\":\"on\",\"n\":\"submit\",\"f\":11,\"prevent\":true}],\"kids\":[{\"t\":\"el\",\"v\":\"input\",\"attrs\":[{\"k\":\"static\",\"n\":\"id\",\"v\":\"new\"},{\"k\":\"bind\",\"n\":\"value\",\"f\":9,\"s\":10}],\"kids\":[]}]},{\"t\":\"if\",\"branches\":[{\"f\":3,\"kids\":[{\"t\":\"el\",\"v\":\"p\",\"attrs\":[],\"kids\":[{\"t\":\"text\",\"v\":\"Nada\"}]}]},{\"f\":-1,\"kids\":[{\"t\":\"el\",\"v\":\"ul\",\"attrs\":[],\"kids\":[{\"t\":\"each\",\"f\":4,\"key\":5,\"kids\":[{\"t\":\"el\",\"v\":\"li\",\"attrs\":[{\"k\":\"class\",\"n\":\"done\",\"f\":7},{\"k\":\"on\",\"n\":\"click\",\"f\":8}],\"kids\":[{\"t\":\"expr\",\"f\":6}]}]}]}]}]},{\"t\":\"comp\",\"f\":0,\"props\":[{\"f\":12,\"s\":13}],\"events\":[{\"e\":14,\"h\":15}],\"kids\":[{\"t\":\"text\",\"v\":\" de \"},{\"t\":\"expr\",\"f\":16}]}]";
			override ViewEval(i32 id, List<any> locals) : any?
			{
				if (id == 0) return Title;
				if (id == 1) return Count;
				if (id == 3) return Items.Count == 0;
				if (id == 5) { Task item = (Task)locals[0]; return item.Id; }
				if (id == 6) { Task item = (Task)locals[0]; return item.Text; }
				if (id == 7) { Task item = (Task)locals[0]; return item.Done; }
				if (id == 9) return NewText;
				if (id == 12) return Count;
				if (id == 16) return Title;
				return null;
			}
			override ViewItems(i32 id, List<any> locals) : List<any>
			{
				List<any> r = new List<any>();
				if (id == 4) { loop (any x in Items) r.Add(x); }
				return r;
			}
			override ViewHandle(i32 id, List<any> locals, any? e)
			{
				if (id == 2) { Count++; return; }
				if (id == 8) { Task item = (Task)locals[0]; item.Done = !item.Done; return; }
				if (id == 11) { Add(); return; }
				if (id == 15) { Count = 0; return; }
			}
			override ViewAssign(i32 id, List<any> locals, any? value)
			{
				if (id == 10) { NewText = (str)Component.ViewCoerce(value, NewText); return; }
			}
			override ViewCreate(i32 index) : Component
			{
				if (index == 0) return new Demo.Badge();
				return new Component();
			}
			override ViewSet(i32 id, Component child, any? value)
			{
				if (id == 13) { ((Demo.Badge)child).Value = (i32)value; return; }
			}
			override ViewEmitter(i32 id, Component child) : Emitter
			{
				if (id == 14) return ((Demo.Badge)child).Reset;
				return new Emitter();
			}
	}

	Main()
	{
		App.Mount(new TodoApp(), "#app");
	}
}
"""";

    /// <summary>The to-do list's code (TodoApp.weave is its markup).</summary>
    private const string TodoCode = """"
import System;
import System.Collections;
import System.Web;
import System.Web.Components;

into namespace Tareas
{
	public class Task
	{
		public:
			i32 Id;
			str Text;
			bool Done;

			new(i32 id, str text) { Id = id; Text = text; Done = false; }
	}

	/// The to-do list: its markup is TodoApp.weave, its code here.
	public class TodoApp
	{
		i32 next = 1;

		public:
			str Title = "Tareas";
			str NewText = "";
			str Shown = "todas";
			List<str> Filters = new List<str>();
			List<Task> Items = new List<Task>();
			Element? Box;

			new()
			{
				Filters.Add("todas");
				Filters.Add("pendientes");
				Filters.Add("hechas");
			}

			Add()
			{
				if (NewText.Length == 0)
					return;
				Items.Add(new Task(next, NewText));
				next++;
				NewText = "";
			}

			Visible() : List<Task>
			{
				if (Shown == "todas")
					return Items;
				bool done = Shown == "hechas";
				return Items.Where(t => t.Done == done).ToList();
			}

			Pending() : i32 => Items.Count(t => !t.Done);

			Remove(Task task) { Items.RemoveAll(t => t == task); }

			RemoveDone() { Items.RemoveAll(t => t.Done); }
	}

	Main()
	{
		App.Mount(new TodoApp(), "#app");
	}
}
"""";

    /// <summary>The to-do list's markup: a view joined with its class.</summary>
    private const string TodoView = """"
@namespace Tareas

<h1>{Title}</h1>
<form id="nueva" on:submit.prevent={Add()}>
  <input id="texto" placeholder="¿Qué hay que hacer?" bind:value={NewText} ref={Box}>
  <button id="agregar" disabled={NewText.Length == 0}>Agregar</button>
</form>
<p class="filtros">
  @each f in {Filters} {
    <button class:activo={f == Shown} on:click={Shown = f}>{f}</button>
  }
</p>
@if {Visible().Count == 0} {
  <p class="vacio">Nada por aquí</p>
} else {
  <ul>
    @each t, i in {Visible()} key={t.Id} {
      <li class:hecha={t.Done}>
        <input type="checkbox" bind:checked={t.Done}>
        <span on:dblclick={Remove(t)}>{i + 1}. {t.Text}</span>
      </li>
    }
  </ul>
}
<Counter Value={Pending()} on:clear={RemoveDone()}>pendientes</Counter>
"""";

    /// <summary>A view that is its class (its members in @code).</summary>
    private const string CounterView = """"
@namespace Tareas

@code {
	public:
		i32 Value;
		Emitter Clear = new Emitter();
}

<p class="contador">
  <strong title="quedan {Value}">{Value}</strong> <slot/>
  @if {Value > 0} {
    <em>¡ánimo!</em>
  }
  <button id="limpiar" on:click={Clear.Emit()}>quitar hechas</button>
</p>
"""";

    /// <summary>A folder of the shared world with the files given, and larva run there.</summary>
    private static (string Folder, LarvaProcess Larva) Folder(string name, params (string File, string Text)[] files)
    {
        var world = ProjectWorld.Shared;
        string folder = Path.Combine(world.World.Root, name + "-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(folder);
        foreach (var (file, text) in files)
            File.WriteAllText(Path.Combine(folder, file), text);
        return (folder, world.In(folder));
    }

    /// <summary>Node, when it is on the PATH.</summary>
    private static string? Node() => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
        .Where(d => d.Length > 0).SelectMany(d => new[] { Path.Combine(d, "node.exe"), Path.Combine(d, "node") }).FirstOrDefault(File.Exists);

    /// <summary>Whether the Antril pack the tests use writes views (a pack before them has no `views` in its manifest).</summary>
    internal static bool PackWritesViews() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(LanguageWorld.SourcePack, "language.json")))?["views"] is JsonObject;

    /// <summary>Builds <paramref name="sources"/> for WebAssembly and runs <paramref name="script"/> in Node: what it wrote (null: no Node or LLVM here).</summary>
    private static string? BuildAndRun(string name, string script, params (string File, string Text)[] sources)
    {
        if (Node() is not { } node)
            return null;
        var (folder, larva) = Folder(name, [.. sources, ("fakedom.mjs", FakeDom), ("run.mjs", script)]);
        var (code, output) = larva.Run(["build", "--target", "wasm-llvm", "-o", "app.js", .. sources.Select(s => s.File)]);
        if (code != 0 && output.Contains("wasm-ld"))
            return null; // no LLVM here
        Assert.True(code == 0, output);
        var (ran, written) = PolyglotCommandTests.RunNode(node, folder, "run.mjs");
        Assert.True(ran == 0, written);
        return written;
    }

    private const string Prelude = """
        import { install } from "./fakedom.mjs";
        const body = install();
        const app = document.createElement("div"); app.setAttribute("id", "app"); body.appendChild(app);
        const { run } = await import("./app.js");
        const result = await run();
        if (result?.error) console.log("error", result.error);
        const show = label => console.log(label + " " + app.innerHTML);
        const byId = id => app.find(e => e.getAttribute("id") === id);
        const all = tag => app.findAll(e => e.tagName === tag);

        """;

    [Fact]
    public void A_component_draws_its_template_and_after_each_event_writes_what_changed()
    {
        string? written = BuildAndRun("components", Prelude + """
            show("mount");
            byId("plus").dispatch("click"); byId("plus").dispatch("click"); show("+2");
            const input = byId("new");
            for (const t of ["pan", "leche", "café"]) { input.value = t; input.dispatch("input"); console.log("prevented " + byId("form").dispatch("submit")); }
            show("3");
            const leche = all("li")[1];
            leche.dispatch("click"); show("toggle");
            console.log("kept " + (all("li")[1] === leche));
            byId("reset").dispatch("click"); show("reset");
            """, ("demo.ant", HandWritten));
        if (written is null)
            return;
        const string Badge = """<span class="badge" title="valor {0}">{0} de Tareas</span><button id="reset">reset</button>""";
        const string Form = """<form id="form"><input id="new"></input></form>""";
        Assert.Equal($"""
            mount <h1>Tareas</h1><button id="plus">+1 0</button>{Form}<p>Nada</p>{Badge.Replace("{0}", "0")}
            +2 <h1>Tareas</h1><button id="plus">+1 2</button>{Form}<p>Nada</p>{Badge.Replace("{0}", "2")}
            prevented true
            prevented true
            prevented true
            3 <h1>Tareas</h1><button id="plus">+1 2</button>{Form}<ul><li>pan</li><li>leche</li><li>café</li></ul>{Badge.Replace("{0}", "2")}
            toggle <h1>Tareas</h1><button id="plus">+1 2</button>{Form}<ul><li>pan</li><li class="done">leche</li><li>café</li></ul>{Badge.Replace("{0}", "2")}
            kept true
            reset <h1>Tareas</h1><button id="plus">+1 0</button>{Form}<ul><li>pan</li><li class="done">leche</li><li>café</li></ul>{Badge.Replace("{0}", "0")}

            """.ReplaceLineEndings("\n"), written);
    }

    [Fact]
    public void Views_become_the_classes_of_their_names_with_their_own_code()
    {
        if (!PackWritesViews())
            return; // the pack the tests use is older than views
        string? written = BuildAndRun("views", Prelude + """
            show("mount");
            for (const t of ["pan", "leche", "café"]) { byId("texto").value = t; byId("texto").dispatch("input"); byId("nueva").dispatch("submit"); }
            console.log("count " + all("li").length + " " + byId("agregar").getAttribute("disabled"));
            byId("texto").value = "x"; byId("texto").dispatch("input");
            console.log("typed " + byId("agregar").getAttribute("disabled"));
            const box = all("input").filter(i => i.getAttribute("type") === "checkbox")[1];
            box.checked = true; box.dispatch("change");
            console.log("done " + all("li").map(li => (li.getAttribute("class") ?? "-") + ":" + li.textContent).join(" | "));
            all("button").find(b => b.textContent === "hechas").dispatch("click");
            console.log("hechas " + all("li").map(li => li.textContent).join(" | ") + " / " + app.find(e => e.tagName === "strong").textContent);
            all("button").find(b => b.textContent === "todas").dispatch("click");
            byId("limpiar").dispatch("click");
            console.log("limpiar " + all("li").map(li => li.textContent).join(" | "));
            all("span")[0].dispatch("dblclick");
            console.log("dblclick " + all("li").map(li => li.textContent).join(" | ") + " / " + app.find(e => e.tagName === "p" && e.getAttribute("class") === "contador").textContent);
            """, ("TodoApp.ant", TodoCode), ("TodoApp.weave", TodoView), ("Counter.weave", CounterView));
        if (written is null)
            return;
        Assert.Equal("""
            mount <h1>Tareas</h1><form id="nueva"><input id="texto" placeholder="¿Qué hay que hacer?"></input><button id="agregar" disabled="">Agregar</button></form><p class="filtros"><button class="activo">todas</button><button>pendientes</button><button>hechas</button></p><p class="vacio">Nada por aquí</p><p class="contador"><strong title="quedan 0">0</strong> pendientes<button id="limpiar">quitar hechas</button></p>
            count 3 
            typed null
            done -:1. pan | hecha:2. leche | -:3. café
            hechas 1. leche / 2
            limpiar 1. pan | 2. café
            dblclick 1. café / 1 pendientes¡ánimo!quitar hechas

            """.ReplaceLineEndings("\n"), written);
    }

    [Fact]
    public void Each_moves_all_an_item_drew_when_the_items_change_place()
    {
        if (!PackWritesViews())
            return;
        // Each item is a component, and an @if: their nodes are not the item's top nodes, and they move with it.
        const string code = """
            import System;
            import System.Collections;
            import System.Web.Components;

            into namespace Orden
            {
            	public class Lista
            	{
            		public:
            			bool Invertida = false;

            			Nombres() : List<str>
            			{
            				List<str> nombres = new List<str>();
            				nombres.Add("a");
            				nombres.Add("b");
            				nombres.Add("c");
            				if (Invertida)
            					nombres.Reverse();
            				return nombres;
            			}
            	}

            	Main() { App.Mount(new Lista(), "#app"); }
            }
            """;
        const string lista = """
            @namespace Orden
            <button id="dar" on:click={Invertida = !Invertida}>dar vuelta</button>
            <ul>
              @each n in {Nombres()} key={n} {
                <Fila Nombre={n} />
                @if {n == "b"} { <li>después de b</li> }
              }
            </ul>
            """;
        const string fila = """
            @namespace Orden
            @code { public: str Nombre = ""; }
            <li>{Nombre}</li>
            """;
        string? written = BuildAndRun("each-moves", Prelude + """
            const order = () => all("li").map(li => li.textContent).join(",");
            console.log(order());
            byId("dar").dispatch("click"); console.log(order());
            byId("dar").dispatch("click"); console.log(order());
            """, ("Lista.ant", code), ("Lista.weave", lista), ("Fila.weave", fila));
        if (written is null)
            return;
        Assert.Equal("a,b,después de b,c\nc,b,después de b,a\na,b,después de b,c\n", written);
    }

    [Fact]
    public void A_view_is_html_with_its_end_tags_left_out_and_its_character_references()
    {
        if (!PackWritesViews())
            return;
        const string code = """
            import System;
            import System.Collections;
            import System.Web.Components;

            into namespace Orden
            {
            	public class Hoja
            	{
            		public: str Nombre = "a & b";
            	}

            	Main() { Console.Write(App.RenderPart(new Hoja())); }
            }
            """;
        const string view = """
            @namespace Orden
            <!DOCTYPE html>
            <title>{Nombre} &mdash; &lt;1&gt;</title>
            <ul>
              <li>uno&nbsp;&copy;
              @if {Nombre.Length > 0} { <li title="?a=1&copy=2">{Nombre} }
            </ul>
            <table><tr><td>1<td>2<tr><td>3</table>
            <Nota Texto="&quot;x&quot; &amp; y"/>
            <pre>

            b</pre>
            <textarea>

            &lt;c></textarea>
            """;
        var (folder, larva) = Folder("view-html", ("Hoja.ant", code), ("Hoja.weave", view.ReplaceLineEndings("\n")),
            ("Nota.weave", "@namespace Orden\n@code { public: str Texto = \"\"; }\n<p>{Texto}<p>fin\n"));
        if (BuildNative(folder, larva, "Hoja.ant", "Hoja.weave", "Nota.weave") is not { } program)
            return;
        var (ran, output) = RunProgram(program);
        Assert.True(ran == 0, output);
        output = System.Text.RegularExpressions.Regex.Replace(output.ReplaceLineEndings("\n"), "<!--,?-?-->", "");
        Assert.Contains("<title>a &amp; b \u2014 &lt;1&gt;</title>", output);
        Assert.Contains("<li title=\"?a=1&amp;copy=2\">a &amp; b", output);
        Assert.Matches(@"<ul><li>uno\u00A0\u00A9\s*<li title[^>]*>a &amp; b\s*</li></li></ul>", output);
        Assert.Contains("<table><tr><td>1</td><td>2</td></tr><tr><td>3</td></tr></table>", output);
        Assert.Contains("<p>\"x\" &amp; y</p><p>fin\n</p>", output);
        // One line break is the tag's; the other, written after another, is the text's.
        Assert.Contains("<pre>\n\nb</pre><textarea>\n\n&lt;c&gt;</textarea>", output);
    }

    [Fact]
    public void What_is_wrong_in_a_view_is_said_where_it_is_in_the_view()
    {
        if (!PackWritesViews())
            return;
        string view = TodoView.Replace("{t.Text}", "{t.Texto}").Replace("on:click={Shown = f}", "on:click={Shown = 3}");
        var (_, larva) = Folder("view-errors", ("TodoApp.ant", TodoCode), ("TodoApp.weave", view), ("Counter.weave", CounterView),
            ("Broken.weave", "@namespace Tareas\n<div><Missing/></div>\n"));
        var (code, output) = larva.Run("build", "--check", "TodoApp.ant", "TodoApp.weave", "Counter.weave", "Broken.weave");
        Assert.Equal(1, code);
        Assert.Contains("TodoApp.weave(20,51): error AN2039: `Task` has no member `Texto`", output);
        // Said where the page has it; the words ("expected `str`, found `i32`") are the language's.
        Assert.Contains("TodoApp.weave(10,57): error AN2084: ", output);
        Assert.Matches(@"AN2084: (expected `str`, found `i32`|a `i32` is not a `str`)", output);
        Assert.Contains("Broken.weave(2,7): error AN1014: unknown type `Missing`", output);

        var (_, reading) = Folder("view-syntax", ("Bad.weave", "@language antril\n<p>{Value</p>\n"));
        var (failed, said) = reading.Run("build", "--check", "Bad.weave");
        Assert.Equal(1, failed);
        Assert.Contains("Bad.weave(2,4): error WV0001: this `{` is not closed", said);
    }

    [Fact]
    public void HTML_that_is_not_HTMLs_is_a_warning_and_the_view_is_built()
    {
        if (!PackWritesViews())
            return;
        var (_, larva) = Folder("view-warnings", ("Card.weave", "@language antril\n<main>\n  <buton type=\"x\">a</buton>\n</main>\n"));
        var (code, output) = larva.Run("build", "--check", "Card.weave");
        Assert.True(code == 0, output);
        Assert.Contains("Card.weave(3,4): warning WV0101: HTML has no element `<buton>`: is it `<button>`?", output);
        var (_, quiet) = Folder("view-nowarn", ("Card.weave", "@language antril\n@nowarn WV0101\n<main>\n  <buton>a</buton>\n</main>\n"));
        var (built, said) = quiet.Run("build", "--check", "Card.weave");
        Assert.True(built == 0, said);
        Assert.DoesNotContain("WV0", said);
    }

    [Fact]
    public void A_view_without_sources_beside_it_says_its_language()
    {
        var (_, larva) = Folder("view-language", ("Card.weave", "<p>hola</p>\n"));
        var (code, output) = larva.Run("build", "--check", "Card.weave");
        Assert.Equal(1, code);
        Assert.Contains("a view without sources beside it says its language: `@language antril`", output);
        var (_, other) = Folder("view-unknown", ("Card.weave", "@language cobol\n<p>hola</p>\n"));
        Assert.Contains("no installed language is `cobol`", other.Run("build", "--check", "Card.weave").Output);
    }

    // ── Blazor-like directives, and rendering on a server ──────────

    /// <summary>A counter as a page with its code at the top: `@if` with its condition in parentheses or braces.</summary>
    private const string Counter = """"
@namespace Demo

@code {
	public:
		i32 Count;
		str Title = "Contador";

		Increment() { Count++; }
		Reset() { Count = 0; }
}

<section class="counter">
  <h2>{Title}</h2>
  <p color={Count >= 10 ? "#c0392b" : "ffffff"}>{Count} clicks</p>
  <button id="plus" on:click={Increment()}>+1</button>
  <button id="reset" on:click={Reset()} disabled={Count == 0}>Reset</button>
  @if {Count >= 10} {
    <p class="warn">¡Muchos clicks!</p>
  }
  @if (Count == 1) {
    <p class="one">uno</p>
  }
</section>
"""";

    /// <summary>The language's directives: an import and an attribute of the class (Tag, declared in the program).</summary>
    private const string Notes = """"
@namespace Demo
@import System.Text
@attribute [Tag("notas")]

<p id="notes">{Joined()}</p>

@code {
	public:
		Joined() : str
		{
			StringBuilder b = new StringBuilder();
			b.Append("a");
			b.Append("b");
			return b.ToString();
		}
}
"""";

    private static string Program(string main) => $$"""
        import System;
        import System.Web.Components;

        into namespace Demo
        {
        	public attribute Tag
        	{
        		public:
        			str Name;
        			new(str name) { Name = name; }
        	}

        	Main()
        	{
        		{{main}}
        	}
        }
        """;

    /// <summary>A small HTML reader for the fake DOM (what App.Render writes: elements, attributes, text, comments).</summary>
    private const string HtmlReader = """"
const VOID = new Set(["area","base","br","col","embed","hr","img","input","link","meta","source","track","wbr"]);
const unescape = t => t.replace(/&lt;/g, "<").replace(/&gt;/g, ">").replace(/&quot;/g, '"').replace(/&amp;/g, "&");
export function parseInto(parent, html) {
  const stack = [parent]; let i = 0;
  const top = () => stack[stack.length - 1];
  while (i < html.length) {
    if (html.startsWith("<!--", i)) { const end = html.indexOf("-->", i + 4); top().appendChild(document.createComment(html.slice(i + 4, end))); i = end + 3; continue; }
    if (html.startsWith("</", i)) { stack.pop(); i = html.indexOf(">", i) + 1; continue; }
    if (html[i] === "<") {
      const m = /^<([A-Za-z][\w-]*)((?:\s+[^\s=>]+(?:="[^"]*")?)*)\s*>/.exec(html.slice(i));
      const el = document.createElement(m[1]);
      for (const a of m[2].matchAll(/([^\s=>]+)(?:="([^"]*)")?/g)) el.setAttribute(a[1], unescape(a[2] ?? ""));
      top().appendChild(el); i += m[0].length;
      if (!VOID.has(m[1])) stack.push(el);
      continue;
    }
    const end = html.indexOf("<", i), text = html.slice(i, end < 0 ? html.length : end);
    top().appendChild(document.createTextNode(unescape(text))); i += text.length;
  }
}
"""";

    /// <summary>Builds a native program in <paramref name="folder"/> (null: no LLVM here): its path.</summary>
    private static string? BuildNative(string folder, LarvaProcess larva, params string[] sources)
    {
        var (code, output) = larva.Run(["build", "-o", "page.exe", .. sources]);
        if (code != 0 && (output.Contains("LLVM") || output.Contains("clang")))
            return null;
        Assert.True(code == 0, output);
        return Path.Combine(folder, "page.exe");
    }

    private static (int Code, string Output) RunProgram(string program)
    {
        var start = new System.Diagnostics.ProcessStartInfo(program) { WorkingDirectory = Path.GetDirectoryName(program)!, RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, RedirectStandardError = true };
        using var process = System.Diagnostics.Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, (output + errors.Result).ReplaceLineEndings("\n"));
    }

    private const string CounterMount = """<section class="counter"><h2>Contador</h2><p color="ffffff">0 clicks</p><button id="plus">+1</button><button id="reset" disabled="">Reset</button></section>""";

    [Fact]
    public void A_counter_with_its_code_at_the_top_imports_and_attributes_runs_in_the_browser()
    {
        if (!PackWritesViews())
            return;
        string? written = BuildAndRun("counter", Prelude + """
            show("mount");
            byId("plus").dispatch("click"); show("1");
            for (let i = 0; i < 9; i++) byId("plus").dispatch("click"); show("10");
            byId("reset").dispatch("click"); show("reset");
            """, ("main.ant", Program("App.Mount(new Counter(), \"#app\");")), ("Counter.weave", Counter), ("Notes.weave", Notes));
        if (written is null)
            return;
        Assert.Equal($"""
            mount {CounterMount}
            1 <section class="counter"><h2>Contador</h2><p color="ffffff">1 clicks</p><button id="plus">+1</button><button id="reset">Reset</button><p class="one">uno</p></section>
            10 <section class="counter"><h2>Contador</h2><p color="#c0392b">10 clicks</p><button id="plus">+1</button><button id="reset">Reset</button><p class="warn">¡Muchos clicks!</p></section>
            reset {CounterMount}

            """.ReplaceLineEndings("\n"), written);
    }

    [Fact]
    public void A_page_written_on_a_server_is_taken_over_by_the_browser()
    {
        if (!PackWritesViews() || Node() is not { } node)
            return;
        // The server: the components drawn once, written as HTML (a native program).
        var (serverFolder, server) = Folder("render", ("main.ant", Program("""
            Counter counter = new Counter();
            Console.WriteLine(App.Render(counter));
            counter.Count = 12;
            Console.WriteLine(App.Render(counter));
            Console.WriteLine(App.Render(new Notes()));
            """)), ("Counter.weave", Counter), ("Notes.weave", Notes));
        if (BuildNative(serverFolder, server, "main.ant", "Counter.weave", "Notes.weave") is not { } program)
            return;
        var (ran, html) = RunProgram(program);
        Assert.True(ran == 0, html);
        string page = """<section class="counter"><h2>Contador</h2><p color="ffffff">0<!--,--> clicks</p><button id="plus">+1</button><button id="reset" disabled="">Reset</button><!----><!----></section>""";
        Assert.Equal($"""
            {page}
            <section class="counter"><h2>Contador</h2><p color="#c0392b">12<!--,--> clicks</p><button id="plus">+1</button><button id="reset">Reset</button><p class="warn">¡Muchos clicks!</p><!----><!----></section>
            <p id="notes">ab</p>

            """.ReplaceLineEndings("\n"), html);

        // The browser: the same nodes kept, their events heard; a page that is not the view's is drawn anew.
        string script = """
            import { install } from "./fakedom.mjs";
            import { parseInto } from "./html.mjs";
            const body = install();
            const app = document.createElement("div"); app.setAttribute("id", "app"); body.appendChild(app);
            parseInto(app, (await import("node:fs")).readFileSync("page.html", "utf8"));
            const before = app.findAll(() => true);
            const { run } = await import("./app.js");
            const result = await run({ write: t => console.log(t.trim()) });
            if (result?.error) console.log("error", result.error);
            const show = label => console.log(label + " " + app.innerHTML);
            const byId = id => app.find(e => e.getAttribute("id") === id);
            console.log("same " + before.every((e, k) => app.findAll(() => true)[k] === e));
            show("hydrated");
            byId("plus").dispatch("click"); show("1");
            """;
        var (folder, browser) = Folder("hydrate", ("main.ant", Program("""Console.WriteLine(App.Hydrate(new Counter(), "#app") ? "kept" : "drawn anew");""")),
            ("Counter.weave", Counter), ("Notes.weave", Notes), ("fakedom.mjs", FakeDom), ("html.mjs", HtmlReader), ("hydrate.mjs", script));
        var (built, log) = browser.Run("build", "--target", "wasm-llvm", "-o", "app.js", "main.ant", "Counter.weave", "Notes.weave");
        if (built != 0 && log.Contains("wasm-ld"))
            return; // no LLVM here
        Assert.True(built == 0, log);
        File.WriteAllText(Path.Combine(folder, "page.html"), page);
        var (kept, said) = PolyglotCommandTests.RunNode(node, folder, "hydrate.mjs");
        Assert.True(kept == 0, said);
        Assert.Equal($"""
            kept
            same true
            hydrated {CounterMount}
            1 <section class="counter"><h2>Contador</h2><p color="ffffff">1 clicks</p><button id="plus">+1</button><button id="reset">Reset</button><p class="one">uno</p></section>

            """.ReplaceLineEndings("\n"), said);
        File.WriteAllText(Path.Combine(folder, "page.html"), "<section><h2>Otro</h2></section>");
        var (other, drawn) = PolyglotCommandTests.RunNode(node, folder, "hydrate.mjs");
        Assert.True(other == 0, drawn);
        Assert.StartsWith("drawn anew\nsame false\nhydrated " + CounterMount, drawn);
    }

    [Fact]
    public void A_page_that_lives_on_a_server_hears_the_browser_and_answers_what_changed()
    {
        if (!PackWritesViews())
            return;
        var (folder, larva) = Folder("live", ("main.ant", Program("""
            Server server = new Server(() => new Counter());
            server.Title = "Contador";
            server.Listen(0);
            """)), ("Counter.weave", Counter), ("Notes.weave", Notes));
        if (BuildNative(folder, larva, "main.ant", "Counter.weave", "Notes.weave") is not { } program)
            return;
        var start = new System.Diagnostics.ProcessStartInfo(program) { WorkingDirectory = folder, RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        using var process = System.Diagnostics.Process.Start(start)!;
        try
        {
            string said = process.StandardOutput.ReadLine() ?? "";
            Assert.StartsWith("weave: http://localhost:", said);
            using var http = new HttpClient { BaseAddress = new Uri(said["weave: ".Length..]) };
            string page = http.GetStringAsync("/").Result;
            Assert.Contains("<title>Contador</title>", page);
            Assert.Contains("""<div id="app"><section class="counter"><h2>Contador</h2><p color="ffffff">0<!--,--> clicks</p>""", page);
            string id = System.Text.RegularExpressions.Regex.Match(page, "weave\\(\"([^\"]+)\"").Groups[1].Value;
            Assert.Contains("""["listen",7,"click",false,false,false]""", page);
            string Click(string pageId, int node) => http.PostAsync("/_weave/event",
                new StringContent($$"""{"s":"{{pageId}}","id":{{node}},"type":"click","value":"","checked":false,"key":""}""")).Result.Content.ReadAsStringAsync().Result;
            Assert.Equal("""[["text",5,"1"],["unattr",9,"disabled"],["new",13,1,"p"],["insert",1,13,12],["attr",13,"class","one"],["new",14,3,"uno"],["insert",13,14,-1]]""", Click(id, 7));
            Assert.Equal("""[["text",5,"2"],["remove",13]]""", Click(id, 7));
            Assert.Equal("""[["text",5,"0"],["attr",9,"disabled",""]]""", Click(id, 9));
            // Each browser has its own components; a page the server no longer has is opened anew.
            string other = System.Text.RegularExpressions.Regex.Match(http.GetStringAsync("/").Result, "weave\\(\"([^\"]+)\"").Groups[1].Value;
            Assert.NotEqual(id, other);
            Assert.StartsWith("""[["text",5,"1"]""", Click(other, 7));
            Assert.Equal("""[["reload"]]""", Click("gone", 7));
        }
        finally
        {
            process.Kill();
        }
    }
}
