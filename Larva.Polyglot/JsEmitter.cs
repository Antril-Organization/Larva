using System.Numerics;
using System.Text;
using Larva.Hir.Services;
using Larva.Hir;

namespace Larva.Polyglot
{
    /// <summary>
    /// The face of a library for JavaScript (<c>larva polyglot build --lang js</c>): an ES module over the library built for
    /// WebAssembly. Its classes hold handles of the library's objects (given back when JavaScript lets them go, or at
    /// <c>dispose()</c>), its functions call the shims' exports, and an error of the library is thrown as a
    /// <c>LarvaError</c> with the message and the type of the library's exception. Names are TypeScript's
    /// (<see cref="TypeScriptRules"/>): an overload set is one function that picks the overload by its arguments.
    /// <para>
    /// What crosses: numbers (64-bit integers as <c>bigint</c>; a number is accepted for them), <c>bool</c>, text, enums
    /// (their numbers, and an object with their names), and objects of the classes and interfaces it offers. Members that
    /// take or give other things (values, arrays, lists, optionals, pointers, functions) are left out, and said so in
    /// <see cref="Skipped"/>.
    /// </para>
    /// </summary>
    public sealed class JsEmitter
    {
        private const TargetLanguage TS = TargetLanguage.TypeScript;

        private readonly PolyglotModel model;
        private readonly CLibrary api;
        private readonly string p;
        private readonly StringBuilder js = new();
        private readonly StringBuilder dts = new();
        private readonly Dictionary<PolyglotMember, List<CExport>> byMember = [];

        private static readonly HashSet<string> ModuleReserved = [
            "LarvaError", "LarvaObject", "run", "Error", "Symbol", "FinalizationRegistry", "Number",
            "BigInt", "TypeError", "Map", "Object", "String", "Math", "Infinity", "NaN", "undefined",
        ];

        private readonly Dictionary<PolyglotType, string> typeNames = [];
        private readonly Dictionary<(PolyglotType, string), string> functionNames = [];

        /// <summary>The members left out, as <c>Calc.Shapes.Area(Point[])</c>: what JavaScript cannot call yet.</summary>
        public List<string> Skipped { get; } = [];

        private JsEmitter(PolyglotModel model, CLibrary api)
        {
            this.model = model;
            this.api = api;
            p = api.Prefix;
            foreach (var e in api.Exports.Where(e => e.Member is not null))
            {
                if (!byMember.TryGetValue(e.Member!, out var list))
                    byMember[e.Member!] = list = [];
                list.Add(e);
            }
        }

        /// <summary>
        /// The module (<c>NAME.js</c>, loading <paramref name="runtime"/>, the runtime and loader of <c>NAME.wasm</c>) and its
        /// declarations (<c>NAME.d.ts</c>).
        /// </summary>
        public static (string Module, string Declarations, IReadOnlyList<string> Skipped) Write(PolyglotModel model, CLibrary api, string runtime, string version)
        {
            var emitter = new JsEmitter(model, api);
            emitter.Run(runtime, version);
            return (emitter.js.ToString(), emitter.dts.ToString(), emitter.Skipped);
        }

        // ── How values cross ─────────────────────────────────────────────────────────────────────────────────────────

        private static Primitive PrimitiveOf(Cross x) => ((PrimitiveType)(x.Global ?? x.Library)).Kind;

        private string Name(PolyglotType type) => typeNames[type];

        private static Primitive EnumAbi(PolyglotType type) => ((PrimitiveType)type.Source.Definition.Underlying!).Kind;

        private static bool Wide(Primitive kind) => kind is Primitive.I64 or Primitive.U64;

        /// <summary>Whether JavaScript can pass or receive it.</summary>
        private bool Crosses(Cross x) => x.Kind switch
        {
            CrossKind.Void or CrossKind.Enum or CrossKind.Text => true,
            CrossKind.Number => PrimitiveOf(x) is not (Primitive.I128 or Primitive.U128 or Primitive.I256 or Primitive.U256 or Primitive.F16 or Primitive.F128 or Primitive.F256),
            CrossKind.Handle => x.Target is { } t && Offered(t),
            _ => false,
        };

