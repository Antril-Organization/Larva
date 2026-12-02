using Hive;

namespace Larva.Build.Tests;

/// <summary>
/// What the format facts share: diagnostics shown one a line as <c>CODE line:column message</c> (a warning's code ends
/// with <c>?</c>), so a fact states exactly what a file is told and where; and the one error a Hive operation gives.
/// </summary>
internal static class Told
{
    public static string[] Show(IEnumerable<QueenDiagnostic> diagnostics) =>
        [.. diagnostics.Select(d => $"{d.Code}{(d.IsError ? "" : "?")} {d.Line}:{d.Column} {d.Message}")];

    /// <summary>The diagnostics are exactly <paramref name="expected"/>, in order.</summary>
    public static void Exactly(IEnumerable<QueenDiagnostic> diagnostics, params string[] expected) =>
        Assert.Equal(expected, Show(diagnostics));

    /// <summary>The message of the <see cref="HiveException"/> <paramref name="action"/> ends with (any other exception fails the fact).</summary>
    public static string Refused(Action action) => Assert.Throws<HiveException>(action).Message;
}
