namespace Larva.Cli.Tests;

/// <summary>
/// <c>larva polyglot</c>: a library's names in other languages (<c>names</c>) and the library built for them
/// (<c>build</c>: a folder per language).
/// </summary>
public sealed class PolyglotCommandTests
{
    private const string Geo = """
        into namespace Geo
        {
        	public enum Color { Red, Green }

        	public class Point
        	{
        		public i32 X;
        		public i32 Y;

        		public Sum() : i32 { return X + Y; }
        		public ToXML() : i32 { return 1; }
        	}

        	public Twice(i32 v) : i32 { return v * 2; }
        }

        """;

    private const string UsageStart = "usage: larva polyglot names <Lib.dll>";

    private static readonly Lazy<(string Folder, LarvaProcess Larva)> library = new(() =>
    {
        var (folder, larva) = Folder("geo", ("geo.ant", Geo));
        larva.Ok("lib", "-o", "Geo.dll", "geo.ant");
        return (folder, larva);
    });

    /// <summary>A folder with <c>Geo.dll</c> (the library compiled once for every test of names), and larva run there.</summary>
    private static (string Folder, LarvaProcess Larva) Library => library.Value;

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

    private static string[] Lines(string output) => output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The cells of the table's row whose first cell is <paramref name="declaration"/> (columns are two spaces apart or more).</summary>
    private static string[] Row(string output, string declaration) =>
        Lines(output).Select(l => l.Split("  ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Single(cells => cells[0] == declaration);

    [Fact]
    public void Polyglot_without_a_command_or_a_library_shows_its_usage()
    {
        var larva = Library.Larva;
        foreach (string[] arguments in new string[][] { ["polyglot"], ["polyglot", "translate"], ["polyglot", "names"], ["polyglot", "names", "Geo.dll", "Geo", "more"], ["polyglot", "names", "Geo.dll", "--verbose"] })
        {
            var (code, output) = larva.Run(arguments);
            Assert.True(code == 2, $"larva {string.Join(" ", arguments)} exited {code}");
            Assert.StartsWith(UsageStart, output);
        }
    }

    [Fact]
    public void Names_writes_every_public_declaration_with_its_name_in_each_language()
    {
        string table = Library.Larva.Ok("polyglot", "names", "Geo.dll");
        Assert.Equal(["kind", "c", "csharp", "python", "java", "typescript"], Lines(table)[0].Split(' ', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(["Geo.Color", "enum", "geo_color_t", "Color", "Color", "Color", "Color"], Row(table, "Geo.Color"));
        Assert.Equal(["Geo.Color.Red", "enum value", "GEO_COLOR_RED", "Red", "RED", "RED", "Red"], Row(table, "Geo.Color.Red"));
        Assert.Equal(["Geo.Point.X", "field", "geo_point_get_x/geo_point_set_x", "X", "x", "getX/setX", "x"], Row(table, "Geo.Point.X"));
        Assert.Equal(["Geo.Point.ToXML()", "method", "geo_point_to_xml", "ToXML", "to_xml", "toXML", "toXML"], Row(table, "Geo.Point.ToXML()"));
        Assert.Equal(["Geo.Twice(i32)", "method", "geo_twice", "Twice", "twice", "twice", "twice"], Row(table, "Geo.Twice(i32)"));
    }

    [Fact]
    public void Names_takes_the_languages_asked_and_a_filter()
    {
        var larva = Library.Larva;
        // Two languages, and only what starts with the filter.
        string table = larva.Ok("polyglot", "names", "Geo.dll", "--lang", "c, python", "Geo.Point");
        Assert.Equal(["kind", "c", "python"], Lines(table)[0].Split(' ', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(["Geo.Point.Sum()", "method", "geo_point_sum", "sum"], Row(table, "Geo.Point.Sum()"));
        Assert.DoesNotContain("Geo.Color", table);
        Assert.DoesNotContain("Twice", table);

        // `all` is every language; a language named twice is one column.
        string all = larva.Ok("polyglot", "names", "Geo.dll", "--lang", "all,c");
        Assert.Equal(["kind", "c", "csharp", "python", "java", "typescript"], Lines(all)[0].Split(' ', StringSplitOptions.RemoveEmptyEntries));

        // A filter nothing starts with: the heading alone.
        Assert.Single(Lines(larva.Ok("polyglot", "names", "Geo.dll", "--lang", "c", "Nothing")));
    }

    [Fact]
    public void Names_takes_a_java_package_root()
    {
        string table = Library.Larva.Ok("polyglot", "names", "Geo.dll", "--lang", "java", "--java-package", "com.acme");
        Assert.Equal(["Geo", "namespace", "com.acme.geo (GeoFunctions)"], Row(table, "Geo"));
    }

    [Fact]
    public void Names_takes_an_acronym_policy_for_a_language()
    {
        var larva = Library.Larva;
        string words = larva.Ok("polyglot", "names", "Geo.dll", "--lang", "java", "--acronyms", "java=words", "Geo.Point.ToXML");
        Assert.Equal(["Geo.Point.ToXML()", "method", "toXml"], Row(words, "Geo.Point.ToXML()"));
        string keep = larva.Ok("polyglot", "names", "Geo.dll", "--lang", "java", "--acronyms", "java=keep", "Geo.Point.ToXML");
        Assert.Equal(["Geo.Point.ToXML()", "method", "toXML"], Row(keep, "Geo.Point.ToXML()"));
        larva.Ok("polyglot", "names", "Geo.dll", "--lang", "java", "--acronyms", "java=short-upper");

        foreach (string wrong in new[] { "java=loud", "java", "klingon=keep" })
        {
            var (code, output) = larva.Run("polyglot", "names", "Geo.dll", "--acronyms", wrong);
            Assert.Equal(2, code);
            Assert.Contains($"larva polyglot: --acronyms takes <language>=keep|short-upper|words, not `{wrong}`", output);
        }
    }

    [Fact]
    public void Names_of_a_language_that_is_not_known_says_which_are()
    {
        var (code, output) = Library.Larva.Run("polyglot", "names", "Geo.dll", "--lang", "c,cobol");
        Assert.Equal(2, code);
        Assert.Contains("larva polyglot: no language `cobol` (known: c, csharp, python, java, typescript)", output);
    }

    [Fact]
    public void Two_declarations_with_one_name_in_a_language_are_an_error()
    {
        var (folder, larva) = Folder("clash", ("clash.ant", "into namespace Clash\n{\n\tpublic class Box\n\t{\n\t\tpublic GetValue() : i32 { return 1; }\n\t\tpublic getValue() : i32 { return 2; }\n\t}\n}\n"));
        larva.Ok("lib", "-o", "Clash.dll", "clash.ant");
        var (code, output) = larva.Run("polyglot", "names", "Clash.dll", "--lang", "python");
        Assert.Equal(1, code);
        // The table is written all the same; the error names both and the library.
        Assert.Equal(["Clash.Box.getValue()", "method", "get_value"], Row(output, "Clash.Box.getValue()"));
        Assert.Contains("Clash.dll: error PG0101: `Clash.Box.GetValue()` and `Clash.Box.getValue()` both become `get_value` in python", output);

        // Where the names do not meet (C numbers the second one), there is no error.
        Assert.Equal(["Clash.Box.getValue()", "method", "clash_box_get_value_0"], Row(larva.Ok("polyglot", "names", "Clash.dll", "--lang", "c"), "Clash.Box.getValue()"));

        // Nothing is built for a language in which they meet.
        (code, output) = larva.Run("polyglot", "build", "Clash.dll", "--lang", "csharp");
        Assert.Equal(1, code);
        Assert.Contains("Clash.dll: error PG0101: `Clash.Box.GetValue()` and `Clash.Box.getValue()` both become `GetValue` in csharp", output);
        Assert.False(Directory.Exists(Path.Combine(folder, "polyglot")));
    }

    [Fact]
    public void A_library_that_cannot_be_read_is_an_error()
    {
        var (folder, larva) = Folder("unreadable");
        var (code, output) = larva.Run("polyglot", "names", "Missing.lva");
        Assert.Equal(1, code);
        Assert.Contains("larva polyglot: cannot read Missing.lva: ", output);

        File.WriteAllText(Path.Combine(folder, "Junk.lva"), "junk");
        (code, output) = larva.Run("polyglot", "names", "Junk.lva");
        Assert.Equal(1, code);
        Assert.Contains("larva polyglot: cannot read Junk.lva: not a Larva HIR assembly (.lva)", output);

        (code, output) = larva.Run("polyglot", "build", "Junk.lva");
        Assert.Equal(1, code);
        Assert.Contains("larva polyglot: cannot read Junk.lva: not a Larva HIR assembly (.lva)", output);
        Assert.False(Directory.Exists(Path.Combine(folder, "polyglot")), "nothing is built");
    }

    [Fact]
    public void Build_writes_a_folder_for_c_beside_the_library()
    {
        if (!OperatingSystem.IsWindows())
            return; // the folder for C is built with MSVC
        var (folder, larva) = Folder("build-c", ("geo.ant", Geo));
        larva.Ok("lib", "-o", "Geo.dll", "geo.ant");
        string output = larva.Ok("polyglot", "build", "Geo.dll");
        string c = Path.Combine(folder, "polyglot", "c");
        Assert.Contains($"geo.dll, geo.lib, geo.h: Geo for C (", output);
        Assert.Contains($"1 handle types, 1 enums) in {c}", output);
        Assert.True(File.Exists(Path.Combine(c, "geo.dll")), "the native library");
        string header = File.ReadAllText(Path.Combine(c, "geo.h"));
        Assert.Contains("geo_twice", header);
        Assert.Contains("geo_point_sum", header);
        Assert.Contains("GEO_COLOR_RED", header);
        Assert.False(Directory.Exists(Path.Combine(folder, "polyglot", "csharp")), "only C was asked");
    }

    [Fact]
    public void Build_takes_the_languages_the_folder_and_what_to_leave_out()
    {
        if (!OperatingSystem.IsWindows())
            return; // the folder for C is built with MSVC
        var (folder, larva) = Folder("build-both", ("geo.ant", Geo));
        larva.Ok("lib", "-o", "Geo.dll", "geo.ant");
        string output = larva.Ok("polyglot", "build", "Geo.dll", "--lang", "c,csharp", "-o", "out", "--exclude", "Geo.Color", "--exclude", "Geo.Point.ToXML",
            "--csharp-root", "Acme", "--csharp-framework", "net9.0", "-O1");
        string c = Path.Combine(folder, "out", "c"), csharp = Path.Combine(folder, "out", "csharp");
        Assert.Contains("1 handle types, 0 enums) in " + c, output);
        Assert.Contains($"geo_native.dll, Geo.cs, Geo.csproj: Geo for C# (net9.0) in {csharp}", output);

        string header = File.ReadAllText(Path.Combine(c, "geo.h"));
        Assert.Contains("geo_point_sum", header);
        Assert.DoesNotContain("GEO_COLOR_RED", header);
        Assert.DoesNotContain("geo_point_to_xml", header);

        // The other language's folder is whole by itself: its own copy of the native library, named apart from the assembly.
        Assert.True(File.Exists(Path.Combine(csharp, "geo_native.dll")));
        Assert.Contains("net9.0", File.ReadAllText(Path.Combine(csharp, "Geo.csproj")));
        string source = File.ReadAllText(Path.Combine(csharp, "Geo.cs"));
        Assert.Contains("namespace Acme", source);
        Assert.Contains("geo_native", source);
        Assert.DoesNotContain("ToXML", source);
    }

    [Fact]
    public void Build_for_the_other_language_alone_leaves_no_folder_for_c()
    {
        if (!OperatingSystem.IsWindows())
            return; // the x64 back end writes Windows objects
        var (folder, larva) = Folder("build-one", ("geo.ant", Geo));
        larva.Ok("lib", "-o", "Geo.dll", "geo.ant");
        string output = larva.Ok("polyglot", "build", "Geo.dll", "--lang", "csharp", "--backend", "x64");
        string polyglot = Path.Combine(folder, "polyglot");
        Assert.Contains("Geo for C# (net8.0) in " + Path.Combine(polyglot, "csharp"), output);
        Assert.DoesNotContain("Geo for C (", output);
        Assert.Equal(["csharp"], Directory.GetDirectories(polyglot).Select(Path.GetFileName));
        Assert.Equal(["Geo.cs", "Geo.csproj", "geo_native.dll"], Directory.GetFiles(Path.Combine(polyglot, "csharp")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    private const string Shop = """
        import System;
        import System.Web;

        into namespace Shop
        {
            public enum Size { Small, Large }
            public enum Serial : u64 { First = 18446744073709551615 }
            public interface ILabel { Label() : str; }

            /// A cart that adds up its items.
            public class Cart : ILabel
            {
                f64 total;

                public:
                    str Owner { get; set; }
                    Size Kind { get; set; }

                    Dispose() : i32 => 42;

                    new(str owner) { Owner = owner; Kind = Size.Small; }

                    Add(f64 price) : f64
                    {
                        if (price < 0)
                            throw new ArgumentException("a price is not negative");
                        total += price;
                        return total;
                    }

                    f64 Total { get => total; }

                    Label() : str => Owner + ": " + total;

                    static Factorial(i32 n) : i64 => n <= 1 ? 1 : n * Factorial(n - 1);
            }

            public Greet(str a0) : str { return "¡Hola, " + a0 + "!"; }
            public Echo(i32 r) : i32 => r;
            public EchoWide(i64 value) : i64 => value;
            public Join(str a0, str second) : str => a0 + second;
            public EchoSerial(Serial serial) : Serial => serial;
            public Width(i8 value) : i32 => 8;
            public Width(i32 value) : i32 => 32;
            public Touch(i32 value) { }
            public Touch(str value) { }
            public ReadLabel(ILabel label) : str => label.Label();
            public ReadLabel(str label) : str => label;
            public AsLabel(Cart cart) : ILabel => cart;
            public RunHook() : i32 { JsValue.Named("hook").Invoke(); return 9; }
        }

        into namespace Another.Shop
        {
            public Greet(str name) : str => name;
            public class Cart { }
            public class String { }
            public class Math { }
        }

        """;

    /// <summary>Node, when it is on the PATH.</summary>
    private static string? Node() => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
        .Where(d => d.Length > 0).SelectMany(d => new[] { Path.Combine(d, "node.exe"), Path.Combine(d, "node") }).FirstOrDefault(File.Exists);

    /// <summary>Runs a script with Node in a folder: its exit code and what it wrote.</summary>
    internal static (int Code, string Output) RunNode(string node, string folder, string script)
    {
        var start = new System.Diagnostics.ProcessStartInfo(node, script.Length > 0 ? [script] : []) { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
        using var process = System.Diagnostics.Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, (output + errors.Result).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Build_for_javascript_writes_a_module_over_webassembly_that_node_uses()
    {
        var (folder, larva) = Folder("build-js", ("shop.ant", Shop));
        larva.Ok("lib", "-o", "Shop.dll", "shop.ant");
        var (code, output) = larva.Run("polyglot", "build", "Shop.dll", "--lang", "js");
        if (code != 0 && output.Contains("no wasm-ld"))
            return; // no LLVM here: the library is not built for WebAssembly
        Assert.True(code == 0, output);
        string polyglot = Path.Combine(folder, "polyglot"), js = Path.Combine(polyglot, "js");
        Assert.Contains($"shop.wasm, shop.js, shop.d.ts, shop.runtime.js: Shop for JavaScript (", output);
        Assert.Equal(["js"], Directory.GetDirectories(polyglot).Select(Path.GetFileName)); // no native library
        Assert.Equal(["shop.d.ts", "shop.js", "shop.runtime.js", "shop.wasm"], Directory.GetFiles(js).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        string declarations = File.ReadAllText(Path.Combine(js, "shop.d.ts")).ReplaceLineEndings("\n");
        Assert.Contains("/** A cart that adds up its items. */\nexport declare class $shop$Cart extends LarvaObject {\n    constructor(owner: string);", declarations);
        Assert.Contains("    add(price: number): number;", declarations);
        Assert.Contains("    static factorial(n: number): bigint;", declarations);
        Assert.Contains("export declare function $shop$greet(a0: string): string;", declarations);
        Assert.Contains("export declare class $another$shop$String extends LarvaObject", declarations);
        Assert.Contains("export declare class $another$shop$Math extends LarvaObject", declarations);

        if (Node() is not { } node)
            return;
        // Expose a count of live temporary text buffers while leaving the actual Wasm runtime in use.
        string runtime = Path.Combine(js, "shop.runtime.js");
        File.Move(runtime, Path.Combine(js, "shop.actual-runtime.js"));
        File.WriteAllText(runtime, """
            import { run as actualRun } from "./shop.actual-runtime.js";
            export const texts = new Set();
            export async function run(options) {
                const runtime = await actualRun(options);
                return {
                    ...runtime,
                    text(value) {
                        const text = runtime.text(value);
                        texts.add(BigInt(text[0]));
                        return text;
                    },
                    free(at) {
                        texts.delete(at);
                        runtime.free(at);
                    },
                };
            }
            """);
        File.WriteAllText(Path.Combine(js, "use.mjs"), """
            import assert from "node:assert/strict";
            import { texts } from "./shop.runtime.js";
            import { $shop$Cart as Cart, $another$shop$Cart as OtherCart, $another$shop$String as ShopString, $another$shop$Math as ShopMath,
                Size, Serial, $shop$greet as greet, echoWide,
                $another$shop$greet as otherGreet, LarvaError, echo, echoSerial, width, touch, readLabel, asLabel, runHook, join } from "./shop.js";
            const cart = new Cart("Ana");
            cart.add(2.5);
            cart.kind = Size.Large;
            console.log(cart.add(1), cart.total, cart.owner, cart.kind, cart.label());
            console.log(Cart.factorial(20), greet("José"));
            try { cart.add(-1); } catch (e) { console.log(e instanceof LarvaError, e.type, e.message); }
            new ShopString().dispose();
            new ShopMath().dispose();
            assert.equal(echoWide(12.75), 12n);
            assert.equal(echo(33), 33);
            assert.equal(join("a", "b"), "ab");
            assert.equal(texts.size, 0);
            assert.throws(() => join("allocated", null), TypeError);
            assert.equal(texts.size, 0);
            assert.equal(otherGreet("hi"), "hi");
            new OtherCart().dispose();
            assert.equal(echoSerial(Serial.First), 18446744073709551615n);
            assert.equal(width(127), 8);
            assert.equal(width(1000), 32);
            assert.throws(() => width(1.25), TypeError);
            assert.equal(touch(1), undefined);
            assert.equal(touch(""), undefined);
            assert.equal(readLabel(cart), "Ana: 3.5");
            assert.equal(readLabel("text"), "text");
            const wrapped = asLabel(cart);
            assert.ok(wrapped instanceof Cart);
            assert.equal(wrapped.label(), "Ana: 3.5");
            wrapped.dispose();
            globalThis.hook = () => { assert.throws(() => cart.add(-1), LarvaError); };
            assert.equal(runHook(), 9);
            assert.equal(cart.$dispose(), 42);
            cart[Symbol.dispose]();
            try { cart.label(); } catch (e) { console.log(e.constructor.name, e.message); }
            try { new Cart(null); } catch (e) { console.log(e.constructor.name, e.message); }
            """);
        var (ran, written) = RunNode(node, js, "use.mjs");
        Assert.True(ran == 0, written);
        Assert.Equal("""
            3.5 3.5 Ana 1 Ana: 3.5
            2432902008176640000n ¡Hola, José!
            true System.ArgumentException a price is not negative
            TypeError this $shop$Cart was disposed
            TypeError owner: a string is needed, not null

            """.ReplaceLineEndings("\n"), written);
    }

    [Fact]
    public void A_program_for_the_web_uses_javascript_and_elsewhere_stops_where_it_does()
    {
        const string program = """
            import System;
            import System.Web;

            into namespace Page
            {
                Main()
                {
                    JsValue list = JsValue.Eval("[3, 1, 2]");
                    list.Call("sort");
                    Console.WriteLine(list.Call("join", JsValue.From("-")).ToString() + " " + list.Get("length").AsInt());
                    JsValue twice = JsValue.Function(args => JsValue.From(args[0].AsNumber() * 2));
                    Console.WriteLine(list.Call("map", twice).ToString());
                    Console.WriteLine(JsValue.Named("Math").Call("max", JsValue.From(4), JsValue.From(9)).AsNumber());
                    try { JsValue.Eval("null").Get("x"); }
                    catch (JsException e) { Console.WriteLine("JsException " + (e.Thrown.Get("name").ToString())); }
                    Console.WriteLine(JsValue.From("text").Kind + " " + JsValue.Undefined.IsNullish + " " + JsValue.From(0).AsBool());
                    JsValue obj = JsValue.Eval("Object.create({x: undefined}, {y: {get() { throw new Error('getter'); }}})");
                    Console.WriteLine(obj.Has("x") + " " + obj.Has("y") + " " + obj.Has("z"));
                    JsValue original = JsValue.Eval("globalThis.original = Object.create(null)");
                    try { JsValue.Eval("throw original"); }
                    catch (JsException e) { Console.WriteLine(e.Message + " " + e.Thrown.Same(original)); }
                    try { JsValue.Eval("throw { get message() { throw new Error('failed to format'); } }"); }
                    catch (JsException e) { Console.WriteLine(e.Message); }
                    JsValue target = JsValue.Eval("new EventTarget()");
                    Element element = new Element(target);
                    EventSubscription first = element.On("ping", e => Console.WriteLine("first"));
                    element.On("ping", e => Console.WriteLine("second"));
                    target.Call("dispatchEvent", JsValue.Named("Event").New(JsValue.From("ping")));
                    first.Dispose();
                    first.Dispose();
                    target.Call("dispatchEvent", JsValue.Named("Event").New(JsValue.From("ping")));
                }
            }

            """;
        var (folder, larva) = Folder("web-js", ("page.ant", program));

        // Elsewhere, JavaScript stops the program with what to do.
        if (OperatingSystem.IsWindows())
        {
            larva.Ok("build", "-o", "page.exe", "page.ant");
            var (stopped, said) = RunNode(Path.Combine(folder, "page.exe"), folder, "");
            Assert.Equal(101, stopped);
            Assert.Contains("larva panic: JavaScript is reached only from WebAssembly (build with --target wasm-llvm)", said);
        }

        var (code, output) = larva.Run("build", "--target", "wasm-llvm", "-o", "page.js", "page.ant");
        if (code != 0 && output.Contains("no wasm-ld"))
            return;
        Assert.True(code == 0, output);
        if (Node() is not { } node)
            return;
        var (ran, written) = RunNode(node, folder, "page.js");
        Assert.True(ran == 0, written);
        Assert.Equal("1-2-3 3\n2,4,6\n9\nJsException TypeError\nString true false\ntrue true false\neval: JavaScript exception true\neval: JavaScript exception\nfirst\nsecond\nsecond\n", written);
    }

    [Fact]
    public void Build_does_not_build_the_languages_that_only_have_names()
    {
        var (folder, larva) = Library;
        var (code, output) = larva.Run("polyglot", "build", "Geo.dll", "--lang", "c,python");
        Assert.Equal(2, code);
        Assert.Contains("larva polyglot build: `python` is not built yet (c, csharp and js are; larva polyglot names shows the others' names)", output);
        Assert.False(Directory.Exists(Path.Combine(folder, "polyglot")));

        // A second library, or something that is neither a library nor a project.
        (code, output) = larva.Run("polyglot", "build", "Geo.dll", "Geo.dll");
        Assert.Equal(2, code);
        Assert.StartsWith(UsageStart, output);
        (code, output) = larva.Run("polyglot", "build", "--fast");
        Assert.Equal(2, code);
        Assert.StartsWith(UsageStart, output);
    }

    [Fact]
    public void Build_without_a_library_builds_the_library_project_of_the_folder()
    {
        if (!OperatingSystem.IsWindows())
            return; // the folder for C is built with MSVC
        var world = ProjectWorld.Shared;
        string queen = world.Project("geo-project", "queen 1.0;\n\nchunk PROJ:\n   name: Geo,\n   type: library\n", ("geo.ant", Geo));
        string folder = Path.GetDirectoryName(queen)!;
        string output = world.In(folder).Ok("polyglot", "build");
        // The project compiled into a library first (under obj), then its folder for C under bin.
        Assert.Contains(Path.Combine(folder, "obj", "polyglot", "Geo.lva") + ": 3 types", output);
        string c = Path.Combine(folder, "bin", "polyglot", "c");
        Assert.Contains("geo.dll, geo.lib, geo.h: Geo for C (", output);
        Assert.Contains(" in " + c, output);
        Assert.True(File.Exists(Path.Combine(c, "geo.h")));
        Assert.True(File.Exists(Path.Combine(c, "geo.dll")));
    }

    [Fact]
    public void Build_of_a_folder_without_a_project_shows_the_usage()
    {
        var (_, larva) = Folder("no-project");
        var (code, output) = larva.Run("polyglot", "build");
        Assert.Equal(2, code);
        Assert.StartsWith(UsageStart, output);
    }

    [Fact]
    public void Build_of_a_project_that_is_not_a_library_is_an_error()
    {
        var world = ProjectWorld.Shared;
        string queen = world.Project("not-a-library", "queen 1.0;\n\nchunk PROJ:\n   name: app,\n   type: exe\n", ("Program.ant", ProjectWorld.Program()));
        string folder = Path.GetDirectoryName(queen)!;
        // The project named by its file, by its folder, or not at all.
        foreach (string[] arguments in new string[][] { ["polyglot", "build", "project.queen"], ["polyglot", "build", folder], ["polyglot", "build"] })
        {
            var (code, output) = world.In(folder).Run(arguments);
            Assert.Equal(1, code);
            Assert.Contains("larva polyglot build: project.queen is not a library project", output);
        }
        Assert.False(Directory.Exists(Path.Combine(folder, "bin")));
    }

    [Fact]
    public void Build_of_a_project_with_errors_shows_them()
    {
        var world = ProjectWorld.Shared;
        // The project file's own errors.
        string wrong = world.Project("wrong-project", "queen 1.0;\n\nchunk PROJ:\n   name: Geo,\n   type: nonsense\n", ("geo.ant", Geo));
        var (code, output) = world.In(Path.GetDirectoryName(wrong)!).Run("polyglot", "build");
        Assert.Equal(1, code);
        Assert.Contains("project.queen(5,10): error QN124", output);

        // Its sources' errors: no library, nothing built.
        string broken = world.Project("broken-project", "queen 1.0;\n\nchunk PROJ:\n   name: Geo,\n   type: library\n", ("geo.ant", "into namespace Geo { public F() : i32 { return nope; } }\n"));
        (code, output) = world.In(Path.GetDirectoryName(broken)!).Run("polyglot", "build");
        Assert.Equal(1, code);
        Assert.Contains("geo.ant(1,48): error AN2033: unknown name `nope`", output);
        Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(broken)!, "bin")));
    }

    [Fact]
    public void Build_with_a_core_library_that_is_not_there_is_an_error()
    {
        var world = ProjectWorld.Shared;
        string queen = world.Project("coreless", "queen 1.0;\n\nchunk PROJ:\n   name: Geo,\n   type: library\n", ("geo.ant", Geo));
        var (code, output) = world.In(Path.GetDirectoryName(queen)!).Run("polyglot", "build", "--core", "nowhere");
        Assert.Equal(1, code);
        Assert.Contains("larva: System.Core not found", output);
    }
}
