using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Larva.Cli.Debugging;

/// <summary>
/// <c>larva dap</c>: a debugger for editors, by the Debug Adapter Protocol on the standard input and output. It builds what
/// it is asked to debug (a project, a source file) and then runs it: on Windows with larva's own engine
/// (<see cref="DapServer"/>), elsewhere with the machine's (<see cref="DapProxy"/>).
/// </summary>
internal static class DapCommand
{
    public static int Run()
    {
        var channel = new DapChannel(Console.OpenStandardInput(), Console.OpenStandardOutput());
        // Anything written to the console by mistake goes to the errors: the output carries the protocol.
        Console.SetOut(Console.Error);
        string? other = Environment.GetEnvironmentVariable("LARVA_DEBUGGER");
        if (OperatingSystem.IsWindows() && string.IsNullOrEmpty(other))
            return new DapServer(channel).Loop();
        return new DapProxy(channel, other).Loop();
    }
}

/// <summary>Messages of the Debug Adapter Protocol: JSON, each after a header with its length.</summary>
internal sealed class DapChannel(Stream input, Stream output)
{
    private int sequence;

    /// <summary>The next message, or null at the end. One that is not a JSON object is skipped.</summary>
    public JsonObject? Read()
    {
        while (true)
        {
            int length = -1;
            while (true)
            {
                if (ReadLine() is not { } line)
                    return null;
                if (line.Length == 0)
                    break;
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) && int.TryParse(line.AsSpan(15).Trim(), out int given))
                    length = given;
            }
            if (length < 0)
                continue;
            var body = new byte[length];
            if (input.ReadAtLeast(body, length, throwOnEndOfStream: false) < length)
                return null;
            try
            {
                if (JsonNode.Parse(body) is JsonObject message)
                    return message;
            }
            catch (JsonException) { }
            Console.Error.WriteLine("larva dap: a message that is not a JSON object is skipped");
        }
    }

    private string? ReadLine()
    {
        var line = new StringBuilder();
        while (true)
        {
            int b = input.ReadByte();
            if (b < 0)
                return null;
            if (b == '\n')
                return line.ToString().TrimEnd('\r');
            line.Append((char)b);
        }
    }

    public void Send(JsonObject message)
    {
        lock (output)
        {
            if (!message.ContainsKey("seq"))
                message["seq"] = ++sequence;
            byte[] body = Encoding.UTF8.GetBytes(message.ToJsonString());
            try
            {
                output.Write(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"));
                output.Write(body);
                output.Flush();
            }
            catch (IOException)
            {
                // The editor is gone: the input ends too.
            }
        }
    }

    public void Event(string name, JsonObject? body = null)
    {
        var message = new JsonObject { ["type"] = "event", ["event"] = name };
        if (body is not null)
            message["body"] = body;
        Send(message);
    }

    /// <param name="category"><c>console</c> (larva's), <c>stdout</c> or <c>stderr</c> (the program's).</param>
    public void Output(string text, string category) => Event("output", new JsonObject { ["category"] = category, ["output"] = text });

    public void Reply(JsonObject request, JsonObject? body = null)
    {
        var message = new JsonObject { ["type"] = "response", ["request_seq"] = request["seq"]?.DeepClone(), ["success"] = true, ["command"] = request["command"]?.DeepClone() };
        if (body is not null)
            message["body"] = body;
        Send(message);
    }

    public void Refuse(JsonObject request, string why, bool show = false) => Send(new JsonObject
    {
        ["type"] = "response",
        ["request_seq"] = request["seq"]?.DeepClone(),
        ["success"] = false,
        ["command"] = request["command"]?.DeepClone(),
        ["message"] = why,
        // `{` starts a variable of the message: it goes as one.
        ["body"] = new JsonObject { ["error"] = new JsonObject { ["id"] = 1, ["format"] = "{why}", ["variables"] = new JsonObject { ["why"] = why }, ["showUser"] = show } },
    });
}

