using Larva.IR;
using Larva.IR.Analysis;

namespace Larva.Llvm
{
    /// <summary>What generating code asks about a whole program: found once, whatever the objects it is made in.</summary>
    internal sealed class ProgramFacts
    {
        private readonly Lazy<int[]> byName;
        private readonly Lazy<HashSet<string>> sharedNames;
        private readonly Lazy<bool[]> entryPolls;
        private readonly Lazy<bool[]> mayCollect;

        public ProgramFacts(IrModule module)
        {
            byName = new(() => [.. Enumerable.Range(0, module.Functions.Length).OrderBy(f => module.Functions[f].Name, StringComparer.Ordinal)]);
            sharedNames = new(() => [.. module.Globals.GroupBy(g => g.Name, StringComparer.Ordinal).Where(g => g.Skip(1).Any()).Select(g => g.Key)]);
            entryPolls = new(() => Safepoints.EntryPolls(module));
            mayCollect = new(() => Safepoints.MayCollect(module));
        }

        /// <summary>The functions in the order of their names.</summary>
        public int[] ByName => byName.Value;

        /// <summary>The names more than one global has.</summary>
        public HashSet<string> SharedNames => sharedNames.Value;

        public bool[] EntryPolls => entryPolls.Value;
        public bool[] MayCollect => mayCollect.Value;
    }
}