        private bool Callable(CExport e) => e.Arguments.All(a => Crosses(a.Cross)) && (e.Returns is null || Crosses(e.Returns));

        /// <summary>The TypeScript type of a value.</summary>
        private string Ts(Cross x) => x.Kind switch
        {
            CrossKind.Number => PrimitiveOf(x) == Primitive.Bool ? "boolean" : Wide(PrimitiveOf(x)) ? "bigint" : "number",
            CrossKind.Enum => Name(x.Target!),
            CrossKind.Text => x.Nullable ? "string | null" : "string",
            CrossKind.Handle => Name(x.Target!) + (x.Nullable ? " | null" : ""),
            _ => "unknown",
        };

        private string TsParameter(Cross x) => x.Kind == CrossKind.Number && Wide(PrimitiveOf(x)) ? "bigint | number" : Ts(x);

        /// <summary>The test an argument passes when it can be this parameter (an overload set picks with it).</summary>
        private string Test(Cross x, string a) => x.Kind switch
        {
            CrossKind.Number when PrimitiveOf(x) == Primitive.Bool => $"typeof {a} === \"boolean\"",
            CrossKind.Number when PrimitiveOf(x) is Primitive.F32 or Primitive.F64 => $"typeof {a} === \"number\"",
            CrossKind.Number => IntegerTest(PrimitiveOf(x), a, acceptNumber: true),
            CrossKind.Enum => IntegerTest(EnumAbi(x.Target!), a, acceptNumber: false),
            CrossKind.Text => x.Nullable ? $"({a} === null || typeof {a} === \"string\")" : $"typeof {a} === \"string\"",
            CrossKind.Handle => x.Nullable ? $"({a} === null || __is({a}, {Name(x.Target!)}))" : $"__is({a}, {Name(x.Target!)})",
            _ => "false",
        };

        private static string IntegerTest(Primitive kind, string value, bool acceptNumber)
        {
            var bound = BigInteger.One << (kind.Bits() - (kind.IsSigned() ? 1 : 0));
            var min = kind.IsSigned() ? -bound : BigInteger.Zero;
            string number = $"Number.isInteger({value}) && {value} >= {min} && {value} < {bound}";
            if (!Wide(kind))
                return $"({number})";
            string bigint = $"typeof {value} === \"bigint\" && {value} >= {min}n && {value} < {bound}n";
            return acceptNumber ? $"(({bigint}) || ({number}))" : $"({bigint})";
        }

        private bool Offered(PolyglotType type) => type.Source.Arity == 0 && !type.Source.IsValue
            && (api.Handles.Any(h => h.Name == type.Names[TargetLanguage.C]) || api.Enums.Any(e => e.Name == type.Names[TargetLanguage.C])
                || type.IsModule || type.Source.IsStatic);

