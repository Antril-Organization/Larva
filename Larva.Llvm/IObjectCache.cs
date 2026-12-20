namespace Larva.Llvm
{
    /// <summary>Objects made before, each by a key of all it was made from (see <see cref="ParallelCodegen"/>). Used from several threads.</summary>
    public interface IObjectCache
    {
        /// <summary>Puts the object of <paramref name="key"/> in <paramref name="file"/>: whether there was one.</summary>
        bool Take(string key, string file);

        /// <summary>Keeps a copy of <paramref name="file"/>, the object of <paramref name="key"/>.</summary>
        void Keep(string key, string file);
    }
}
