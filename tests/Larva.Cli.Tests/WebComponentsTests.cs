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
				return Items.Where(t => t.Done == done);
			}

			Pending() : i32 => Items.CountWhere(t => !t.Done);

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
        Assert.Contains("TodoApp.weave(10,57): error AN2084: a `i32` is not a `str`", output);
        Assert.Contains("Broken.weave(2,7): error AN1014: unknown type `Missing`", output);

        var (_, reading) = Folder("view-syntax", ("Bad.weave", "@language antril\n<p>{Value</p>\n"));
        var (failed, said) = reading.Run("build", "--check", "Bad.weave");
        Assert.Equal(1, failed);
        Assert.Contains("Bad.weave(2,4): error WV0001: this `{` is not closed", said);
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
}