        // ── Calls ────────────────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The body that calls <paramref name="e"/> with the JavaScript values <paramref name="arguments"/> (<c>this</c> for
        /// the object), and returns what it gives (<paramref name="adopt"/>: a constructor keeps the handle instead).
        /// </summary>
        private void Call(StringBuilder t, string indent, CExport e, IReadOnlyList<string> arguments, bool adopt = false)
        {
            var native = new List<string>();
            var texts = new List<string>();
            var prepare = new StringBuilder();
            for (int i = 0; i < e.Arguments.Count; i++)
            {
                var x = e.Arguments[i].Cross;
                string a = arguments[i], n = "a" + i;
                switch (x.Kind)
                {
                    case CrossKind.Number:
                        native.Add(PrimitiveOf(x) == Primitive.Bool ? $"({a} ? 1 : 0)" : Wide(PrimitiveOf(x)) ? $"__wide({a})" : a);
                        break;
                    case CrossKind.Enum:
                        native.Add($"__enum({a}, {IntegerTest(EnumAbi(x.Target!), a, acceptNumber: false)}, \"{e.Arguments[i].Name}\")");
                        break;
                    case CrossKind.Text:
                        prepare.Append($"{indent}    [{n}, {n}_length] = __text({a}, {(x.Nullable ? "true" : "false")}, \"{e.Arguments[i].Name}\");\n");
                        texts.Add(n);
                        native.Add(n);
                        native.Add($"{n}_length");
                        break;
                    default: // a handle
                        native.Add(a == "this" ? "__self(this)" : $"__handle({a}, {Name(x.Target!)}, {(x.Nullable ? "true" : "false")}, \"{e.Arguments[i].Name}\")");
                        break;
                }
            }
            native.Add("__error");
            if (texts.Count > 0)
            {
                foreach (var n in texts)
                    t.Append($"{indent}let {n} = 0n, {n}_length;\n");
                t.Append($"{indent}try {{\n{prepare}");
            }
            string inner = texts.Count > 0 ? indent + "    " : indent;
            t.Append($"{inner}__clear();\n");
            t.Append($"{inner}const r = __x.{e.Name}({string.Join(", ", native)});\n");
            t.Append($"{inner}__check();\n");
            if (adopt)
                t.Append($"{inner}return r;\n");
            else if (e.Returns is { } returns)
                t.Append($"{inner}return {Convert(returns)};\n");
            else
                t.Append($"{inner}return;\n");
            if (texts.Count > 0)
                t.Append($"{indent}}} finally {{\n{string.Concat(texts.Select(n => $"{indent}    __free({n});\n"))}{indent}}}\n");
        }

        /// <summary>The JavaScript value of a result <c>r</c>.</summary>
        private string Convert(Cross x) => x.Kind switch
        {
            CrossKind.Number => PrimitiveOf(x) switch
            {
                Primitive.Bool => "r !== 0",
                Primitive.U32 => "r >>> 0",
                Primitive.U64 => "BigInt.asUintN(64, r)",
                _ => "r",
            },
            CrossKind.Enum => EnumAbi(x.Target!) switch
            {
                Primitive.I8 => "(r << 24) >> 24",
                Primitive.I16 => "(r << 16) >> 16",
                Primitive.U32 => "r >>> 0",
                Primitive.U64 => "BigInt.asUintN(64, r)",
                _ => "r",
            },
            CrossKind.Text => x.Nullable ? "__take(r)" : "__take(r) ?? \"\"",
            _ => $"__wrap(r, {Name(x.Target!)})",
        };

        /// <summary>
        /// One JavaScript function for a set of exports (an overload set, or a getter): the export whose parameters the
        /// arguments fit, by their count and then by their kinds.
        /// </summary>
        private void Dispatch(StringBuilder t, string indent, IReadOnlyList<CExport> exports, string what, bool self, bool adopt = false)
        {
            if (exports.Count == 1)
            {
                var only = exports[0];
                var given = only.Arguments.Where(a => !(self && a.Name == "self")).Select((_, i) => $"args[{i}]").ToList();
                Call(t, indent, only, self ? ["this", .. given] : given, adopt);
                return;
            }
            foreach (var e in exports)
            {
                var own = e.Arguments.Where(a => !(self && a.Name == "self")).ToList();
                var tests = new List<string> { $"args.length === {own.Count}" };
                tests.AddRange(own.Select((a, i) => Test(a.Cross, $"args[{i}]")));
                t.Append($"{indent}if ({string.Join(" && ", tests)}) {{\n");
                var arguments = own.Select((_, i) => $"args[{i}]").ToList();
                Call(t, indent + "    ", e, self ? ["this", .. arguments] : arguments, adopt);
                t.Append($"{indent}}}\n");
            }
            t.Append($"{indent}throw new TypeError(\"{what}: no overload takes these arguments\");\n");
        }

