using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Larva.Cli.Debugging;

/// <summary>
/// <c>larva dap</c> over the machine's own debugger (<c>lldb-dap</c>, or <c>gdb</c> from 14 on): larva builds what a
/// <c>launch</c> names and hands it the program; every other message goes through as it is.
/// </summary>
/// <param name="chosen">The debugger to use (<c>LARVA_DEBUGGER</c>: a program), or null for the one there is.</param>
internal sealed class DapProxy(DapChannel editor, string? chosen)
{
    public int Loop()
    {
        Process? debugger = null;
        DapChannel? other = null;
        Task? back = null;
        while (editor.Read() is { } message)
        {
            if (other is null)
            {
                debugger = Start();
                if (debugger is null)
                {
                    editor.Refuse(message, OperatingSystem.IsMacOS()
                        ? "there is no debugger: lldb-dap comes with Xcode's command line tools (xcode-select --install)"
                        : "there is no debugger: install lldb-dap (it comes with LLDB) or gdb 14 or newer", show: true);
                    return 1;
                }
                var answers = other = new DapChannel(debugger.StandardOutput.BaseStream, debugger.StandardInput.BaseStream);
                back = Task.Run(() =>
                {
                    while (answers.Read() is { } answer)
                        editor.Send(answer);
                });
            }
            if (message["command"]?.GetValue<string>() == "launch" && message["arguments"] is JsonObject arguments)
            {
                if (LaunchTarget.Prepare(arguments, text => editor.Output(text, "console"), out string problem) is not { } target)
                {
                    editor.Refuse(message, problem, show: true);
                    continue;
                }
                arguments["program"] = target.Program;
                arguments["cwd"] = target.Folder;
            }
            other.Send(message);
        }
        if (debugger is null)
            return 0;
        // The editor is gone: so is what was being debugged.
        debugger.StandardInput.Close();
        if (!debugger.WaitForExit(3000))
            debugger.Kill(entireProcessTree: true);
        back!.Wait(1000);
        return 0;
    }

    private Process? Start()
    {
        foreach (var (program, arguments) in Candidates())
        {
            var start = new ProcessStartInfo(program) { RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
            foreach (string argument in arguments)
                start.ArgumentList.Add(argument);
            try
            {
                return Process.Start(start);
            }
            catch (Win32Exception) { }
        }
        return null;
    }

    private IEnumerable<(string Program, string[] Arguments)> Candidates()
    {
        static string[] For(string program) => Path.GetFileName(program).StartsWith("gdb", StringComparison.Ordinal) ? ["-q", "-i", "dap"] : [];
        if (!string.IsNullOrEmpty(chosen))
        {
            yield return (chosen, For(chosen));
            yield break;
        }
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        // Distributions add the version to the name (lldb-dap-19): the newest.
        foreach (string name in (string[])["lldb-dap", "lldb-vscode"])
        {
            var found = folders.Where(Directory.Exists).SelectMany(f => Directory.EnumerateFiles(f, name + "*"))
                .Select(f => (File: f, Suffix: Path.GetFileName(f)[name.Length..]))
                .Where(f => f.Suffix.Length == 0 || int.TryParse(f.Suffix.AsSpan(1), out _))
                .OrderByDescending(f => f.Suffix.Length == 0 ? int.MaxValue : int.Parse(f.Suffix.AsSpan(1)));
            foreach (var (file, _) in found)
                yield return (file, []);
        }
        if (OperatingSystem.IsMacOS() && Printed("xcrun", "-f", "lldb-dap") is { Length: > 0 } ofXcode)
            yield return (ofXcode.Trim(), []);
        // gdb speaks the protocol from 14 on.
        if (Printed("gdb", "--version") is { } version && version.Split('\n')[0].Split(' ')[^1].Split('.')[0] is var major && int.TryParse(major, out int number) && number >= 14)
            yield return ("gdb", For("gdb"));
    }

    private static string? Printed(string program, params string[] arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true, RedirectStandardError = true });
            if (process is null)
                return null;
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            string text = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0 ? text : null;
        }
        catch (Win32Exception)
        {
            return null;
        }
    }
}
