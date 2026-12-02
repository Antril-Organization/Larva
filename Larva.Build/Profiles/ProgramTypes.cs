namespace Larva.Build.Profiles
{
    /// <summary>
    /// A type a program has (its own, or one of the libraries it uses), as a <c>TYPE</c> value sees it: its full name, its
    /// kind, everything it is (its bases and the interfaces it and they implement, by full name), and where it is written.
    /// </summary>
    public sealed record ProgramType(string FullName, string Kind, IReadOnlySet<string> Is, bool Own, string? Doc = null, string? File = null, int Line = 0, int Column = 0)
    {
        public string Name => FullName[(FullName.LastIndexOf('.') + 1)..];

        /// <summary>Whether it is <paramref name="name"/> or derives from it or implements it (by full name, or by name alone).</summary>
        public bool IsA(string name) => FullName == name || Is.Contains(name) || !name.Contains('.') && Is.Any(i => i.EndsWith("." + name, StringComparison.Ordinal));
    }

    /// <summary>
    /// The types of a program, for <c>TYPE</c> values: what the compiler made of its sources and libraries (larva builds it:
    /// <c>larva build</c> from the program it links, the language server from the project's sources).
    /// </summary>
    public sealed class ProgramTypes(IReadOnlyList<ProgramType> all)
    {
        public IReadOnlyList<ProgramType> All { get; } = all;

        private readonly Dictionary<string, ProgramType> byName = all.GroupBy(t => t.FullName, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        /// <summary>
        /// The type <paramref name="name"/> names: by its full name, else by its name alone when one type of the program's
        /// own (else of all) has it. Null when none does, or several.
        /// </summary>
        public ProgramType? Find(string name)
        {
            if (byName.TryGetValue(name, out var exact))
                return exact;
            if (name.Contains('.'))
                return null;
            var own = All.Where(t => t.Own && t.Name == name).Take(2).ToList();
            if (own.Count == 1)
                return own[0];
            var any = All.Where(t => t.Name == name).Take(2).ToList();
            return own.Count == 0 && any.Count == 1 ? any[0] : null;
        }

        /// <summary>The types a <c>TYPE</c> value may name (its <c>implements</c>, when it says one): the program's own first.</summary>
        public IEnumerable<ProgramType> Candidates(TypeType type) =>
            All.Where(t => t.Kind is "class" or "value" or "interface" && (type.Implements is not { } wanted || t.IsA(wanted) && t.FullName != wanted))
               .OrderBy(t => t.Own ? 0 : 1).ThenBy(t => t.FullName, StringComparer.Ordinal);
    }
}
