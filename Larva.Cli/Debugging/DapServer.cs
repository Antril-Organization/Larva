using System.Runtime.Versioning;
using System.Text.Json.Nodes;

namespace Larva.Cli.Debugging;

/// <summary>Answers an editor's debugging requests with <see cref="WindowsDebugger"/>.</summary>
[SupportedOSPlatform("windows")]
internal sealed class DapServer(DapChannel channel)
{
    private WindowsDebugger? debugger;
    private Values values = null!;
    private bool stopAtThrow, ended;
    private int firstLine = 1;

    /// <summary>What the numbers given while the program is stopped stand for; they end when it goes on.</summary>
    private readonly List<(int Thread, int Index)> frames = [];

    public int Loop()
    {
        while (channel.Read() is { } request)
        {
            if (request["type"]?.GetValue<string>() != "request" || request["command"]?.GetValue<string>() is not { } command)
                continue;
            try
            {
                if (!Handle(command, request, request["arguments"] as JsonObject ?? []))
                    break;
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException or IOException or FormatException or UnauthorizedAccessException)
            {
                channel.Refuse(request, e.Message, show: command == "launch");
            }
        }
        End();
        return 0;
    }

    private void End()
    {
        if (debugger is not { } running || ended)
            return;
        try
        {
            running.Ask(() =>
            {
                running.Kill();
                return 0;
            });
        }
        catch (InvalidOperationException) { } // it ended by itself
    }

    private WindowsDebugger Running => debugger ?? throw new InvalidOperationException("nothing is being debugged");

    private bool Handle(string command, JsonObject request, JsonObject arguments)
    {
        switch (command)
        {
            case "initialize":
                firstLine = arguments["linesStartAt1"]?.GetValue<bool>() == false ? 0 : 1;
                channel.Reply(request, new JsonObject
                {
                    ["supportsConfigurationDoneRequest"] = true,
                    ["supportsEvaluateForHovers"] = true,
                    ["supportsTerminateRequest"] = true,
                    ["supportTerminateDebuggee"] = true,
                    ["exceptionBreakpointFilters"] = new JsonArray(new JsonObject
                    {
                        ["filter"] = "thrown",
                        ["label"] = "Thrown exceptions",
                        ["description"] = "Stops where an exception is thrown, also when something catches it.",
                        ["default"] = false,
                    }),
                });
                return true;
            case "launch":
                Launch(request, arguments);
                return true;
            case "attach":
                channel.Refuse(request, "larva dap starts the program: it does not attach to one that runs", show: true);
                return true;
            case "setBreakpoints":
                SetBreakpoints(request, arguments);
                return true;
            case "setExceptionBreakpoints":
                stopAtThrow = (arguments["filters"] as JsonArray ?? []).Any(f => f?.GetValue<string>() == "thrown");
                if (debugger is not null)
                    debugger.StopAtThrow = stopAtThrow;
                channel.Reply(request);
                return true;
            case "configurationDone":
                GoOn(request, d => d.Go());
                return true;
            case "continue":
                GoOn(request, d => d.Go(), new JsonObject { ["allThreadsContinued"] = true });
                return true;
            case "next":
            case "stepIn":
            case "stepOut":
                int stepped = Number(arguments, "threadId");
                GoOn(request, d => d.StepFrom(stepped, command switch { "next" => StepKind.Over, "stepIn" => StepKind.Into, _ => StepKind.Out }));
                return true;
            case "pause":
                channel.Reply(request);
                Running.Ask(() =>
                {
                    Running.Pause();
                    return 0;
                });
                return true;
            case "threads":
                var threads = debugger is null || ended ? [] : debugger.Ask(() => debugger.Threads().Select(t => (Id: t, Main: t == debugger.MainThread)).ToList());
                channel.Reply(request, new JsonObject
                {
                    ["threads"] = new JsonArray([.. threads.Select(t => (JsonNode)new JsonObject { ["id"] = t.Id, ["name"] = t.Main ? "Main" : $"Thread {t.Id}" })]),
                });
                return true;
            case "stackTrace":
                Stack(request, arguments);
                return true;
            case "scopes":
                channel.Reply(request, new JsonObject
                {
                    ["scopes"] = new JsonArray(new JsonObject
                    {
                        ["name"] = "Locals",
                        ["presentationHint"] = "locals",
                        ["variablesReference"] = Running.Ask(() => values.Locals(Frame(arguments))),
                        ["expensive"] = false,
                    }),
                });
                return true;
            case "variables":
                var shown = Running.Ask(() => values.Within(Number(arguments, "variablesReference"), Number(arguments, "start"), Number(arguments, "count")));
                channel.Reply(request, new JsonObject { ["variables"] = new JsonArray([.. shown.Select(v => (JsonNode)Described(v, "value"))]) });
                return true;
            case "evaluate":
                string text = arguments["expression"]?.GetValue<string>() ?? "";
                if (arguments["frameId"] is null)
                    throw new InvalidOperationException("the program is not stopped");
                var found = Running.Ask(() => values.Evaluate(Frame(arguments), text));
                channel.Reply(request, Described(found, "result"));
                return true;
            case "terminate":
                channel.Reply(request);
                End();
                return true;
            case "disconnect":
                End();
                channel.Reply(request);
                return false;
            default:
                channel.Refuse(request, $"larva dap does not know `{command}`");
                return true;
        }
    }

    private static int Number(JsonObject arguments, string name) => arguments[name]?.GetValue<int>() ?? 0;

