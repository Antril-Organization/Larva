using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Larva.Cli.Debugging;

/// <summary>
/// The program a debugger runs: its file, arguments, folder and variables (over larva's; null takes one out), and a console
/// of its own or what it writes handed over as it comes.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class DebuggedProcess
{
    public required string File { get; init; }
    public required IReadOnlyList<string> Arguments { get; init; }
    public required string Folder { get; init; }
    public required IReadOnlyDictionary<string, string?> Variables { get; init; }

    /// <summary>In a console window of its own (a program that reads what is typed), instead of <see cref="Output"/>.</summary>
    public bool OwnConsole { get; init; }

    /// <summary>Told what it writes, and whether as an error.</summary>
    public required Action<string, bool> Output { get; init; }

    public int Id { get; private set; }

    private Task[] readers = [];

    /// <summary>Starts it, to be debugged by the thread that calls: its handle.</summary>
    public nint Create()
    {
        var start = new StartupInfo { Size = sizeof(StartupInfo) };
        nint output = 0, errors = 0;
        if (!OwnConsole)
        {
            var inherit = new SecurityAttributes { Length = sizeof(SecurityAttributes), Inherit = 1 };
            if (!CreatePipe(out output, out start.Output, &inherit, 0) || !CreatePipe(out errors, out start.Errors, &inherit, 0))
                throw new Win32Exception();
            SetHandleInformation(output, 1, 0); // larva's ends are not the program's
            SetHandleInformation(errors, 1, 0);
            start.Input = CreateFileW("NUL", 0x80000000, 3, &inherit, 3, 0, 0);
            start.Flags = 0x100;
        }
        var made = new ProcessInformation();
        bool created;
        int error;
        fixed (char* command = string.Join(' ', Arguments.Prepend(File).Select(Quoted)).PadRight(1) + "\0", variables = Block())
        {
            // Debugged, only it; its variables in Unicode; a console of its own, or none.
            created = CreateProcessW(File, command, 0, 0, !OwnConsole, 0x2 | 0x400 | (OwnConsole ? 0x10u : 0x08000000u), variables, Folder, &start, &made);
            error = Marshal.GetLastPInvokeError();
        }
        foreach (nint end in (nint[])[start.Input, start.Output, start.Errors])
        {
            if (end is not 0 and not -1)
                CloseHandle(end);
        }
        if (!created)
            throw new InvalidOperationException($"{File} cannot be started: {new Win32Exception(error).Message}");
        Id = made.ProcessId;
        CloseHandle(made.Thread);
        if (!OwnConsole)
            readers = [Forward(output, false), Forward(errors, true)];
        return made.Process;
    }

    /// <summary>Waits for what it wrote last (not for a program it left running with its output).</summary>
    public void Finish() => Task.WaitAll(readers, 2000);

    private Task Forward(nint pipe, bool error) => Task.Factory.StartNew(() =>
    {
        using var stream = new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(pipe, true), FileAccess.Read, 1);
        var decoder = new UTF8Encoding(false).GetDecoder();
        var bytes = new byte[4096];
        var text = new char[4097];
        while (true)
        {
            int read;
            try
            {
                read = stream.Read(bytes);
            }
            catch (IOException)
            {
                return;
            }
            if (read == 0)
                return;
            int units = decoder.GetChars(bytes, 0, read, text, 0);
            if (units > 0)
                Output(new string(text, 0, units), error);
        }
    }, TaskCreationOptions.LongRunning);

    /// <summary>The variables as the system takes them: <c>NAME=value</c>, each ended by a zero, in order.</summary>
    private string Block()
    {
        var all = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry variable in Environment.GetEnvironmentVariables())
            all[(string)variable.Key] = (string?)variable.Value ?? "";
        foreach (var (name, value) in Variables)
        {
            if (value is null)
                all.Remove(name);
            else
                all[name] = value;
        }
        return string.Concat(all.Select(v => $"{v.Key}={v.Value}\0")) + "\0";
    }

    /// <summary>An argument as a command line has it (what programs split it with undoes this).</summary>
    internal static string Quoted(string argument)
    {
        if (argument.Length > 0 && !argument.AsSpan().ContainsAny(" \t\n\v\""))
            return argument;
        var text = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in argument)
        {
            if (c == '\\')
            {
                slashes++;
                continue;
            }
            text.Append('\\', c == '"' ? slashes * 2 + 1 : slashes).Append(c);
            slashes = 0;
        }
        return text.Append('\\', slashes * 2).Append('"').ToString();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        public short Show, Reserved2Size;
        public nint Reserved2, Input, Output, Errors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process, Thread;
        public int ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public nint Descriptor;
        public int Inherit;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool CreateProcessW(string program, char* line, nint process, nint thread, bool inherit, uint flags, char* environment, string folder, StartupInfo* start, ProcessInformation* made);
    [DllImport("kernel32", SetLastError = true)] private static extern bool CreatePipe(out nint read, out nint write, SecurityAttributes* security, uint size);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateFileW(string name, uint access, uint share, SecurityAttributes* security, uint how, uint flags, nint template);
    [DllImport("kernel32")] private static extern bool SetHandleInformation(nint handle, uint mask, uint flags);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
}
