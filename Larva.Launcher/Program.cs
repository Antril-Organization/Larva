using System.Diagnostics;
using System.Runtime.InteropServices;
using Larva.Launcher;

/// <summary>
/// The `larva` command when versions are installed side by side (see <see cref="Versions"/>): it runs the chosen
/// version with the same arguments, and answers `larva versions` itself.
/// <code>
/// larva [+&lt;version&gt;] &lt;command&gt; …            the version asked for, else the project's, else the default, else the newest stable
/// larva versions                            the versions installed, and which one runs here and why
/// larva versions install &lt;version|stable|latest&gt;
/// larva versions remove &lt;version&gt;
/// larva versions default [&lt;version&gt;|stable]
/// larva versions which                      the larva that runs here
/// </code>
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        string root = Versions.Root(Environment.GetEnvironmentVariable("LARVA_ROOT"), Environment.ProcessPath ?? AppContext.BaseDirectory);
        string? asked = null;
        if (args.Length > 0 && args[0].StartsWith('+') && args[0].Length > 1)
        {
            asked = args[0][1..];
            args = args[1..];
        }
        if (args.Length > 0 && args[0] == "versions")
            return Commands.Run(root, args[1..], asked);

        var choice = Versions.Choose(root, asked, Directory.GetCurrentDirectory());
        if (choice.Error is not null)
        {
            Console.Error.WriteLine($"larva: {choice.Error}");
            return 1;
        }
        string larva = Path.Combine(Versions.Of(root, choice.Version!), Versions.Executable);
        // What the chosen larva may want to know (`larva --version` of the launcher's own tools, a tool that runs larva again).
        Environment.SetEnvironmentVariable("LARVA_ROOT", root);
        return Exec(larva, args);
    }

    /// <summary>
    /// Runs <paramref name="file"/> with <paramref name="args"/>: on Linux and macOS in place of this process (its signals,
    /// its exit code, the editor's pipes to `larva lsp` are its own); on Windows as a child sharing this console,
    /// Ctrl+C left to it.
    /// </summary>
    private static int Exec(string file, string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            var argv = new nint[args.Length + 2];
            try
            {
                argv[0] = Marshal.StringToCoTaskMemUTF8(file);
                for (int i = 0; i < args.Length; i++)
                    argv[i + 1] = Marshal.StringToCoTaskMemUTF8(args[i]);
                Native.execv(file, argv);
            }
            finally
            {
                foreach (nint p in argv)
                    if (p != 0) Marshal.FreeCoTaskMem(p);
            }
            Console.Error.WriteLine($"larva: cannot run {file} ({Marshal.GetLastPInvokeErrorMessage()})");
            return 127;
        }
        var start = new ProcessStartInfo(file) { UseShellExecute = false };
        foreach (string arg in args)
            start.ArgumentList.Add(arg);
        Console.CancelKeyPress += (_, e) => e.Cancel = true; // the child hears Ctrl+C and decides
        try
        {
            using var process = Process.Start(start)!;
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            Console.Error.WriteLine($"larva: cannot run {file} ({e.Message})");
            return 127;
        }
    }
}

internal static partial class Native
{
    [LibraryImport("libc", EntryPoint = "execv", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    public static partial int execv(string path, nint[] argv);
}