        /// <summary>The JavaScript names of an export's parameters (without <c>self</c>).</summary>
        private static List<string> Parameters(CExport e, bool self)
        {
            var names = new List<string>();
            foreach (var (name, _) in e.Arguments)
            {
                if (self && name == "self")
                    continue;
                string n = TargetRules.For(TS).Escape(name, NameKind.Parameter);
                while (names.Contains(n))
                    n += "$";
                names.Add(n);
            }
            return names;
        }

        private string Signature(CExport e, bool self) =>
            string.Join(", ", e.Arguments.Where(a => !(self && a.Name == "self")).Select((a, i) => $"{Parameters(e, self)[i]}: {TsParameter(a.Cross)}"));

        // ── Declarations ─────────────────────────────────────────────────────────────────────────────────────────────

        private void Run(string runtime, string version)
        {
            string head = $"// {model.Assembly.Name} {version}: generated by larva polyglot. Do not edit.\n";
            js.Append(head);
            dts.Append(head);
            js.Append($$"""
                import { run } from "./{{runtime}}";

                const __larva = await run({ library: true });
                const __x = __larva.exports;
                const __error = BigInt(__larva.alloc(8));
                const __HANDLE = Symbol("larva handle");
                const __released = new FinalizationRegistry(handle => __x.{{p}}_release(handle));

                /** An exception of the library: its message, and the full name of its type (`System.ArgumentException`). */
                export class LarvaError extends Error {
                    constructor(message, type) {
                        super(message);
                        this.name = type.slice(type.lastIndexOf(".") + 1);
                        this.type = type;
                    }
                }

                /** An object of the library: JavaScript holds it until it lets it go (or until dispose()). */
                export class LarvaObject {
                    constructor(token, handle) {
                        if (token !== __HANDLE) throw new TypeError("an object of the library is made by its constructors");
                        this.__handle = handle;
                        __released.register(this, handle, this);
                    }
                    /** Lets the library's object go now (it may be collected); this object is unusable after. */
                    dispose() {
                        if (this.__handle === 0n) return;
                        __released.unregister(this);
                        __x.{{p}}_release(this.__handle);
                        this.__handle = 0n;
                    }
                    [Symbol.dispose]() { this.dispose(); }
                }

                const __clear = () => __larva.view().setBigUint64(Number(__error), 0n, true);
                const __check = () => {
                    const error = __larva.view().getBigUint64(Number(__error), true);
                    if (error === 0n) return;
                    __clear();
                    try {
                        const message = __take(__x.{{p}}_error_message(error)) ?? "";
                        const type = __take(__x.{{p}}_error_type(error)) ?? "System.Exception";
                        throw new LarvaError(message, type);
                    } finally {
                        __x.{{p}}_release(error);
                    }
                };
                const __self = object => {
                    if (object.__handle === 0n) throw new TypeError(`this ${object.constructor.name} was disposed`);
                    return object.__handle;
                };
                const __enum = (value, fits, name) => {
                    if (!fits) throw new TypeError(`${name}: expected an enum value within its integer range`);
                    return value;
                };
                const __wide = value => typeof value === "bigint" ? value : BigInt(Math.trunc(value));
                const __text = (value, nullable, name) => {
                    if (value === null || value === undefined) {
                        if (!nullable) throw new TypeError(`${name}: a string is needed, not ${value}`);
                        return [0n, 0n];
                    }
                    const [at, length] = __larva.text(String(value));
                    return [BigInt(at), BigInt(length)];
                };
                const __free = at => { if (at !== 0n) __larva.free(at); };
                const __take = at => {
                    if (at === 0n) return null;
                    const value = __larva.read(at);
                    __x.{{p}}_string_free(at);
                    return value;
                };
                const __interfaces = new Map();
                const __linkInterfaces = (type, interfaces) => {
                    const prototype = type.prototype;
                    __interfaces.set(prototype, interfaces);
                    // An explicit implementation can be called through the interface shim.
                    for (const iface of interfaces)
                        for (const key of Object.getOwnPropertyNames(iface.prototype))
                            if (!(key in prototype))
                                Object.defineProperty(prototype, key, Object.getOwnPropertyDescriptor(iface.prototype, key));
                };
                const __is = (value, type) => {
                    if (value instanceof type) return true;
                    if (!(value instanceof LarvaObject)) return false;
                    return __implements(Object.getPrototypeOf(value), type);
                };
                const __implements = (prototype, type) => {
                    for (; prototype !== null; prototype = Object.getPrototypeOf(prototype))
                        if (__interfaces.get(prototype)?.includes(type)) return true;
                    return false;
                };
                const __handle = (value, type, nullable, name) => {
                    if (value === null || value === undefined) {
                        if (!nullable) throw new TypeError(`${name}: a ${type.name} is needed, not ${value}`);
                        return 0n;
                    }
                    if (!__is(value, type)) throw new TypeError(`${name}: a ${type.name} is needed`);
                    if (value.__handle === 0n) throw new TypeError(`${name}: the ${type.name} was disposed`);
                    return value.__handle;
                };
                // The class of an object the library gives: the most derived one JavaScript knows (see __classes).
                const __wrap = (handle, type) => {
                    if (handle === 0n) return null;
                    const known = __classes[__x.{{p}}_type_of(handle)];
                    return new (known !== undefined && (known === type || known.prototype instanceof type || __implements(known.prototype, type)) ? known : type)(__HANDLE, handle);
                };


                """);
            dts.Append("""
                /** An exception of the library: its message, and the full name of its type (`System.ArgumentException`). */
                export declare class LarvaError extends Error {
                    readonly type: string;
                }

                /** An object of the library: JavaScript holds it until it lets it go (or until dispose()). */
                export declare class LarvaObject {
                    protected constructor();
                    /** Lets the library's object go now (it may be collected); this object is unusable after. */
                    dispose(): void;
                    [Symbol.dispose](): void;
                }


                """);
            // Base classes first: a class extends one declared before it.
            var types = model.Types.Where(Offered).ToList();
            AllocateNames(types);
            var ordered = new List<PolyglotType>();
            void Add(PolyglotType type)
            {
                if (ordered.Contains(type))
                    return;
                if (Base(type) is { } b)
                    Add(b);
                ordered.Add(type);
            }
            foreach (var type in types)
                Add(type);
            foreach (var type in ordered)
                Type(type);
            foreach (var type in ordered.Where(t => !t.IsModule && !t.Source.IsEnum && !t.Source.IsStatic))
            {
                var interfaces = Interfaces(type).Select(Name).ToList();
                if (interfaces.Count == 0)
                    continue;
                string name = Name(type);
                js.Append($"__linkInterfaces({name}, [{string.Join(", ", interfaces)}]);\n");
                dts.Append($"export interface {name} extends {string.Join(", ", interfaces)} {{}}\n");
            }
            // The classes by the number the library gives an object (its type_of).
            js.Append($"const __classes = [{string.Join(", ", api.Classes.Select(c => Offered(c) && !c.Source.IsInterface && !c.IsModule ? Name(c) : "undefined"))}];\n");
        }

