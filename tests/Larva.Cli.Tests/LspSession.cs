using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Larva.Cli.Tests;

/// <summary>
/// <c>larva lsp</c> of this working copy as an editor sees it: started in the world of a <see cref="LarvaProcess"/>,
/// initialized with a workspace folder, then asked and told things over its standard streams.
/// </summary>
internal sealed class LspSession : IDisposable
{
    private readonly Process process;
    private readonly Stream input, output;
    private readonly StringBuilder log = new();
    private readonly BlockingCollection<JsonObject> inbox = [];
    private readonly List<JsonObject> pending = [];
    private int nextId = 1;

    /// <summary>What <c>initialize</c> answered.</summary>
    public JsonNode? Initialized { get; }

    public LspSession(LarvaProcess larva, string workspace, params string[] arguments)
    {
        Assert.True(File.Exists(LarvaProcess.Dll), $"the larva command line is built: {LarvaProcess.Dll}");
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = larva.WorkingDirectory,
        };
        start.ArgumentList.Add(LarvaProcess.Dll);
        start.ArgumentList.Add("lsp");
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);
        start.Environment["LARVA_CONFIG"] = larva.Config;
        start.Environment["LARVA_USER_LANGUAGES"] = larva.UserLanguages;
        start.Environment.Remove("LARVA_LANGUAGES");
        if (larva.Cache is not null)
            start.Environment["HIVE_CACHE"] = larva.Cache;
        process = Process.Start(start)!;
        process.ErrorDataReceived += (_, e) =>
        {
            lock (log)
                log.AppendLine(e.Data);
        };
        process.BeginErrorReadLine();
        input = process.StandardInput.BaseStream;
        output = process.StandardOutput.BaseStream;
        new Thread(() =>
        {
            try
            {
                while (Read() is { } message)
                    inbox.Add(message);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
            {
            }
            inbox.CompleteAdding();
        }) { IsBackground = true }.Start();
        Initialized = Request("initialize", new JsonObject
        {
            ["processId"] = null,
            ["workspaceFolders"] = new JsonArray(new JsonObject { ["uri"] = Uri(workspace), ["name"] = "workspace" }),
            ["capabilities"] = new JsonObject(),
        });
        Notify("initialized", new JsonObject());
    }

    /// <summary>A file's URI as an editor writes it (the drive's colon escaped).</summary>
    public static string Uri(string path) => "file:///" + path.Replace('\\', '/').Replace(":", "%3A");

    /// <summary>What the server wrote to its standard error.</summary>
    public string Log
    {
        get
        {
            lock (log)
                return log.ToString();
        }
    }

    /// <summary>A request's whole answer (its <c>result</c> or its <c>error</c>); null when the server ended without one.</summary>
    public JsonObject? Answer(string method, JsonNode? parameters)
    {
        int id = nextId++;
        Send(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters?.DeepClone() });
        while (Receive() is { } message)
        {
            if (message["id"] is { } got && got.GetValue<int>() == id && message["method"] is null)
                return message;
            pending.Add(message);
        }
        return null;
    }

    public JsonNode? Request(string method, JsonNode? parameters) => Answer(method, parameters)?["result"];

    public void Notify(string method, JsonNode? parameters) =>
        Send(new JsonObject { ["method"] = method, ["params"] = parameters?.DeepClone() });

    /// <summary>Bytes as they are (a message an editor would not send).</summary>
    public void Raw(byte[] bytes)
    {
        input.Write(bytes);
        input.Flush();
    }

    public void Open(string path, string text, string language = "queen") => Notify("textDocument/didOpen", new JsonObject
    {
        ["textDocument"] = new JsonObject { ["uri"] = Uri(path), ["languageId"] = language, ["version"] = 1, ["text"] = text },
    });

    public void Change(string path, string text) => Notify("textDocument/didChange", new JsonObject
    {
        ["textDocument"] = new JsonObject { ["uri"] = Uri(path), ["version"] = 2 },
        ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = text }),
    });

    /// <summary>A request about a place of a document (<c>textDocument/&lt;feature&gt;</c>).</summary>
    public JsonNode? At(string feature, string path, int line, int character) => Request("textDocument/" + feature, new JsonObject
    {
        ["textDocument"] = new JsonObject { ["uri"] = Uri(path) },
        ["position"] = new JsonObject { ["line"] = line, ["character"] = character },
    });

    /// <summary>A request about a document (<c>textDocument/&lt;feature&gt;</c>).</summary>
    public JsonNode? Of(string feature, string path) => Request("textDocument/" + feature, new JsonObject
    {
        ["textDocument"] = new JsonObject { ["uri"] = Uri(path) },
    });

    /// <summary>The completion items at a place; null when the server answers null (nothing to say there).</summary>
    public JsonArray? Completion(string path, int line, int character) =>
        At("completion", path, line, character) is { } answer ? answer["items"] as JsonArray ?? answer as JsonArray : null;

    /// <summary>The labels of the completion items at a place (null: no answer).</summary>
    public List<string>? Labels(string path, int line, int character) =>
        Completion(path, line, character)?.Select(i => (string?)i!["label"] ?? "").ToList();

    /// <summary>The hover's text at a place (null: none).</summary>
    public string? Hover(string path, int line, int character) => (string?)At("hover", path, line, character)?["contents"]?["value"];

    /// <summary>The next diagnostics published for a file (waiting for them; null when none come).</summary>
    public JsonArray? Diagnostics(string path)
    {
        string uri = Uri(path);
        for (int i = 0; i < pending.Count; i++)
        {
            if (IsDiagnostics(pending[i], uri))
            {
                var found = pending[i]["params"]!["diagnostics"] as JsonArray;
                pending.RemoveAt(i);
                return found;
            }
        }
        while (Receive() is { } message)
        {
            if (IsDiagnostics(message, uri))
                return message["params"]!["diagnostics"] as JsonArray;
            pending.Add(message);
        }
        return null;
    }

    /// <summary>The next <c>window/logMessage</c> the server sends (waiting for it; null when none comes).</summary>
    public string? Logged()
    {
        bool Is(JsonObject message) => (string?)message["method"] == "window/logMessage";
        for (int i = 0; i < pending.Count; i++)
        {
            if (Is(pending[i]))
            {
                string? text = (string?)pending[i]["params"]!["message"];
                pending.RemoveAt(i);
                return text;
            }
        }
        while (Receive() is { } message)
        {
            if (Is(message))
                return (string?)message["params"]!["message"];
            pending.Add(message);
        }
        return null;
    }

    /// <summary>Ends the server as an editor does (<c>shutdown</c>, <c>exit</c>); its exit code.</summary>
    public int Exit()
    {
        Request("shutdown", null);
        Notify("exit", null);
        Assert.True(process.WaitForExit(30_000), "larva lsp ends after `exit`");
        return process.ExitCode;
    }

    /// <summary>Ends the input without a word; the server's exit code.</summary>
    public int Close()
    {
        input.Close();
        Assert.True(process.WaitForExit(30_000), "larva lsp ends with its input");
        return process.ExitCode;
    }

    private static bool IsDiagnostics(JsonObject message, string uri) =>
        message["method"]?.GetValue<string>() == "textDocument/publishDiagnostics"
        && string.Equals(message["params"]?["uri"]?.GetValue<string>(), uri, StringComparison.OrdinalIgnoreCase);

    private JsonObject? Receive()
    {
        try
        {
            return inbox.TryTake(out var message, TimeSpan.FromSeconds(60)) ? message : null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private void Send(JsonObject message)
    {
        message["jsonrpc"] = "2.0";
        byte[] body = Encoding.UTF8.GetBytes(message.ToJsonString());
        byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        try
        {
            input.Write(header);
            input.Write(body);
            input.Flush();
        }
        catch (IOException)
        {
            // The server has ended: what was asked gets no answer, and its check fails.
        }
    }

    private JsonObject? Read()
    {
        var header = new StringBuilder();
        int length = -1;
        while (true)
        {
            int b = output.ReadByte();
            if (b < 0)
                return null;
            header.Append((char)b);
            if (header.Length >= 4 && header.ToString(header.Length - 4, 4) == "\r\n\r\n")
            {
                foreach (string line in header.ToString().Split("\r\n"))
                {
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        length = int.Parse(line["Content-Length:".Length..].Trim());
                }
                break;
            }
        }
        if (length < 0)
            return null;
        var body = new byte[length];
        for (int read = 0; read < length;)
        {
            int n = output.Read(body, read, length - read);
            if (n <= 0)
                return null;
            read += n;
        }
        return JsonNode.Parse(body) as JsonObject;
    }

    public void Dispose()
    {
        try
        {
            input.Close();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
        }
        if (!process.WaitForExit(10_000))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(10_000);
        }
        process.Dispose();
    }
}