/// <summary>What a <c>launch</c> asks for: the program, once built, and how to run it.</summary>
internal sealed record LaunchTarget(string Program, string[] Arguments, string Folder, Dictionary<string, string?> Variables, HashSet<string>? Sources)
{
    /// <summary>
    /// Builds what <c>program</c> names (a <c>.queen</c>, a folder with one, a source file; nothing: the project of the
    /// folder <c>cwd</c>; an executable is taken as it is), with what a debugger needs, telling what larva says. Null: why
    /// not is in <paramref name="problem"/>.
    /// </summary>
    public static LaunchTarget? Prepare(JsonObject arguments, Action<string> said, out string problem)
    {
        problem = "";
        string? folder = Text(arguments, "cwd"), program = Text(arguments, "program");
        if (program is not null)
            program = Path.GetFullPath(program, folder ?? Directory.GetCurrentDirectory());
        var given = arguments["args"] as JsonArray ?? [];
        string[] words = [.. given.Select(a => a is JsonValue value && value.TryGetValue(out string? text) ? text : a?.ToJsonString() ?? "")];
        var variables = (arguments["env"] as JsonObject ?? []).ToDictionary(v => v.Key, v => v.Value is null ? null : v.Value is JsonValue value && value.TryGetValue(out string? text) ? text : v.Value.ToJsonString());

        LaunchTarget Target(string file, string defaultFolder, IEnumerable<string>? sources) =>
            new(file, words, folder ?? defaultFolder, variables, sources is null ? null : new HashSet<string>(sources.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase));

        bool isFolder = program is null || Directory.Exists(program), isSource = !isFolder && Larva.Build.QueenProject.SourceExtensions.Any(e => program!.EndsWith(e, StringComparison.OrdinalIgnoreCase));
        if (!isFolder && !File.Exists(program))
        {
            problem = $"there is no {program}";
            return null;
        }
        if (!isFolder && !isSource && !program!.EndsWith(".queen", StringComparison.OrdinalIgnoreCase))
            return Target(program, Path.GetDirectoryName(program)!, null);

        string output, input;
        IEnumerable<string> sources;
        string backend = OperatingSystem.IsWindows() ? "x64" : "llvm";
        if (isSource)
        {
            input = program!;
            string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input.ToUpperInvariant())))[..8];
            output = Path.Combine(Path.GetTempPath(), "larva-debug", key, Path.GetFileNameWithoutExtension(input) + (OperatingSystem.IsWindows() ? ".exe" : ""));
            sources = [input];
        }
        else
        {
            string from = program ?? folder ?? Directory.GetCurrentDirectory();
            if ((isFolder ? Larva.Build.QueenProject.Nearest(from) : from) is not { } queen)
            {
                problem = $"there is no project in {from} (a project.queen)";
                return null;
            }
            var diagnostics = new List<Larva.Build.QueenDiagnostic>();
            var project = Larva.Build.QueenProject.Load(queen, null, diagnostics, Hive.HiveResolver.Create());
            if (project is null)
            {
                foreach (var diagnostic in diagnostics)
                    said($"{diagnostic}\n");
                problem = $"{Path.GetFileName(queen)} cannot be read: the Debug Console says why";
                return null;
            }
            if (project.Kind is Larva.Build.ProjectKind.Library or Larva.Build.ProjectKind.Plugin or Larva.Build.ProjectKind.Profile)
            {
                problem = $"{project.Name} is not a program (type: {project.Kind.ToString().ToLowerInvariant()}): debug one that uses it";
                return null;
            }
            input = queen;
            folder ??= project.Folder;
            // Next to the project's own build, which stays as it is.
            string built = project.Output is { } written ? Path.GetFullPath(Path.Combine(project.Folder, written)) : Path.Combine(project.Folder, "bin", project.Name);
            output = Path.Combine(Path.GetDirectoryName(built)!, "debug", Path.GetFileNameWithoutExtension(built) + (OperatingSystem.IsWindows() ? ".exe" : ""));
            if (project.Sets("backend") && project.Backend == Larva.Build.ProjectBackend.Llvm)
                backend = "llvm";
            sources = project.AllSources();
        }
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var (consoleOut, consoleError) = (Console.Out, Console.Error);
        using var listener = new Listener(said);
        int code;
        try
        {
            Console.SetOut(listener);
            Console.SetError(listener);
            code = SourceBuild.Build([input, "-o", output, "--target", "native", "--backend", backend, "-O0"]);
        }
        finally
        {
            Console.SetOut(consoleOut);
            Console.SetError(consoleError);
        }
        if (code == 0)
            return Target(output, Path.GetDirectoryName(input)!, sources);
        problem = "it does not build: the Debug Console says why";
        return null;
    }

    private static string? Text(JsonObject from, string name) => from[name] is JsonValue value && value.TryGetValue(out string? text) && text.Length > 0 ? text : null;

    /// <summary>What larva prints, line by line.</summary>
    private sealed class Listener(Action<string> said) : TextWriter
    {
        private readonly StringBuilder line = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (line)
            {
                line.Append(value);
                if (value != '\n')
                    return;
                said(line.ToString());
                line.Clear();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (line.Length > 0)
                said(line.ToString() + "\n");
            line.Clear();
            base.Dispose(disposing);
        }
    }
}