        private void AllocateNames(List<PolyglotType> types)
        {
            var exports = new List<(PolyglotType Type, string? Member, string Name)>();
            foreach (var type in types)
            {
                if (!type.IsModule)
                    exports.Add((type, null, type.Names[TS]));
                else
                    exports.AddRange(type.Members.Where(m => m.Names[TS].Length > 0 &&
                        (m.Kind == NameKind.Constant ? Literal(m) is not null :
                            byMember.TryGetValue(m, out var entries) && entries.Any(e => e.Role == ExportRole.Method && Callable(e))))
                        .Select(m => m.Names[TS][0]).Distinct().Select(n => (type, (string?)n, n)));
            }
            var counts = exports.GroupBy(e => e.Name).ToDictionary(g => g.Key, g => g.Count());
            var used = counts.Keys.ToHashSet();
            used.UnionWith(ModuleReserved);
            foreach (var (type, member, original) in exports)
            {
                string name = original;
                if (counts[original] > 1 || original.StartsWith("__", StringComparison.Ordinal)
                    || ModuleReserved.Contains(original))
                {
                    string prefix = type.Namespaces[TS].Replace('/', '$').Replace('-', '$');
                    name = "$" + prefix + "$" + original;
                    while (!used.Add(name))
                        name += "$";
                }
                if (member is null)
                    typeNames.Add(type, name);
                else
                    functionNames.Add((type, member), name);
            }
        }

