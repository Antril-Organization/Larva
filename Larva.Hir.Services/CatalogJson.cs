using System.Text.Json;
using System.Text.Json.Nodes;

namespace Larva.Hir.Services
{
    /// <summary>
    /// A catalog as JSON (<c>larva types --json</c>), for what shows types somewhere else (a documentation site): every type
    /// with its declaration as the view's language writes it, its documentation, what it derives from and its members.
    /// </summary>
    public static class CatalogJson
    {
        private static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        /// <summary>
        /// <c>{language, assemblies, namespaces, types}</c>, of one namespace when <paramref name="ns"/> is given. What other
        /// code cannot use is left out unless <paramref name="nonPublic"/>.
        /// </summary>
        public static string Write(HirCatalog catalog, LanguageView view, string? ns, bool nonPublic)
        {
            var types = new JsonArray();
            foreach (var type in catalog.AllTypes)
            {
                if (type.IsHidden || ns is not null && type.Namespace != ns || !nonPublic && !type.IsModule && !Usable(type.Access))
                    continue;
                types.Add((JsonNode)Type(catalog, view, type, nonPublic));
            }
            return new JsonObject
            {
                ["language"] = view.Name,
                ["assemblies"] = new JsonArray([.. catalog.Assemblies.Select(a => (JsonNode)a.Name)]),
                ["namespaces"] = new JsonArray([.. catalog.Namespaces.Where(n => ns is null || n == ns).Select(n => (JsonNode)n)]),
                ["types"] = types,
            }.ToJsonString(Plain);
        }

        private static bool Usable(Access access) => access is Access.Public or Access.Inherited;

        private static string Word<T>(T value) where T : struct, Enum => value.ToString().ToLowerInvariant();

        private static JsonObject Type(HirCatalog catalog, LanguageView view, CatalogType type, bool nonPublic)
        {
            var names = GenericNames.Of(type);
            var modifiers = new JsonArray();
            if (type.IsStatic)
                modifiers.Add((JsonNode)"static");
            if (type.IsAbstract && !type.IsInterface)
                modifiers.Add((JsonNode)"abstract");
            if (type.IsFinal && type.IsClass)
                modifiers.Add((JsonNode)"final");
            if ((type.Definition.Flags & TypeFlags.Record) != 0)
                modifiers.Add((JsonNode)"record");
            return new JsonObject
            {
                ["name"] = type.Name,
                ["namespace"] = type.Namespace,
                ["fullName"] = type.FullName,
                ["assembly"] = type.Assembly.Name,
                ["kind"] = type.IsModule ? "functions" : type.IsExtension ? "extension" : view.KindWord(type), // a namespace's functions; an extension block
                ["access"] = Word(type.Access),
                ["modifiers"] = modifiers,
                ["generics"] = new JsonArray([.. type.Definition.Generics.Select(g => (JsonNode)g.Name)]),
                ["declaration"] = type.IsModule ? "" : view.Header(type),
                ["doc"] = type.Doc,
                ["base"] = type.BaseType is { } inherited ? Reference(catalog, view, inherited, names) : null,
                ["interfaces"] = new JsonArray([.. type.InterfaceTypes.Select(i => (JsonNode)Reference(catalog, view, i, names))]),
                ["extends"] = type.Extended is { } extended ? Reference(catalog, view, extended, names) : null,
                ["members"] = new JsonArray([.. type.Declared.Where(m => nonPublic || Usable(m.Access)).Select(m => (JsonNode)Member(catalog, view, type, m))]),
            };
        }

        private static JsonObject Member(HirCatalog catalog, LanguageView view, CatalogType type, CatalogMember member)
        {
            var names = GenericNames.Of(type, member);
            return new JsonObject
            {
                ["name"] = member.Name,
                ["kind"] = Word(member.Kind),
                ["access"] = Word(member.Access),
                ["static"] = member.IsStatic,
                ["declaration"] = type.IsExtension ? view.ExtensionSignature(member) : view.Signature(member),
                ["type"] = Reference(catalog, view, member.ValueType, names),
                ["parameters"] = new JsonArray([.. member.Parameters.Select(p => (JsonNode)new JsonObject
                {
                    ["name"] = p.Name,
                    ["type"] = Reference(catalog, view, p.Type, names),
                })]),
                ["doc"] = member.Doc,
            };
        }

        /// <summary>A type where it is used: as it is written, and the catalog's type it names (null for none: an array, a type parameter).</summary>
        private static JsonObject Reference(HirCatalog catalog, LanguageView view, HirType type, GenericNames names)
        {
            var named = catalog.TypeOf(type);
            return new JsonObject
            {
                ["text"] = view.Type(type, catalog, names),
                ["fullName"] = named?.FullName,
                ["arity"] = named?.Arity ?? 0,
            };
        }
    }
}