    private static JsonObject Described(Shown value, string text)
    {
        var node = new JsonObject { ["name"] = value.Name, [text] = value.Text, ["type"] = value.Type, ["variablesReference"] = value.Reference };
        if (text == "result")
            node.Remove("name");
        if (value.Items > 0)
            node["indexedVariables"] = value.Items;
        return node;
    }

    /// <summary>Answers, then lets the program go on: what it does next is told after the answer.</summary>
    private void GoOn(JsonObject request, Action<WindowsDebugger> how, JsonObject? body = null)
    {
        var running = Running;
        running.Ask(() =>
        {
            how(running);
            frames.Clear();
            values.Clear();
            channel.Reply(request, body);
            return 0;
        });
    }

    private void Launch(JsonObject request, JsonObject arguments)
    {
        if (debugger is not null)
            throw new InvalidOperationException("a program is being debugged already");
        if (LaunchTarget.Prepare(arguments, text => channel.Output(text, "console"), out string problem) is not { } target)
        {
            channel.Refuse(request, problem, show: true);
            channel.Event("terminated");
            return;
        }
        bool without = arguments["noDebug"]?.GetValue<bool>() == true;
        var program = new DebuggedProcess
        {
            File = target.Program,
            Arguments = target.Arguments,
            Folder = target.Folder,
            Variables = target.Variables,
            OwnConsole = arguments["console"]?.GetValue<string>() == "externalTerminal",
            Output = (text, error) => channel.Output(text, error ? "stderr" : "stdout"),
        };
        var started = new WindowsDebugger(program, file => !without && (target.Sources?.Contains(file) ?? Path.IsPathRooted(file) && File.Exists(file)))
        {
            StopAtThrow = stopAtThrow,
            Stopped = (reason, thread, text) =>
            {
                var body = new JsonObject
                {
                    ["reason"] = reason.ToString().ToLowerInvariant(),
                    ["threadId"] = thread,
                    ["allThreadsStopped"] = true,
                };
                if (text is not null)
                {
                    body["description"] = reason == StopReason.Exception ? "Stopped by an exception" : "Stopped";
                    body["text"] = text;
                }
                channel.Event("stopped", body);
            },
            Exited = code =>
            {
                ended = true;
                channel.Event("exited", new JsonObject { ["exitCode"] = code });
                channel.Event("terminated");
            },
            ThreadChanged = (thread, begins) => channel.Event("thread", new JsonObject { ["reason"] = begins ? "started" : "exited", ["threadId"] = thread }),
        };
        started.Start();
        values = new Values(started);
        debugger = started;
        noBreakpoints = without;
        if (!started.HasLines && !without)
            channel.Output($"larva dap: {target.Program} does not say which source it comes from: breakpoints will not stop it\n", "console");
        channel.Reply(request);
        channel.Event("initialized");
    }

    private bool noBreakpoints;

    private void SetBreakpoints(JsonObject request, JsonObject arguments)
    {
        string file = arguments["source"]?["path"]?.GetValue<string>() ?? "";
        var lines = (arguments["breakpoints"] as JsonArray ?? []).Select(b => (b?["line"]?.GetValue<int>() ?? 0) + 1 - firstLine).ToList();
        var placed = file.Length == 0 || noBreakpoints ? [.. lines.Select(_ => (int?)null)] : Running.Ask(() => Running.SetBreakpoints(file, lines));
        channel.Reply(request, new JsonObject
        {
            ["breakpoints"] = new JsonArray([.. placed.Select(at => (JsonNode)(at is { } line
                ? new JsonObject { ["verified"] = true, ["line"] = line - 1 + firstLine }
                : new JsonObject { ["verified"] = false, ["message"] = "The program has no code here." }))]),
        });
    }

    // ── The stack ──────────────────────────────────────

    private StackFrame Frame(JsonObject arguments)
    {
        int id = Number(arguments, "frameId");
        if (id < 1 || id > frames.Count)
            throw new InvalidOperationException("the program went on");
        var (thread, index) = frames[id - 1];
        return Running.Stack(thread)[index];
    }

    private void Stack(JsonObject request, JsonObject arguments)
    {
        int thread = Number(arguments, "threadId"), start = Number(arguments, "startFrame"), levels = Number(arguments, "levels");
        var (all, first) = Running.Ask(() =>
        {
            var stack = Running.Stack(thread);
            int known = frames.FindIndex(f => f.Thread == thread);
            if (known < 0)
            {
                known = frames.Count;
                frames.AddRange(stack.Select((_, i) => (thread, i)));
            }
            return (stack, known);
        });
        var asked = all.Select((frame, index) => (frame, index)).Skip(start).Take(levels > 0 ? levels : int.MaxValue);
        channel.Reply(request, new JsonObject
        {
            ["totalFrames"] = all.Count,
            ["stackFrames"] = new JsonArray([.. asked.Select(f =>
            {
                var node = new JsonObject { ["id"] = first + f.index + 1, ["name"] = Values.Plain(f.frame.Function), ["line"] = 0, ["column"] = 0 };
                if (f.frame.Line is { } line && Path.IsPathRooted(line.File) && File.Exists(line.File))
                {
                    node["line"] = line.Line - 1 + firstLine;
                    node["column"] = firstLine;
                    node["source"] = new JsonObject { ["name"] = Path.GetFileName(line.File), ["path"] = line.File };
                }
                // Not the user's: shown, and passed over when the editor looks for the line to show.
                if (f.frame.Line is not { } own || !Running.IsMine(own.File))
                    node["presentationHint"] = "subtle";
                return (JsonNode)node;
            })]),
        });
    }
}