        private IEnumerable<PolyglotType> Interfaces(PolyglotType type)
        {
            var found = new HashSet<CatalogType>();
            void Add(CatalogType source)
            {
                if (source.Base is { } b)
                    Add(b);
                foreach (var iface in source.Interfaces)
                    if (found.Add(iface))
                        Add(iface);
            }
            Add(type.Source);
            return model.Types.Where(t => t.Source.IsInterface && typeNames.ContainsKey(t) && found.Contains(t.Source));
        }

        private PolyglotType? Base(PolyglotType type) =>
            type.Source.Base is { } b && model.Types.FirstOrDefault(t => t.Source == b) is { } baseType && Offered(baseType) && !baseType.IsModule ? baseType : null;

        private void Doc(StringBuilder t, string? doc, string indent)
        {
            if (string.IsNullOrWhiteSpace(doc))
                return;
            t.Append($"{indent}/** {doc.Trim().ReplaceLineEndings(" ").Replace("*/", "* /")} */\n");
        }

        private void Type(PolyglotType type)
        {
            var source = type.Source;
            if (source.IsEnum)
            {
                Enum(type);
                return;
            }
            if (type.IsModule)
            {
                Functions(type);
                return;
            }
            string name = Name(type);
            if (source.IsStatic)
            {
                // A static class: a class of static members, never made.
                Doc(js, source.Doc, "");
                Doc(dts, source.Doc, "");
                js.Append($"export class {name} {{\n    constructor() {{ throw new TypeError(\"{name} is static: it has no objects\"); }}\n");
                dts.Append($"export declare class {name} {{\n    private constructor();\n");
                Constants(type, "class");
                Members(type, instance: false);
                js.Append("}\n\n");
                dts.Append("}\n\n");
                return;
            }
            string @base = Base(type) is { } b ? Name(b) : "LarvaObject";
            Doc(js, source.Doc, "");
            Doc(dts, source.Doc, "");
            js.Append($"export class {name} extends {@base} {{\n");
            dts.Append($"export declare class {name} extends {@base} {{\n");

            // Constructors: the library's (an overload set), or its implicit one; an interface has none JavaScript calls.
            var constructors = type.Members.Where(m => m.Kind == NameKind.Constructor && byMember.ContainsKey(m))
                .SelectMany(m => byMember[m]).ToList();
            foreach (var left in constructors.Where(e => !Callable(e)))
                Skipped.Add(left.Member?.Display ?? left.Name);
            constructors = constructors.Where(Callable).ToList();
            if (constructors.Count == 0 && api.Exports.FirstOrDefault(e => e.Role == ExportRole.Constructor && e.Owner == type) is { } implicitNew)
                constructors.Add(implicitNew);
            js.Append("    constructor(...args) {\n");
            js.Append("        if (args[0] === __HANDLE) { super(__HANDLE, args[1]); return; }\n");
            if (constructors.Count == 0 || source.IsInterface || source.IsAbstract)
                js.Append($"        throw new TypeError(\"{name} is not made from JavaScript: the library gives it\");\n");
            else
            {
                js.Append("        super(__HANDLE, (() => {\n");
                Dispatch(js, "            ", constructors, $"new {name}", self: false, adopt: true);
                js.Append("        })());\n");
                foreach (var c in constructors)
                    dts.Append($"    constructor({Signature(c, self: false)});\n");
            }
            if (constructors.Count == 0 || source.IsInterface || source.IsAbstract)
                dts.Append("    protected constructor();\n");
            js.Append("    }\n");
            Constants(type, "class");
            Members(type, instance: true);
            Members(type, instance: false);
            js.Append("}\n\n");
            dts.Append("}\n\n");
        }

