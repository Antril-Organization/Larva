using Larva.Build.Profiles;
using H = Larva.Hir;

/// <summary>
/// The types of a linked program, for <c>TYPE</c> values of queen files (<see cref="ProgramTypes"/>): each type with its
/// kind, everything it is (its bases and the interfaces they implement, by full name), whether it is the program's own
/// (written in one of <c>ownFiles</c>) and where.
/// </summary>
internal static class TypeIndex
{
    public static ProgramTypes Of(H.HirAssembly linked, IEnumerable<string> ownFiles)
    {
        var own = new HashSet<string>(ownFiles.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
        string? NameOf(H.HirType? type) => type is H.NamedType { Type: var token }
            ? token.IsDefinition ? linked.Types[token.Index].FullName : linked.TypeRefs[token.Index] is var r ? (r.Namespace.Length == 0 ? r.Name : $"{r.Namespace}.{r.Name}") : null
            : null;
        H.TypeDef? Def(H.HirType? type) => type is H.NamedType { Type: { IsDefinition: true } token } ? linked.Types[token.Index] : null;
        var types = new List<ProgramType>();
        foreach (var definition in linked.Types)
        {
            // Hidden helpers (closures, iterators, generated types) are not what a key names.
            if (definition.Name.StartsWith('$') || definition.Name.Contains('<') || (definition.Flags & H.TypeFlags.Generated) != 0)
                continue;
            var @is = new HashSet<string>(StringComparer.Ordinal);
            var seen = new HashSet<H.TypeDef>();
            void Walk(H.TypeDef type)
            {
                if (!seen.Add(type))
                    return;
                foreach (var face in type.Interfaces)
                {
                    if (NameOf(face) is { } name)
                        @is.Add(name);
                    if (Def(face) is { } inner)
                        Walk(inner);
                }
                if (type.Base is { } baseType)
                {
                    if (NameOf(baseType) is { } name)
                        @is.Add(name);
                    if (Def(baseType) is { } inner)
                        Walk(inner);
                }
            }
            Walk(definition);
            string? file = definition.Location.IsKnown && definition.Location.File < linked.Files.Count ? linked.Files[definition.Location.File] : null;
            bool mine = file is not null && own.Contains(Path.GetFullPath(file));
            string kind = definition.Kind switch
            {
                H.TypeKind.Interface => "interface",
                H.TypeKind.Struct => "value",
                H.TypeKind.Enum or H.TypeKind.Bitflags => "enum",
                _ => "class",
            };
            types.Add(new ProgramType(definition.FullName, kind, @is, mine, definition.Doc, mine ? file : null,
                definition.Location.Line, definition.Location.Column));
        }
        return new ProgramTypes(types);
    }
}
