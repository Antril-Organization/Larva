namespace Larva.IR
{
    /// <summary>
    /// What a user is told when the toolchain itself fails on their program: an exception thrown inside a phase becomes this
    /// one line, said where it happened, instead of a stack trace or .NET's "One or more errors occurred".
    /// </summary>
    public static class InternalError
    {
        /// <summary>The failure in one line: what went wrong inside, and that it is a bug to report, not a mistake in the program.</summary>
        public static string Describe(Exception e)
        {
            var inner = Innermost(e);
            return $"internal error of the toolchain ({inner.GetType().Name}: {inner.Message}). This is a bug in Larva, not in the program: please report it with this message";
        }

        /// <summary>The exception that started it: through <see cref="AggregateException"/>s of parallel loops and wrapping exceptions.</summary>
        public static Exception Innermost(Exception e)
        {
            while (true)
            {
                if (e is AggregateException { InnerExceptions.Count: > 0 } aggregate)
                    e = aggregate.InnerExceptions[0];
                else if (e.InnerException is { } inner)
                    e = inner;
                else
                    return e;
            }
        }
    }
}