        // JavaScript forbids static "prototype". Shift the dollar-prefixed names too so the replacement stays unique.
        private static string StaticMemberName(string name) => name.TrimStart('$') == "prototype" ? "$" + name : name;

        /// <summary>The members of a class: its instance ones, or its static ones.</summary>
        private void Members(PolyglotType type, bool instance)
        {
            foreach (var group in type.Members.Where(m => m.Kind != NameKind.Constructor && byMember.ContainsKey(m) && m.Source.IsStatic != instance)
                .GroupBy(m => m.Names[TS].FirstOrDefault() ?? ""))
            {
                string name = group.Key;
                if (!instance)
                    name = StaticMemberName(name);
                else if (name.TrimStart('$') is "dispose" or "__handle" or "constructor")
                    name = "$" + name;
                if (name.Length == 0)
                    continue;
                var exports = group.SelectMany(m => byMember[m]).ToList();
                foreach (var left in exports.Where(e => e.Role is not (ExportRole.Method or ExportRole.Getter or ExportRole.Setter) || !Callable(e)))
                    Skipped.Add(left.Member?.Display ?? left.Name);
                exports = exports.Where(e => (e.Role is ExportRole.Method or ExportRole.Getter or ExportRole.Setter) && Callable(e)).ToList();
                if (exports.Count == 0)
                    continue;
                string modifier = instance ? "" : "static ";
                var member = group.First();
                Doc(js, member.Source.Doc, "    ");
                Doc(dts, member.Source.Doc, "    ");
                var getters = exports.Where(e => e.Role == ExportRole.Getter).ToList();
                var setters = exports.Where(e => e.Role == ExportRole.Setter).ToList();
                var methods = exports.Where(e => e.Role == ExportRole.Method).ToList();
                if (getters.Count > 0)
                {
                    js.Append($"    {modifier}get {name}() {{\n");
                    Call(js, "        ", getters[0], instance ? ["this"] : []);
                    js.Append("    }\n");
                    dts.Append($"    {modifier}{(setters.Count == 0 ? "get " : "")}{name}{(setters.Count == 0 ? "()" : "")}: {Ts(getters[0].Returns!)};\n");
                }
                if (setters.Count > 0)
                {
                    js.Append($"    {modifier}set {name}(value) {{\n");
                    Call(js, "        ", setters[0], instance ? ["this", "value"] : ["value"]);
                    js.Append("    }\n");
                    if (getters.Count == 0)
                        dts.Append($"    {modifier}set {name}(value: {TsParameter(setters[0].Arguments[^1].Cross)});\n");
                }
                if (methods.Count > 0)
                {
                    js.Append($"    {modifier}{name}(...args) {{\n");
                    Dispatch(js, "        ", methods, $"{type.Names[TS]}.{name}", self: instance);
                    js.Append("    }\n");
                    foreach (var e in methods)
                        dts.Append($"    {modifier}{name}({Signature(e, instance)}): {(e.Returns is { } r ? Ts(r) : "void")};\n");
                }
            }
        }

        /// <summary>A namespace's functions and constants: functions and constants of the module.</summary>
        private void Functions(PolyglotType type)
        {
            Constants(type, "module");
            foreach (var group in type.Members.Where(m => byMember.ContainsKey(m)).GroupBy(m => m.Names[TS].FirstOrDefault() ?? ""))
            {
                if (group.Key.Length == 0)
                    continue;
                var exports = group.SelectMany(m => byMember[m]).ToList();
                foreach (var left in exports.Where(e => e.Role != ExportRole.Method || !Callable(e)))
                    Skipped.Add(left.Member?.Display ?? left.Name);
                exports = exports.Where(e => e.Role == ExportRole.Method && Callable(e)).ToList();
                if (exports.Count == 0)
                    continue;
                Doc(js, group.First().Source.Doc, "");
                Doc(dts, group.First().Source.Doc, "");
                string name = functionNames[(type, group.Key)];
                js.Append($"export function {name}(...args) {{\n");
                Dispatch(js, "    ", exports, name, self: false);
                js.Append("}\n\n");
                foreach (var e in exports)
                    dts.Append($"export declare function {name}({Signature(e, false)}): {(e.Returns is { } r ? Ts(r) : "void")};\n");
            }
            dts.Append('\n');
        }

        /// <summary>A constant's JavaScript literal and type (numbers, bools and text), or null for the others.</summary>
        private static (string Literal, string Type)? Literal(PolyglotMember member) => member.Source.Field?.Value switch
        {
            IntegerConstant i when i.Type is Primitive.I64 or Primitive.U64 => (i.Value + "n", "bigint"),
            IntegerConstant i when i.Type is not (Primitive.I128 or Primitive.U128 or Primitive.I256 or Primitive.U256) => (i.Value.ToString(), "number"),
            BoolConstant b => (b.Value ? "true" : "false", "boolean"),
            StringConstant t => (System.Text.Json.JsonSerializer.Serialize(t.Value), "string"),
            FloatConstant { Type: Primitive.F64 } f => (Number(BitConverter.UInt64BitsToDouble((ulong)f.Bits)), "number"),
            FloatConstant { Type: Primitive.F32 } f => (Number(BitConverter.UInt32BitsToSingle((uint)f.Bits)), "number"),
            _ => null,
        };

        private static string Number(double value) => double.IsNaN(value) ? "NaN" : double.IsPositiveInfinity(value) ? "Infinity"
            : double.IsNegativeInfinity(value) ? "-Infinity" : value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

        /// <summary>The constants of a type: <c>static</c> fields of a class, <c>export const</c> of a namespace, entries of a static class.</summary>
        private void Constants(PolyglotType type, string form)
        {
            foreach (var member in type.Members.Where(m => m.Kind == NameKind.Constant))
            {
                if (Literal(member) is not { } found || !member.Names[TS].Any())
                    continue;
                var (literal, ts) = found;
                string name = member.Names[TS][0];
                string indent = form == "module" ? "" : "    ";
                Doc(js, member.Source.Doc, indent);
                Doc(dts, member.Source.Doc, indent);
                switch (form)
                {
                    case "module":
                        name = functionNames[(type, name)];
                        js.Append($"export const {name} = {literal};\n\n");
                        dts.Append($"export declare const {name}: {ts};\n");
                        break;
                    case "object":
                        js.Append($"    {name}: {literal},\n");
                        dts.Append($"    readonly {name}: {ts};\n");
                        break;
                    default:
                        name = StaticMemberName(name);
                        js.Append($"    static {name} = {literal};\n");
                        dts.Append($"    static readonly {name}: {ts};\n");
                        break;
                }
            }
        }

        private void Enum(PolyglotType type)
        {
            string name = Name(type);
            Doc(js, type.Source.Doc, "");
            Doc(dts, type.Source.Doc, "");
            var members = type.Members.Where(m => m.Kind == NameKind.EnumMember).Select(m => (Name: m.Names[TS][0], Value: m.Source.Field?.Value switch
            {
                IntegerConstant i => i.Value.ToString(),
                EnumConstant e => e.Value.ToString(),
                _ => "0",
            })).ToList();
            bool wide = Wide(EnumAbi(type));
            if (wide)
                members = members.Select(m => (m.Name, m.Value + "n")).ToList();
            js.Append($"export const {name} = Object.freeze({{ {string.Join(", ", members.Select(m => $"{m.Name}: {m.Value}"))} }});\n\n");
            dts.Append($"export declare const {name}: {{ {string.Join(" ", members.Select(m => $"readonly {m.Name}: {m.Value};"))} }};\n");
            dts.Append($"export type {name} = {(members.Count == 0 ? (wide ? "bigint" : "number") : string.Join(" | ", members.Select(m => m.Value).Distinct()))};\n\n");
        }
    }
}
