using System.Text;
using System.Text.Json.Nodes;

/// <summary>
/// <c>larva lsp</c>: a Language Server Protocol server over standard input and output for the languages installed on
/// Larva. larva keeps the protocol, the documents, the `.queen` projects (and binding profiles, whose features it answers
/// itself) and the decompiled files; each source file's features come from its language's pack (<c>lsp.*</c> requests):
/// errors as you type, completion, hover, go to definition (into decompiled library types when their source is not at
/// hand), references and rename (in the documents open), formatting, quick fixes, highlights, folding, inlay hints, semantic tokens (whole or as a delta), signature help, the outline, semantic tokens and workspace symbols. Messages are read and written as JSON nodes
/// (no reflection: the published <c>larva</c> is native code).
/// </summary>
internal sealed class LspServer
{
    private readonly Stream input;
    private readonly Stream output;
    private readonly Dictionary<string, string> documents = new(StringComparer.Ordinal);
    /// <summary>The documents their language has analyzed (as they are now), and which language that is.</summary>
    private readonly Dictionary<string, LanguagePack> analyzed = new(StringComparer.Ordinal);
    /// <summary>The semantic token legend (every language's, one after the other) and where each language's starts.</summary>
    private readonly List<string> tokenTypes = [];
    private readonly Dictionary<LanguagePack, int> tokenOffset = [];

    /// <summary>The semantic tokens last sent for each document, under their result id, for the next delta.</summary>
    private readonly Dictionary<string, (string Id, int[] Data)> sentTokens = new(StringComparer.Ordinal);
    private int nextTokensId;
    private string? coreFolder;
    private bool shutdown;

    private LspServer(Stream input, Stream output)
    {
        this.input = input;
        this.output = output;
    }

    public static int Run(string[] args)
    {
        // Anything written to the console by mistake goes to stderr: stdout carries the protocol.
        var stdout = Console.OpenStandardOutput();
        Console.SetOut(Console.Error);
        var server = new LspServer(Console.OpenStandardInput(), stdout);
        for (int i = 0; i < args.Length; i++)
            if (args[i] == "--core" && i + 1 < args.Length)
                server.coreFolder = args[++i];
        return server.Loop();
    }

    /// <summary>
    /// How long a document waits after its last change before it is analyzed (a burst of typing is analyzed once, at
    /// its end). A request about a document that is waiting analyzes it at once.
    /// </summary>
    private const int Debounce = 200;

    /// <summary>The messages the reader thread has read, in the order they came (completed at the end of the input).</summary>
    private readonly System.Collections.Concurrent.BlockingCollection<JsonObject> inbox = [];

    /// <summary>Documents changed and not analyzed yet, and when (<see cref="Environment.TickCount64"/>) each is due.</summary>
    private readonly Dictionary<string, long> due = new(StringComparer.Ordinal);

    private int Loop()
    {
        // A reader thread reads messages as they come, so a burst of changes is taken in at once: each document keeps
        // only its latest text and is analyzed once its changes stop (or when a request needs it), not once per change.
        // Messages are handled on this thread, one at a time, in the order they came.
        var reader = new Thread(() =>
        {
            try
            {
                // A message that cannot be read (a bad header, a body that is not JSON) is logged and skipped: the
                // editor's next message is read as usual. Only the end of the input ends the reading.
                while (Read(out var message))
                {
                    if (message is not null)
                        inbox.Add(message);
                }
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
            }
            finally
            {
                inbox.CompleteAdding();
            }
        }) { IsBackground = true, Name = "larva lsp reader" };
        reader.Start();
        // The end of the input (or `exit`) ends the server.
        while (true)
        {
            if (!inbox.TryTake(out var message, Wait()))
            {
                if (inbox.IsCompleted)
                    return 0;
                AnalyzeDue();
                continue;
            }
            try
            {
                if (Handle(message) is false)
                    return shutdown ? 0 : 1;
            }
            catch (LspError e)
            {
                // A request the editor may not make here (a library's name to rename): said to the person, not a failure.
                if (message["id"] is { } id)
                    Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = -32803, ["message"] = e.Message } });
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Console.Error.WriteLine($"larva lsp: {e}");
                if (message["id"] is { } id)
                    Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = -32603, ["message"] = e.Message } });
            }
            AnalyzeDue();
        }
    }

    /// <summary>How long the loop waits for the next message: until the first waiting document is due (forever when none is).</summary>
    private int Wait()
    {
        if (due.Count == 0)
            return Timeout.Infinite;
        return (int)Math.Clamp(due.Values.Min() - Environment.TickCount64, 0, Debounce);
    }

    /// <summary>The waiting documents whose time has come, analyzed (and their diagnostics published).</summary>
    private void AnalyzeDue()
    {
        while (due.Count > 0)
        {
            long now = Environment.TickCount64;
            string? next = null;
            foreach (var (uri, at) in due)
            {
                if (at <= now)
                {
                    next = uri;
                    break;
                }
            }
            if (next is null)
                return;
            try
            {
                Flush(next);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Console.Error.WriteLine($"larva lsp: {e}");
            }
        }
    }

    /// <summary>
    /// Before a request is answered: the project files waiting to be analyzed (what they set applies to their sources),
    /// then the document it is about (every waiting one for a request about the workspace), so the answer is about the
    /// latest text. The other waiting documents keep waiting.
    /// </summary>
    private void BeforeRequest(string method, JsonObject? parameters)
    {
        if (due.Count == 0)
            return;
        foreach (var queen in due.Keys.Where(IsQueen).ToList())
            Flush(queen);
        if (parameters?["textDocument"]?["uri"] is JsonValue value && value.TryGetValue(out string? uri))
            Flush(uri);
        else if (method is "workspace/symbol" or "larva/decompile")
        {
            foreach (var waiting in due.Keys.ToList())
                Flush(waiting);
        }
    }

    // ── Transport ──────────────────────────────────────

    /// <summary>
    /// Reads one message: false at the end of the input; true with the message, or with null when what came could not
    /// be read (logged: a header without a Content-Length, a body that is not a JSON object) and the next can be read.
    /// </summary>
    private bool Read(out JsonObject? message)
    {
        message = null;
        int length = -1;
        bool bad = false;
        while (true)
        {
            string? line = ReadLine();
            if (line is null)
                return false;
            if (line.Length == 0)
                break;
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(line.AsSpan(15).Trim(), out length) || length < 0)
                {
                    Log($"bad header `{line}`: the message is skipped");
                    bad = true;
                    length = -1;
                }
            }
        }
        if (length < 0)
        {
            if (!bad)
                Log("a message without Content-Length: skipped");
            return true;
        }
        var buffer = new byte[length];
        int read = 0;
        while (read < length)
        {
            int n = input.Read(buffer, read, length - read);
            if (n == 0)
                return false;
            read += n;
        }
        try
        {
            if (JsonNode.Parse(buffer) is JsonObject parsed)
                message = parsed;
            else
                Log("a message that is not a JSON object: skipped");
        }
        catch (System.Text.Json.JsonException e)
        {
            Log($"a message that is not JSON: skipped ({e.Message})");
        }
        return true;
    }

    /// <summary>A problem with what the editor sent: on standard error, and to the editor (`window/logMessage`) when it can be sent.</summary>
    private void Log(string text)
    {
        Console.Error.WriteLine($"larva lsp: {text}");
        try
        {
            Notify("window/logMessage", new JsonObject { ["type"] = 1, ["message"] = $"larva lsp: {text}" });
        }
        catch (IOException)
        {
            // The editor is gone: the loop ends at the end of the input.
        }
    }

    private string? ReadLine()
    {
        var bytes = new List<byte>();
        while (true)
        {
            int b = input.ReadByte();
            if (b < 0)
                return bytes.Count == 0 ? null : Encoding.ASCII.GetString([.. bytes]);
            if (b == '\n')
                return Encoding.ASCII.GetString([.. bytes]).TrimEnd('\r');
            bytes.Add((byte)b);
        }
    }

    private void Send(JsonObject message)
    {
        byte[] body = Encoding.UTF8.GetBytes(message.ToJsonString());
        byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        lock (output)
        {
            output.Write(header);
            output.Write(body);
            output.Flush();
        }
    }

    private void Reply(JsonNode id, JsonNode? result) =>
        Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result });

    private void Notify(string method, JsonNode parameters) =>
        Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters });

    // ── Messages ───────────────────────────────────────

    private bool? Handle(JsonObject message)
    {
        var id = message["id"];
        if (message["method"] is not JsonValue methodValue || !methodValue.TryGetValue(out string? method))
        {
            // A response to a request (the server sends none: ignored), or a request without a method.
            if (id is not null && !message.ContainsKey("result") && !message.ContainsKey("error"))
                Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = -32600, ["message"] = "a request names its method" } });
            return true;
        }
        var parameters = message["params"] as JsonObject;
        if (id is not null)
            BeforeRequest(method, parameters);
        switch (method)
        {
            case "initialize":
                Roots(parameters);
                Reply(id!, Initialize());
                return true;
            case "initialized":
                return true;
            case "shutdown":
                shutdown = true;
                Reply(id!, null);
                return true;
            case "exit":
                return false;
            case "textDocument/didOpen":
            {
                var document = parameters!["textDocument"]!;
                Changed(document["uri"]!.GetValue<string>(), document["text"]!.GetValue<string>());
                return true;
            }
            case "textDocument/didChange":
            {
                string uri = parameters!["textDocument"]!["uri"]!.GetValue<string>();
                if (parameters["contentChanges"] is JsonArray { Count: > 0 } changes)
                    Changed(uri, changes[^1]!["text"]!.GetValue<string>());
                return true;
            }
            case "workspace/didChangeWatchedFiles":
                // A .queen changed, or a file added or removed: projects are read again, open documents analyzed again.
                // Only sources changed (saved): the projects stay as they are (they name the same files), the open
                // documents are analyzed again (their languages read the other sources from disk).
                if (NeedsReload(parameters?["changes"] as JsonArray))
                    Reload();
                else
                    Refresh();
                return true;
            case "textDocument/didSave":
                // A project file saved in the editor: what it allows (the borrow checker, the default access…) applies now,
                // whether or not the editor also reports it as a watched file.
                if (parameters!["textDocument"]?["uri"]?.GetValue<string>() is { } saved && IsQueen(saved))
                {
                    // Saved: the file is what counts (an open document's text is the file's now). A profile's template
                    // changes what every file of that profile may say.
                    if (documents.ContainsKey(saved) && File.Exists(PathOf(saved)))
                        documents[saved] = File.ReadAllText(PathOf(saved));
                    if (IsTemplate(saved))
                        Larva.Build.Profiles.ProfileCatalog.Invalidate();
                    Reload();
                }
                return true;
            case "textDocument/didClose":
            {
                string uri = parameters!["textDocument"]!["uri"]!.GetValue<string>();
                documents.Remove(uri);
                due.Remove(uri);
                sentTokens.Remove(uri);
                if (analyzed.Remove(uri, out var pack))
                    Ask(pack, "lsp.close", new JsonObject { ["uri"] = uri });
                Notify("textDocument/publishDiagnostics", new JsonObject { ["uri"] = uri, ["diagnostics"] = new JsonArray() });
                return true;
            }
            case "textDocument/completion" when IsQueen(parameters!):
                Reply(id!, QueenAt(parameters!, (p, t, l, c) => QueenFiles.Complete(p, t, l, c, () => ProgramTypesNear(p))));
                return true;
            case "textDocument/hover" when IsQueen(parameters!):
                Reply(id!, QueenAt(parameters!, (p, t, l, c) => QueenFiles.Hover(p, t, l, c, () => ProgramTypesNear(p))));
                return true;
            case "textDocument/completion" when WeaveDirective(parameters!) is { } at:
                Reply(id!, DirectiveCompletion(at));
                return true;
            case "textDocument/hover" when WeaveDirective(parameters!) is { } at && DirectiveHover(at) is { } hover:
                Reply(id!, hover);
                return true;
            case "textDocument/completion":
                Reply(id!, At(parameters!, "lsp.completion"));
                return true;
            case "textDocument/hover":
                Reply(id!, At(parameters!, "lsp.hover"));
                return true;
            case "textDocument/definition" when IsDecompiled(parameters!):
                Reply(id!, DecompiledDefinition(parameters!));
                return true;
            case "textDocument/definition":
                Reply(id!, Definition(At(parameters!, "lsp.definition")));
                return true;
            case "textDocument/codeAction":
                Reply(id!, CodeActions(parameters!));
                return true;
            case "textDocument/formatting":
                Reply(id!, Formatting(parameters!["textDocument"]!["uri"]!.GetValue<string>()));
                return true;
            case "textDocument/references":
                Reply(id!, References(At(parameters!, "lsp.references"), parameters!["context"]?["includeDeclaration"]?.GetValue<bool>() ?? true, parameters!));
                return true;
            case "textDocument/prepareRename":
                Reply(id!, PrepareRename(At(parameters!, "lsp.references"), parameters!));
                return true;
            case "textDocument/rename":
                Reply(id!, Rename(At(parameters!, "lsp.references"), parameters!["newName"]?.GetValue<string>() ?? ""));
                return true;
            case "textDocument/signatureHelp":
                Reply(id!, At(parameters!, "lsp.signatures"));
                return true;
            case "textDocument/documentSymbol":
                Reply(id!, Named(Of(parameters!, "lsp.symbols") as JsonArray));
                return true;
            case "textDocument/semanticTokens/full" when IsDecompiled(parameters!):
                Reply(id!, DecompiledTokens(parameters!) ?? new JsonObject { ["data"] = new JsonArray() });
                return true;
            case "textDocument/semanticTokens/full":
                Reply(id!, Remembered(parameters!, Tokens(parameters!) as JsonObject ?? new JsonObject { ["data"] = new JsonArray() }));
                return true;
            case "textDocument/semanticTokens/full/delta" when !IsDecompiled(parameters!):
                Reply(id!, TokensDelta(parameters!));
                return true;
            case "textDocument/documentHighlight":
                Reply(id!, Highlights(At(parameters!, "lsp.references"), parameters!["textDocument"]!["uri"]!.GetValue<string>()));
                return true;
            case "textDocument/foldingRange":
                Reply(id!, Of(parameters!, "lsp.folding") as JsonArray ?? new JsonArray());
                return true;
            case "textDocument/inlayHint":
                Reply(id!, InlayHints(Of(parameters!, "lsp.hints") as JsonArray, parameters!["range"]));
                return true;
            case "workspace/symbol":
                Reply(id!, WorkspaceSymbols(parameters?["query"]?.GetValue<string>() ?? ""));
                return true;
            case "larva/profiles":
            {
                // The queen profiles a place sees (a document's folder, else the first workspace folder): { uri? } →
                // [{ name, description, kind: builtin|tool|repository|global, file }].
                string? near = parameters?["uri"]?.GetValue<string>() is { } at && at.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                    ? Path.GetDirectoryName(Path.GetFullPath(PathOf(at))) : roots.FirstOrDefault();
                var list = new JsonArray();
                foreach (string name in Larva.Build.Profiles.ProfileCatalog.Names(near))
                {
                    var profile = Larva.Build.Profiles.ProfileCatalog.Get(name, near);
                    string? file = Larva.Build.Profiles.ProfileCatalog.SourceOf(name, near);
                    list.Add((JsonNode)new JsonObject
                    {
                        ["name"] = name,
                        ["description"] = profile?.Description ?? "",
                        ["kind"] = Larva.Build.Profiles.ProfileCatalog.KindOf(name, near),
                        ["file"] = file is null || file.StartsWith("builtin:", StringComparison.Ordinal) ? null : file,
                    });
                }
                Reply(id!, list);
                return true;
            }
            case "larva/profile":
            {
                // One profile's template: { uri?, name? } (the name a queen file's says, by default) → { name, kind, file, text }, or null.
                string? uri = parameters?["uri"]?.GetValue<string>();
                string? path = uri is not null && uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? Path.GetFullPath(PathOf(uri)) : null;
                string? near = path is not null ? Path.GetDirectoryName(path) : roots.FirstOrDefault();
                string? name = parameters?["name"]?.GetValue<string>() ?? (path is null ? null : Larva.Build.Profiles.ProfileCatalog.NameOf(path));
                if (name is null || Larva.Build.Profiles.ProfileCatalog.TextOf(name, near) is not { } text)
                {
                    Reply(id!, null);
                    return true;
                }
                string? source = Larva.Build.Profiles.ProfileCatalog.SourceOf(name, near);
                Reply(id!, new JsonObject
                {
                    ["name"] = name,
                    ["kind"] = Larva.Build.Profiles.ProfileCatalog.KindOf(name, near),
                    ["file"] = source is null || source.StartsWith("builtin:", StringComparison.Ordinal) ? null : source,
                    ["text"] = text,
                });
                return true;
            }
            case "larva/decompile":
            {
                // A type of the catalog as a language's source: { type, language?, bodies? }.
                string? language = parameters!["language"]?.GetValue<string>();
                var pack = (language is null ? null : LanguageRegistry.Named(language)) ?? analyzed.Values.FirstOrDefault() ?? LanguageRegistry.All.FirstOrDefault();
                var decompiled = pack is null ? null : Ask(pack, "lsp.decompile", new JsonObject
                {
                    ["type"] = parameters["type"]!.GetValue<string>(),
                    ["bodies"] = parameters["bodies"]?.GetValue<bool>() ?? true,
                    ["view"] = language,
                });
                Reply(id!, decompiled is null ? null : new JsonObject
                {
                    ["text"] = decompiled["text"]!.GetValue<string>(),
                    ["uri"] = DecompiledUri(Decompiled(decompiled)),
                });
                return true;
            }
            default:
                if (id is not null)
                    Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["error"] = new JsonObject { ["code"] = -32601, ["message"] = $"unknown method {method}" } });
                return true;
        }
    }

    private JsonObject Initialize()
    {
        // The token legend: each language's token types after the ones before (its tokens are moved by its offset).
        foreach (var pack in LanguageRegistry.All)
        {
            try
            {
                tokenOffset[pack] = tokenTypes.Count;
                foreach (var type in pack.Info["tokenTypes"] as JsonArray ?? [])
                    tokenTypes.Add(type!.GetValue<string>());
            }
            catch (LanguagePackException e)
            {
                Console.Error.WriteLine($"larva lsp: {e.Message}");
                tokenOffset.Remove(pack);
            }
        }
        return new JsonObject
        {
            ["capabilities"] = new JsonObject
            {
                // Full text on each change, and a notice when a document is saved (a saved .queen reloads its project).
                ["textDocumentSync"] = new JsonObject { ["openClose"] = true, ["change"] = 1, ["save"] = new JsonObject { ["includeText"] = false } },
                ["completionProvider"] = new JsonObject { ["triggerCharacters"] = new JsonArray(".", ":", "/", "[", "@") },
                ["hoverProvider"] = true,
                ["definitionProvider"] = true,
                ["referencesProvider"] = true,
                ["documentFormattingProvider"] = true,
                ["codeActionProvider"] = new JsonObject { ["codeActionKinds"] = new JsonArray("quickfix") },
                ["documentHighlightProvider"] = true,
                ["foldingRangeProvider"] = true,
                ["inlayHintProvider"] = true,
                ["renameProvider"] = new JsonObject { ["prepareProvider"] = true },
                ["signatureHelpProvider"] = new JsonObject { ["triggerCharacters"] = new JsonArray("(", ",") },
                ["documentSymbolProvider"] = true,
                ["workspaceSymbolProvider"] = true,
                ["semanticTokensProvider"] = new JsonObject
                {
                    ["legend"] = new JsonObject
                    {
                        ["tokenTypes"] = new JsonArray([.. tokenTypes.Select(t => (JsonNode)t)]),
                        ["tokenModifiers"] = new JsonArray("declaration", "static", "readonly", "defaultLibrary"),
                    },
                    ["full"] = new JsonObject { ["delta"] = true },
                },
            },
            ["serverInfo"] = new JsonObject { ["name"] = "larva", ["version"] = LarvaVersion.Current },
        };
    }

    /// <summary>A request to a language pack: its answer, or null (what went wrong goes to stderr).</summary>
    private static JsonNode? Ask(LanguagePack pack, string method, JsonObject parameters)
    {
        try
        {
            return pack.Call(method, parameters);
        }
        catch (LanguagePackException e)
        {
            Console.Error.WriteLine($"larva lsp: {e.Message}");
            return null;
        }
    }

    // ── Projects ───────────────────────────────────────

    /// <summary>
    /// What a source file is analyzed with: the other sources of its program (its `.queen` project's, with its same-GC
    /// dependencies', or its folder's) and the libraries of the workspace its language makes once per <c>Key</c>: System.Core,
    /// the Larva libraries the project names (`assembly:`), and its dependencies built for another GC (compiled by the
    /// language as references of their own domain).
    /// </summary>
    private sealed record Project(string Stamp, List<string> Assemblies, List<string> Sources, JsonArray References, JsonArray Foreign, JsonObject Options)
    {
        /// <summary>The project as read (null: a folder without one, built with this machine's defaults).</summary>
        public Larva.Build.QueenProject? Queen { get; init; }

        /// <summary>
        /// The workspace's key: the project as read, what its frontend is told, and its assemblies' write times (one rebuilt
        /// makes a new one).
        /// </summary>
        public string Key => Stamp + "|" + Options.ToJsonString() + string.Concat(Assemblies.Select(a => "|" + File.GetLastWriteTimeUtc(a).Ticks));

        /// <summary>What the project gives its sources (not when it was read): a project file edited to the same changes nothing.</summary>
        public string Settings => Options.ToJsonString() + "|" + string.Join("|", Sources) + "|" + string.Join("|", Assemblies) + "|" + Foreign.ToJsonString();
    }

    private readonly Dictionary<string, Project> projects = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>System.Core, as the language packs are given it (found once).</summary>
    private JsonObject? core;
    private string? coreKey;

    private JsonObject? Core()
    {
        if (core is not null)
            return core;
        if (SourceBuild.CoreLibrary(coreFolder, noCache: false, out _, out string? corePath) is not { } bytes)
            return null;
        coreKey = "core|" + (corePath ?? "data");
        coreBytes = bytes;
        // Larva's other libraries too (System.Bindings: a binding profile is analyzed against what it derives from; System.Data, System.Web.Server...).
        standard.Clear();
        standardBytes.Clear();
        foreach (string library in SourceBuild.StandardLibraries)
        {
            if (BindProfile.StandardLibrary(library, bytes, out string? libraryPath, quiet: true) is not { } libraryBytes)
                continue;
            standardBytes.Add(libraryBytes);
            standard.Add(libraryPath is not null ? LanguagePack.Reference(libraryPath) : LanguagePack.Reference(libraryBytes));
        }
        return core = SourceBuild.CoreReference(bytes, corePath);
    }

    /// <summary>System.Core itself, as read with <see cref="core"/>: linked into the background borrow check (read again only on a reload).</summary>
    private byte[]? coreBytes;

    /// <summary><see cref="SourceBuild.StandardLibraries"/> (those there are), given to every analysis with System.Core.</summary>
    private readonly List<JsonObject> standard = [];

    /// <summary>Those libraries themselves: linked into the background borrow check with System.Core, as a build links them.</summary>
    private readonly List<byte[]> standardBytes = [];

    private JsonArray Libraries(JsonObject coreReference) =>
        [coreReference.DeepClone(), .. standard.Select(r => r.DeepClone())];

    /// <summary>
    /// The project a file in <paramref name="folder"/> belongs to: the nearest `project.queen` up, not above the top of
    /// its repository or the editor's workspace folders (a project file above them is not this code's).
    /// </summary>
    private string? FindQueen(string? folder) =>
        folder is not null && Directory.Exists(folder) ? Larva.Build.QueenProject.Nearest(folder, roots) : null;

    /// <summary>The editor's workspace folders (`rootUri` and `workspaceFolders` of `initialize`).</summary>
    private readonly List<string> roots = [];

    private void Roots(JsonObject? parameters)
    {
        roots.Clear();
        foreach (var folder in parameters?["workspaceFolders"] as JsonArray ?? [])
        {
            if (folder?["uri"]?.GetValue<string>() is { } uri && uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                roots.Add(Path.GetFullPath(PathOf(uri)));
        }
        if (roots.Count == 0 && parameters?["rootUri"] is JsonValue root && root.TryGetValue(out string? rootUri) && rootUri.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            roots.Add(Path.GetFullPath(PathOf(rootUri)));
    }

    private Project? ProjectOf(string path)
    {
        if (Core() is not { } coreReference)
            return null;
        if (FindQueen(Path.GetDirectoryName(path)) is not { } queen)
            return Loose(path, coreReference);
        // The project as the editor has it (an open .queen applies before it is saved), and the machine's defaults
        // (`larva config` changes what a project that does not say gets).
        string? editing = OpenText(queen);
        string stamp = (editing is null ? Stamp(queen) : $"{queen}|open|{editing.GetHashCode()}") + "|" + Stamp(Larva.Build.LarvaDefaults.ConfigPath);
        if (projects.TryGetValue(queen, out var cached) && cached.Stamp == stamp)
            return cached;
        var diagnostics = new List<Larva.Build.QueenDiagnostic>();
        var project = editing is null ? Larva.Build.QueenProject.Load(queen, null, diagnostics, Hive.HiveResolver.Create()) : Larva.Build.QueenProject.LoadText(queen, editing, diagnostics, Hive.HiveResolver.Create());
        // A project file with errors (its own diagnostics say which): the project as it last read, else the file on its own.
        if (project is null)
            return cached ?? Loose(path, coreReference);
        var references = Libraries(coreReference);
        var assemblies = new List<string>();
        foreach (string assembly in project.AllLibraries().Where(Larva.Build.QueenProject.IsAssembly))
        {
            if (File.Exists(assembly))
            {
                references.Add((JsonNode)LanguagePack.Reference(assembly));
                assemblies.Add(assembly);
            }
            else
                Console.Error.WriteLine($"larva lsp: cannot read {assembly}: not found");
        }
        var foreign = project.Dependencies.Where(d => d.Gc != project.Gc).ToList();
        var foreignSources = new HashSet<string>(foreign.SelectMany(d => d.AllSources()), StringComparer.OrdinalIgnoreCase);
        var foreignList = new JsonArray([.. foreign.Select(d => (JsonNode)new JsonObject
        {
            ["name"] = d.Name,
            ["sources"] = new JsonArray([.. d.AllSources().Select(s => (JsonNode)s)]),
        })]);
        // With its tests: the editor has the whole project.
        var sources = project.AllSources().Where(s => !foreignSources.Contains(s)).Concat(project.TestSources).ToList();
        var loaded = new Project(stamp, assemblies, sources, references, foreignList, project.FrontendOptions()) { Queen = project };
        projects[queen] = loaded;
        return loaded;
    }

    /// <summary>A file of no project: the other sources of its folder, against System.Core, with this machine's defaults.</summary>
    private Project Loose(string path, JsonObject coreReference)
    {
        string? folder = Path.GetDirectoryName(path);
        var files = folder is not null && Directory.Exists(folder) ? Directory.EnumerateFiles(folder).Where(f => LanguageRegistry.IsSource(f) || ViewFiles.Is(f)).ToList() : [];
        return new Project(coreKey!, [], files, Libraries(coreReference), [], Larva.Build.LarvaDefaults.FrontendOptions());
    }

    /// <summary>The text of a project file open in the editor (null when it is not open).</summary>
    private string? OpenText(string queen)
    {
        foreach (var (uri, text) in documents)
        {
            if (uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && string.Equals(Path.GetFullPath(PathOf(uri)), queen, StringComparison.OrdinalIgnoreCase))
                return text;
        }
        return null;
    }

    /// <summary>
    /// A project file edited (not saved yet): the open sources of its project analyzed again when what it sets changed
    /// (the borrow checker, unsafe code, the default access, its dependencies…).
    /// </summary>
    private void ProjectEdited(string uri)
    {
        string queen = Path.GetFullPath(PathOf(uri));
        string? before = projects.GetValueOrDefault(queen)?.Settings;
        bool? changed = null;
        foreach (var (openUri, openText) in documents.ToList())
        {
            if (!openUri.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || IsQueen(openUri))
                continue;
            string path = PathOf(openUri);
            if (FindQueen(Path.GetDirectoryName(path)) is not { } its || !string.Equals(Path.GetFullPath(its), queen, StringComparison.OrdinalIgnoreCase))
                continue;
            changed ??= before is not null && ProjectOf(path)?.Settings != before;
            if (changed == true)
                Changed(openUri, openText);
        }
    }

    /// <summary>The project file and its write time: when it changes, the project is read again.</summary>
    private static string Stamp(string queen) => $"{queen}|{(File.Exists(queen) ? File.GetLastWriteTimeUtc(queen).Ticks : 0)}";

    private static string PathOf(string uri) => uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? FilePath(uri["file:".Length..]) : uri;

    /// <summary>
    /// The file a URI's path names (what follows <c>file:</c> or <c>larva:</c>). Editors escape it as they like: VS Code
    /// sends <c>file:///c%3A/Users/a%20b</c>, which <see cref="Uri.LocalPath"/> reads as <c>/c:/Users/a b</c>.
    /// </summary>
    internal static string FilePath(string rest)
    {
        string path = Uri.UnescapeDataString(rest);
        // `//server/share/…` is a network path; `///c:/…` (or `/c:/…`) a drive's.
        if (path.StartsWith("//", StringComparison.Ordinal) && !path.StartsWith("///", StringComparison.Ordinal))
            return OperatingSystem.IsWindows() ? @"\\" + path[2..].Replace('/', '\\') : path;
        path = "/" + path.TrimStart('/');
        if (OperatingSystem.IsWindows())
        {
            if (path.Length >= 3 && path[2] == ':')
                path = path[1..];
            path = path.Replace('/', '\\');
        }
        return path;
    }

    private static string UriOf(string path) => new Uri(Path.GetFullPath(path)).AbsoluteUri;

    /// <summary>A project file (`.queen`).</summary>
    private static bool IsQueen(string uri) => uri.EndsWith(".queen", StringComparison.OrdinalIgnoreCase) || IsTemplate(uri);

    /// <summary>A queen profile's template (`.tqueen`).</summary>
    private static bool IsTemplate(string uri) => uri.EndsWith(".tqueen", StringComparison.OrdinalIgnoreCase);

    private static bool IsQueen(JsonObject parameters) => IsQueen(parameters["textDocument"]!["uri"]!.GetValue<string>());

    /// <summary>A `.queen` feature at the request's position, over the document's current text.</summary>
    /// <summary>
    /// A language's outline as the editor takes it: a symbol with no name (a declaration still being written) is left
    /// out, its children in its place; the editor refuses the whole outline for one of them.
    /// </summary>
    internal static JsonArray Named(JsonArray? symbols)
    {
        var named = new JsonArray();
        foreach (var symbol in symbols ?? [])
        {
            if (symbol is not JsonObject item)
                continue;
            var children = item["children"] as JsonArray;
            if (string.IsNullOrWhiteSpace((string?)item["name"]))
            {
                foreach (var child in Named(children))
                    named.Add(child!.DeepClone());
                continue;
            }
            var copy = (JsonObject)item.DeepClone();
            if (children is not null)
                copy["children"] = Named(children);
            named.Add(copy);
        }
        return named;
    }

    private JsonNode? QueenAt(JsonObject parameters, Func<string, string, int, int, JsonNode?> feature)
    {
        string uri = parameters["textDocument"]!["uri"]!.GetValue<string>();
        if (!documents.TryGetValue(uri, out var text))
            return null;
        var position = parameters["position"]!;
        return feature(PathOf(uri), text, position["line"]!.GetValue<int>(), position["character"]!.GetValue<int>());
    }

    /// <summary>Whether a queen file sets a key whose type is a <c>TYPE</c>.</summary>
    private static bool HasTypeValues(Larva.Build.QueenDocument document, Larva.Build.Profiles.QueenProfile profile) =>
        document.Chunks.Any(c => profile.Chunk(c.Name) is { } spec && c.Entries.Any(e => Larva.Build.Profiles.QueenValidator.TypeOf(spec.Key(e.Key)?.Type) is not null));

    /// <summary>The types of each project's program (for TYPE values), by project file, with what they were made from.</summary>
    private readonly Dictionary<string, (string Key, Larva.Build.Profiles.ProgramTypes Types)> programTypes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The types of the program a queen file belongs to (its project's sources as the editor has them, its libraries),
    /// compiled once and again only when a source changes; null when there is no project or it does not compile.
    /// </summary>
    private Larva.Build.Profiles.ProgramTypes? ProgramTypesNear(string queenPath)
    {
        if (ProjectOf(Path.GetFullPath(queenPath)) is not { Queen: { } queen } project || coreBytes is null)
            return null;
        var pack = project.Sources.Select(LanguageRegistry.ForFile).FirstOrDefault(p => p is not null);
        if (pack is null)
            return null;
        var sources = project.Sources.Where(s => LanguageRegistry.ForFile(s) == pack).ToList();
        var texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (openUri, text) in documents)
        {
            if (openUri.StartsWith("file:", StringComparison.OrdinalIgnoreCase) && sources.Contains(PathOf(openUri), StringComparer.OrdinalIgnoreCase))
                texts[PathOf(openUri)] = text;
        }
        string key = project.Key + string.Concat(sources.Select(s => "|" + (texts.TryGetValue(s, out var open) ? open.GetHashCode() : File.GetLastWriteTimeUtc(s).Ticks)));
        if (programTypes.TryGetValue(queen.File, out var known) && known.Key == key)
            return known.Types;
        var references = project.References.Select(r => (JsonObject)r!.DeepClone()).ToList();
        var compiled = SourceBuild.Compile(pack, sources, "Program", references, texts: texts, options: project.Options, quiet: true);
        if (compiled?.Assembly is not { } programBytes)
            return known.Types; // the last types there were (the program does not compile now)
        var linked = Larva.Hir.Linking.HirLinker.Link("Program", [coreBytes, .. standardBytes, .. project.Assemblies.Select(AssemblyBytes), programBytes]);
        if (!linked.Success || linked.Assembly is null)
            return known.Types;
        var types = TypeIndex.Of(linked.Assembly, sources);
        programTypes[queen.File] = (key, types);
        return types;
    }

    /// <summary>
    /// A queen file: what its profile says of its current text (a project's: the project reader's diagnostics, QN…), or a
    /// profile's template: its own problems (TQ…). Never a language's.
    /// </summary>
    private void QueenChanged(string uri, string text)
    {
        string path = PathOf(uri);
        var problems = new List<Larva.Build.QueenDiagnostic>();
        if (IsTemplate(uri))
        {
            // The profile is named after its folder; the profile it extends is the catalog's.
            string name = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(path))) ?? "";
            Larva.Build.Profiles.ProfileParser.Parse(text, path, name, problems, other => Larva.Build.Profiles.ProfileCatalog.Get(other, Path.GetDirectoryName(Path.GetFullPath(path))));
        }
        else if (!Larva.Build.Profiles.ProfileCatalog.IsProjectFile(path) && Larva.Build.Profiles.ProfileCatalog.ForFile(path) is { } profile)
        {
            // A file of another profile: checked against it.
            if (Larva.Build.QueenParser.Parse(text, path, problems) is { } document)
                Larva.Build.Profiles.QueenValidator.Validate(document, profile, problems);
        }
        else
            Larva.Build.QueenProject.LoadText(path, text, problems);
        // TYPE values: checked against the program's types (only when the file has one: the program is compiled for it).
        if (!IsTemplate(uri) && !problems.Any(p => p.IsError) && Larva.Build.Profiles.ProfileCatalog.ForFile(path) is { } typed
            && Larva.Build.QueenParser.Parse(text, path, []) is { } read && HasTypeValues(read, typed) && ProgramTypesNear(path) is { } types)
            Larva.Build.Profiles.QueenValidator.CheckTypes(read, typed, types, problems);
        var diagnostics = new JsonArray();
        var lines = text.Split('\n');
        foreach (var problem in problems)
        {
            bool here = string.Equals(Path.GetFullPath(problem.File), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase);
            int line = here ? Math.Max(0, problem.Line - 1) : 0;
            int column = here ? Math.Max(0, problem.Column - 1) : 0;
            int end = line < lines.Length ? Math.Max(column + 1, lines[line].TrimEnd('\r').Length) : column + 1;
            diagnostics.Add((JsonNode)new JsonObject
            {
                ["range"] = Range(line, column, line, end),
                ["severity"] = problem.IsError ? 1 : 2,
                ["code"] = problem.Code,
                ["source"] = "queen",
                ["message"] = here ? problem.Message : $"{Path.GetFileName(problem.File)}({problem.Line},{problem.Column}): {problem.Message}",
            });
        }
        Notify("textDocument/publishDiagnostics", new JsonObject { ["uri"] = uri, ["diagnostics"] = diagnostics });
    }

    /// <summary>Every project read again and every open document analyzed again (a project file changed).</summary>
    private void Reload()
    {
        projects.Clear();
        core = null;
        foreach (var pack in analyzed.Values.Distinct().ToList())
            Ask(pack, "lsp.reset", []);
        analyzed.Clear();
        foreach (var (openUri, openText) in documents.ToList())
            Changed(openUri, openText);
    }

    /// <summary>Every open source analyzed again (a source of theirs changed on disk), with the projects and libraries as they are.</summary>
    private void Refresh()
    {
        foreach (var (openUri, openText) in documents.ToList())
        {
            if (!IsQueen(openUri))
                Changed(openUri, openText);
        }
    }

    /// <summary>
    /// Whether watched files changed so that the projects must be read again: a `.queen` (created, changed or deleted), a
    /// file created or deleted (a project's patterns may name it), anything that is not a source (or that is not said),
    /// or a source of System.Core or another of Larva's libraries (the libraries are compiled again). A source only changed does not.
    /// </summary>
    private bool NeedsReload(JsonArray? changes)
    {
        if (changes is null || changes.Count == 0)
            return true;
        foreach (var change in changes)
        {
            if (change?["uri"]?.GetValue<string>() is not { } uri || change["type"]?.GetValue<int>() != 2)
                return true;
            string path = PathOf(uri);
            if (IsQueen(uri) || !uri.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || !LanguageRegistry.IsSource(path))
                return true;
            string full = Path.GetFullPath(path);
            if (LibrarySourceFolders().Any(folder => full.StartsWith(folder, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }

    /// <summary>The folders of System.Core's and Larva's other libraries' sources when this larva compiles them from sources (a working copy).</summary>
    private List<string> LibrarySourceFolders() => librarySourceFolders ??= FindLibrarySourceFolders();

    private List<string>? librarySourceFolders;

    private List<string> FindLibrarySourceFolders()
    {
        var folders = new List<string>();
        void Add(string? folder)
        {
            if (folder is not null && Directory.Exists(folder))
                folders.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar);
        }
        Add(coreFolder ?? Environment.GetEnvironmentVariable("LARVA_CORE"));
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            Add(Path.Combine(dir.FullName, "Library", "System.Core"));
            foreach (string library in SourceBuild.StandardLibraries)
                Add(Path.Combine(dir.FullName, "Library", library));
        }
        return folders;
    }

    /// <summary>A document's new text: kept, and the document analyzed a moment after its last change (<see cref="Debounce"/>).</summary>
    private void Changed(string uri, string text)
    {
        documents[uri] = text;
        analyzed.Remove(uri);
        // A library type's decompiled source: read-only and not the program's (its names are known from the decompiler).
        if (uri.StartsWith("larva:", StringComparison.OrdinalIgnoreCase))
            return;
        due[uri] = Environment.TickCount64 + Debounce;
    }

    /// <summary>A document waiting to be analyzed, analyzed now (its latest text), and its diagnostics published.</summary>
    private void Flush(string uri)
    {
        if (!due.Remove(uri) || !documents.TryGetValue(uri, out var text))
            return;
        if (IsQueen(uri))
        {
            QueenChanged(uri, text);
            if (!IsTemplate(uri))
                ProjectEdited(uri);
            return;
        }
        if (Analyze(uri) is { } diagnostics)
        {
            Notify("textDocument/publishDiagnostics", new JsonObject { ["uri"] = uri, ["diagnostics"] = diagnostics });
            if (!ViewFiles.Is(PathOf(uri)))
                BorrowCheckLater(uri, diagnostics);
        }
    }

    // ── The borrow checker ─────────────────────────────

    /// <summary>Each open document's diagnostics from its last analysis (the borrow checker's are added to them).</summary>
    private readonly Dictionary<string, JsonArray> analysisDiagnostics = new(StringComparer.Ordinal);

    /// <summary>Bumped by each edit: a borrow check started before the latest one publishes nothing.</summary>
    private int borrowGeneration;

    /// <summary>
    /// When the document's project checks borrows (BUILD <c>borrowcheck: enforce</c> or <c>warn</c>, or this machine's
    /// default) and its analysis found no errors: the program is compiled, lowered and borrow checked in the background
    /// a moment after the last edit, and each open document of it gets the borrow errors on its lines.
    /// </summary>
    private void BorrowCheckLater(string uri, JsonNode diagnostics)
    {
        int generation = Interlocked.Increment(ref borrowGeneration);
        analysisDiagnostics[uri] = diagnostics as JsonArray ?? [];
        string path = PathOf(uri);
        if (LanguageRegistry.ForFile(path) is not { } pack || ProjectOf(path) is not { } project)
            return;
        var mode = project.Queen?.BorrowCheck ?? Larva.Build.LarvaDefaults.BorrowCheck();
        if (mode == Larva.IR.BorrowCheckMode.Off || project.Foreign.Count > 0
            || analysisDiagnostics[uri].Any(d => d?["severity"]?.GetValue<int>() == 1))
            return;
        // What the editor has now (open documents as they are), taken on this thread.
        var texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (openUri, text) in documents)
        {
            if (openUri.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                texts[PathOf(openUri)] = text;
        }
        var sources = project.Sources.Where(s => LanguageRegistry.ForFile(s) == pack).ToList();
        if (!sources.Contains(path, StringComparer.OrdinalIgnoreCase))
            sources.Add(path);
        var openInProject = documents.Keys.Where(u => sources.Contains(PathOf(u), StringComparer.OrdinalIgnoreCase)).ToList();
        var analyses = openInProject.ToDictionary(u => u, u => (JsonArray)(analysisDiagnostics.GetValueOrDefault(u) ?? []).DeepClone());
        // The libraries as this thread read them (System.Core once, until a reload).
        var libraries = new List<byte[]>();
        if (coreBytes is not null)
            libraries.Add(coreBytes);
        libraries.AddRange(standardBytes);
        Task.Run(async () =>
        {
            await Task.Delay(400);
            if (generation != Volatile.Read(ref borrowGeneration))
                return;
            IReadOnlyList<Larva.IR.Analysis.BorrowError> errors;
            // One borrow check at a time: one that waited for another is not run when a newer edit came meanwhile.
            await borrowChecking.WaitAsync();
            try
            {
                if (generation != Volatile.Read(ref borrowGeneration))
                    return;
                errors = BorrowErrors(pack, project, sources, texts, libraries);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine($"larva lsp: borrow check: {e.Message}");
                return;
            }
            finally
            {
                borrowChecking.Release();
            }
            if (generation != Volatile.Read(ref borrowGeneration))
                return;
            foreach (var openUri in openInProject)
            {
                string file = Path.GetFullPath(PathOf(openUri));
                var all = analyses[openUri];
                var lines = texts.GetValueOrDefault(PathOf(openUri), "").Split('\n');
                foreach (var error in errors.Where(e => e.Source is { } s && string.Equals(Path.GetFullPath(s.File), file, StringComparison.OrdinalIgnoreCase)))
                {
                    var at = error.Source!.Value;
                    int line = at.Line - 1, start = Math.Max(0, at.Column - 1);
                    int end = line < lines.Length ? Math.Max(start + 1, lines[line].TrimEnd('\r').Length) : start + 1;
                    all.Add((JsonNode)new JsonObject
                    {
                        ["range"] = new JsonObject
                        {
                            ["start"] = new JsonObject { ["line"] = line, ["character"] = start },
                            ["end"] = new JsonObject { ["line"] = line, ["character"] = end },
                        },
                        ["severity"] = mode == Larva.IR.BorrowCheckMode.Enforce ? 1 : 2,
                        ["code"] = error.Kind.ToString(),
                        ["source"] = "borrow checker",
                        ["message"] = error.Message,
                    });
                }
                Notify("textDocument/publishDiagnostics", new JsonObject { ["uri"] = openUri, ["diagnostics"] = all });
            }
        });
    }

    /// <summary>The program compiled as the editor has it, linked with its libraries, lowered, and its own functions borrow checked.</summary>
    private IReadOnlyList<Larva.IR.Analysis.BorrowError> BorrowErrors(LanguagePack pack, Project project, List<string> sources, Dictionary<string, string> texts, List<byte[]> libraries)
    {
        if (libraries.Count == 0)
            return Failed("System.Core not found");
        var references = project.References.Select(r => (JsonObject)r!.DeepClone()).ToList();
        var compiled = SourceBuild.Compile(pack, sources, "Program", references, texts: texts, options: project.Options, quiet: true);
        if (compiled?.Assembly is not { } programBytes)
            return Failed("the program did not compile (its analysis found no error)");
        // The same libraries a build links: System.Core, its others (the analysis compiled against them, so the
        // program may reference it) and the project's assemblies.
        var linked = Larva.Hir.Linking.HirLinker.Link("Program", [.. libraries, .. project.Assemblies.Select(AssemblyBytes), programBytes]);
        if (!linked.Success)
            return Failed("link: " + string.Join("; ", linked.Errors));
        var lowered = Larva.Hir.Lowering.HirLowerer.Lower(linked.Assembly!, new Larva.Hir.Lowering.LoweringOptions
        {
            StaticConstructorsFromEntry = true,
            Gc = project.Queen?.Gc ?? Larva.IR.GcConfig.Default,
        });
        if (!lowered.Success || lowered.Module is not { } module)
            return Failed("lowering: " + string.Join("; ", lowered.Errors));
        // Only the program's own functions: the libraries were checked when they were built.
        var files = new HashSet<string>(sources.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
        var errors = new List<Larva.IR.Analysis.BorrowError>();
        foreach (var function in module.Functions)
        {
            if (function.IsDeclaration || function.Positions is not { Count: > 0 } positions || !positions.Values.Any(p => files.Contains(Path.GetFullPath(p.File))))
                continue;
            errors.AddRange(Larva.IR.Analysis.BorrowChecker.Check(function, module, project.Queen?.Gc ?? Larva.IR.GcConfig.Default));
        }
        return errors;
    }

    /// <summary>One background borrow check at a time.</summary>
    private readonly SemaphoreSlim borrowChecking = new(1, 1);

    /// <summary>The project assemblies the borrow check links, as last read (read again when the file is written).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime Written, long Length, byte[] Bytes)> assemblyBytes = new(StringComparer.OrdinalIgnoreCase);

    private static byte[] AssemblyBytes(string path)
    {
        var file = new FileInfo(path);
        if (assemblyBytes.TryGetValue(path, out var known) && known.Written == file.LastWriteTimeUtc && known.Length == file.Length)
            return known.Bytes;
        byte[] bytes = File.ReadAllBytes(path);
        assemblyBytes[path] = (file.LastWriteTimeUtc, bytes.Length, bytes);
        return bytes;
    }

    /// <summary>A background borrow check that could not run: said in the server's log (never silently nothing), no errors.</summary>
    private IReadOnlyList<Larva.IR.Analysis.BorrowError> Failed(string why)
    {
        Console.Error.WriteLine($"larva lsp: borrow check: {why}");
        Notify("window/logMessage", new JsonObject { ["type"] = 1, ["message"] = $"larva lsp: borrow check: {why}" });
        return [];
    }

    /// <summary>The document analyzed by its language with the rest of its program: the diagnostics, or null.</summary>
    private JsonNode? Analyze(string uri)
    {
        if (!documents.TryGetValue(uri, out var text))
            return null;
        string path = PathOf(uri);
        bool isView = ViewFiles.Is(path);
        if (ProjectOf(path) is not { } project)
            return null;
        var pack = isView ? ViewFiles.LanguageOf(text, project.Sources.Where(s => !ViewFiles.Is(s))) : LanguageRegistry.ForFile(path);
        if (pack is null)
            return null;
        // The other open documents of the program, as they are in the editor.
        var open = new JsonObject();
        foreach (var (otherUri, otherText) in documents)
        {
            if (otherUri != uri && otherUri.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                open[PathOf(otherUri)] = otherText;
        }
        // The program's views (.weave), as the editor has them: the language writes their code into its classes, so a
        // view's code is analyzed with the class it joins, and a class with the code its view adds to it.
        var viewTexts = new List<(string Path, string Text)>();
        foreach (string view in project.Sources.Where(ViewFiles.Is).Append(path).Where(ViewFiles.Is).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string full = Path.GetFullPath(view);
            if (string.Equals(full, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
                viewTexts.Add((view, text));
            else if (documents.FirstOrDefault(d => d.Key.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
                         && string.Equals(Path.GetFullPath(PathOf(d.Key)), full, StringComparison.OrdinalIgnoreCase)).Value is { } openText)
                viewTexts.Add((view, openText));
            else if (File.Exists(view))
                viewTexts.Add((view, File.ReadAllText(view)));
        }
        JsonArray? views = null;
        Larva.Views.ViewDocument? read = null;
        if (viewTexts.Count > 0 && pack.Manifest["views"] is JsonObject)
        {
            var (requests, documentsRead) = ViewFiles.ReadTexts(viewTexts, pack);
            views = requests;
            read = isView ? documentsRead.GetValueOrDefault(path) : null;
        }
        var request = new JsonObject
        {
            ["uri"] = uri,
            ["path"] = path,
            ["text"] = text,
            ["others"] = new JsonArray([.. project.Sources.Where(s => LanguageRegistry.ForFile(s) == pack).Select(s => (JsonNode)s)]),
            ["open"] = open,
            ["workspace"] = new JsonObject
            {
                ["key"] = project.Key,
                ["options"] = project.Options.DeepClone(),
                ["references"] = project.References.DeepClone(),
                ["foreign"] = project.Foreign.DeepClone(),
            },
        };
        if (views is not null)
            request["views"] = views;
        // A view its language cannot write: only what is wrong in its markup.
        var diagnostics = isView && views is null ? new JsonArray() : Ask(pack, "lsp.analyze", request) as JsonArray;
        if (diagnostics is null)
            return null;
        foreach (var problem in read?.Diagnostics ?? [])
        {
            var (line, column) = read!.LineColumn(problem.Offset);
            diagnostics.Add((JsonNode)new JsonObject
            {
                ["range"] = Range(line - 1, column - 1, line - 1, column - 1 + problem.Length),
                ["severity"] = problem.Warning ? 2 : 1,
                ["code"] = problem.Code,
                ["source"] = "weave",
                ["message"] = problem.Message,
            });
        }
        analyzed[uri] = pack;
        return diagnostics;
    }

    /// <summary>The language that analyzed the document (analyzing it again when it is no longer current).</summary>
    private LanguagePack? PackOf(string uri)
    {
        if (analyzed.TryGetValue(uri, out var pack))
            return pack;
        return Analyze(uri) is not null ? analyzed.GetValueOrDefault(uri) : null;
    }

    /// <summary>A document's feature from its language: <c>{uri}</c>.</summary>
    private JsonNode? Of(JsonObject parameters, string method)
    {
        string uri = parameters["textDocument"]!["uri"]!.GetValue<string>();
        return PackOf(uri) is { } pack ? Ask(pack, method, new JsonObject { ["uri"] = uri }) : null;
    }

    /// <summary>A feature at the request's position from the document's language: <c>{uri, line, character}</c>.</summary>
    private JsonNode? At(JsonObject parameters, string method)
    {
        string uri = parameters["textDocument"]!["uri"]!.GetValue<string>();
        if (PackOf(uri) is not { } pack)
            return null;
        var position = parameters["position"]!;
        return Ask(pack, method, new JsonObject
        {
            ["uri"] = uri,
            ["line"] = position["line"]!.GetValue<int>(),
            ["character"] = position["character"]!.GetValue<int>(),
        });
    }

    // ── Weave's directives ─────────────────────────

    /// <summary>
    /// An <c>@word</c> at the start of a line of a .weave, where the position is (the word written so far, the whole word,
    /// where it starts, and the directives there are: Weave's, the language's and the blocks); null elsewhere.
    /// </summary>
    private (string Typed, string Word, int Line, int Start, List<Larva.Views.ViewDirective> Directives)? WeaveDirective(JsonObject parameters)
    {
        string uri = parameters["textDocument"]!["uri"]!.GetValue<string>();
        if (!ViewFiles.Is(PathOf(uri)) || !documents.TryGetValue(uri, out var text))
            return null;
        int line = parameters["position"]!["line"]!.GetValue<int>(), character = parameters["position"]!["character"]!.GetValue<int>();
        string[] lines = text.Split('\n');
        if (line >= lines.Length)
            return null;
        string current = lines[line].TrimEnd('\r');
        int at = current.Length - current.TrimStart().Length;
        if (at >= current.Length || current[at] != '@' || character <= at || character > current.Length)
            return null;
        int end = at + 1;
        while (end < current.Length && (char.IsLetterOrDigit(current[end]) || current[end] == '_'))
            end++;
        if (character > end)
            return null;
        var syntax = ProjectOf(PathOf(uri)) is { } project && ViewFiles.LanguageOf(text, project.Sources.Where(s => !ViewFiles.Is(s))) is { } pack
            ? ViewFiles.Syntax(pack) : Larva.Views.ViewSyntax.C;
        var directives = Larva.Views.ViewParser.Own.Concat(syntax.Directives).Concat(Larva.Views.ViewParser.Blocks).ToList();
        return (current[(at + 1)..character], current[(at + 1)..end], line, at, directives);
    }

    private static JsonObject DirectiveCompletion((string Typed, string Word, int Line, int Start, List<Larva.Views.ViewDirective> Directives) at) => new()
    {
        ["isIncomplete"] = false,
        ["items"] = new JsonArray([.. at.Directives.Where(d => d.Name.StartsWith(at.Typed, StringComparison.Ordinal)).Select(d => (JsonNode)new JsonObject
        {
            ["label"] = "@" + d.Name,
            ["kind"] = 14, // keyword
            ["detail"] = d.Example ?? "@" + d.Name,
            ["documentation"] = d.Help ?? "",
            ["filterText"] = "@" + d.Name,
            ["textEdit"] = new JsonObject { ["range"] = Range(at.Line, at.Start, at.Line, at.Start + 1 + at.Typed.Length), ["newText"] = "@" + d.Name },
        })]),
    };

    private static JsonObject? DirectiveHover((string Typed, string Word, int Line, int Start, List<Larva.Views.ViewDirective> Directives) at)
    {
        if (at.Directives.FirstOrDefault(d => d.Name == at.Word) is not { } directive)
            return null;
        string example = directive.Example is { } e ? $"\n\n```weave\n{e}\n```" : "";
        return new JsonObject
        {
            ["contents"] = new JsonObject { ["kind"] = "markdown", ["value"] = $"**@{directive.Name}**: {directive.Help}{example}" },
            ["range"] = Range(at.Line, at.Start, at.Line, at.Start + 1 + at.Word.Length),
        };
    }

    /// <summary>The document's semantic tokens, their types moved to where its language's are in the legend.</summary>
    private JsonNode? Tokens(JsonObject parameters)
    {
        string uri = parameters["textDocument"]!["uri"]!.GetValue<string>();
        if (PackOf(uri) is not { } pack || Ask(pack, "lsp.tokens", new JsonObject { ["uri"] = uri }) is not JsonObject tokens)
            return null;
        if (tokenOffset.GetValueOrDefault(pack) is int offset and > 0 && tokens["data"] is JsonArray data)
        {
            for (int i = 3; i < data.Count; i += 5)
                data[i] = data[i]!.GetValue<int>() + offset;
        }
        return tokens;
    }

    private static JsonObject Range(int line, int character, int endLine, int endCharacter) => new()
    {
        ["start"] = new JsonObject { ["line"] = Math.Max(0, line), ["character"] = Math.Max(0, character) },
        ["end"] = new JsonObject { ["line"] = Math.Max(0, endLine), ["character"] = Math.Max(0, endCharacter) },
    };

    private static (int Line, int Character) Position(string text, int offset)
    {
        int line = 0, start = 0;
        for (int i = 0; i < offset && i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                line++;
                start = i + 1;
            }
        }
        return (line, offset - start);
    }

    // ── Features larva completes ───────────────────────

    /// <summary>
    /// A definition as the editor goes to it: in the program's own source (a file, or a document open in the editor), or
    /// in a library type's decompiled source (a file written once, opened read-only), at the name.
    /// </summary>
    private JsonNode? Definition(JsonNode? found)
    {
        if (found is null)
            return null;
        if (found["file"]?.GetValue<string>() is { } file)
        {
            int line = found["line"]!.GetValue<int>(), character = found["character"]!.GetValue<int>();
            if (File.Exists(file))
                return Location(UriOf(file), line, character);
            if (documents.Keys.FirstOrDefault(u => string.Equals(PathOf(u), file, StringComparison.OrdinalIgnoreCase)) is { } open)
                return Location(open, line, character);
            return null;
        }
        if (found["decompiled"] is not JsonObject decompiled)
            return null;
        string path = Decompiled(decompiled);
        string text = decompiled["text"]!.GetValue<string>();
        // Where the language says the name is declared (the member's own overload), else the name found in the text.
        int at = decompiled["at"]?.GetValue<int>() ?? -1;
        if (at < 0)
        {
            string name = found["name"]?.GetValue<string>() ?? "";
            at = text.IndexOf(" " + name, StringComparison.Ordinal);
            at = at < 0 ? 0 : at + 1;
        }
        var (l, c) = Position(text, at);
        return Location(DecompiledUri(path), l, c);
    }

    /// <summary>
    /// A decompiled file as the editor opens it: the `larva` scheme (the extension serves its text), so it is read-only
    /// and is not a document of the program (the type is already in the library: as a file it would exist twice).
    /// </summary>
    private static string DecompiledUri(string file) => "larva:" + new Uri(Path.GetFullPath(file)).AbsoluteUri["file:".Length..];

    // ── Decompiled sources ─────────────────────────────

    /// <summary>What each decompiled file's names are (its <c>tokens</c> and <c>links</c>), by its full path.</summary>
    private static readonly Dictionary<string, JsonNode> decompiledNames = new(StringComparer.OrdinalIgnoreCase);

    private static bool IsDecompiled(JsonObject parameters) =>
        parameters["textDocument"]?["uri"]?.GetValue<string>()?.StartsWith("larva:", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>The file a <c>larva:</c> document is.</summary>
    private static string DecompiledPath(string uri) =>
        Path.GetFullPath(FilePath(uri["larva:".Length..]));

    /// <summary>
    /// A decompiled file's names: those its decompilation gave, or (the editor opened it again after a restart) the type
    /// decompiled again, by the file's name, from the library it is in.
    /// </summary>
    private JsonNode? NamesOf(string file)
    {
        if (decompiledNames.TryGetValue(file, out var known))
            return known;
        string type = Path.GetFileNameWithoutExtension(file);
        // Its folder is the library's name (decompiled/System.Core/System.Console.ant).
        if (DecompileType(type, Path.GetFileName(Path.GetDirectoryName(file)), pack: LanguageRegistry.ForFile(file)) is { } again && string.Equals(Decompiled(again), file, StringComparison.OrdinalIgnoreCase))
            return again;
        return null;
    }

    /// <summary>
    /// A type decompiled by a language pack (<paramref name="pack"/>, else the first one the project uses; null when no
    /// catalog is loaded yet or it has no such type): of that library
    /// and arity when known, with where <paramref name="member"/> (a member's key: its overload) is declared.
    /// </summary>
    private JsonNode? DecompileType(string type, string? assembly = null, int? arity = null, string? member = null, LanguagePack? pack = null)
    {
        pack ??= analyzed.Values.FirstOrDefault() ?? LanguageRegistry.All.FirstOrDefault();
        if (pack is null)
            return null;
        var parameters = new JsonObject { ["type"] = type, ["bodies"] = true, ["view"] = pack.Id };
        if (assembly is not null)
            parameters["assembly"] = assembly;
        if (arity is not null)
            parameters["arity"] = arity;
        if (member is not null)
            parameters["member"] = member;
        return Ask(pack, "lsp.decompile", parameters);
    }

    /// <summary>A decompiled file's semantic tokens, from what its decompilation said each name is (in the editor's encoding).</summary>
    private JsonNode? DecompiledTokens(JsonObject parameters)
    {
        string uri = parameters["textDocument"]!["uri"]!.GetValue<string>();
        string file = DecompiledPath(uri);
        if (NamesOf(file)?["tokens"] is not JsonArray tokens || !documents.TryGetValue(uri, out var text) && !File.Exists(file))
            return null;
        text ??= File.ReadAllText(file);
        int offset = LanguageRegistry.ForFile(file) is { } language ? tokenOffset.GetValueOrDefault(language) : 0;
        var data = new JsonArray();
        int lastLine = 0, lastCharacter = 0;
        for (int i = 0; i + 3 < tokens.Count; i += 4)
        {
            int start = tokens[i]!.GetValue<int>(), length = tokens[i + 1]!.GetValue<int>();
            var (line, character) = Position(text, start);
            data.Add(JsonValue.Create(line - lastLine));
            data.Add(JsonValue.Create(line == lastLine ? character - lastCharacter : character));
            data.Add(JsonValue.Create(length));
            data.Add(JsonValue.Create(tokens[i + 2]!.GetValue<int>() + offset));
            data.Add(JsonValue.Create(tokens[i + 3]!.GetValue<int>()));
            (lastLine, lastCharacter) = (line, character);
        }
        return new JsonObject { ["data"] = data };
    }

    /// <summary>
    /// From a name of a decompiled file to its declaration: the type it names (or the type of the member), decompiled to
    /// its own file, at the declared name.
    /// </summary>
    private JsonNode? DecompiledDefinition(JsonObject parameters)
    {
        string uri = parameters["textDocument"]!["uri"]!.GetValue<string>();
        string file = DecompiledPath(uri);
        if (NamesOf(file)?["links"] is not JsonArray links)
            return null;
        string text = documents.TryGetValue(uri, out var open) ? open : File.Exists(file) ? File.ReadAllText(file) : "";
        int at = OffsetOf(text, parameters["position"]!["line"]!.GetValue<int>(), parameters["position"]!["character"]!.GetValue<int>());
        var link = links.FirstOrDefault(l => l!["offset"]!.GetValue<int>() <= at && at <= l["offset"]!.GetValue<int>() + l["length"]!.GetValue<int>());
        if (link is null || DecompileType(link["type"]!.GetValue<string>(), link["assembly"]?.GetValue<string>(), link["arity"]?.GetValue<int>(),
                link["key"]?.GetValue<string>() ?? link["member"]?.GetValue<string>(), LanguageRegistry.ForFile(file)) is not { } target)
            return null;
        string path = Decompiled(target);
        string targetText = target["text"]!.GetValue<string>();
        // The declared name: the member's (its overload), else the type's own.
        var (line, character) = Position(targetText, target["at"]?.GetValue<int>() ?? 0);
        return Location(DecompiledUri(path), line, character);
    }

    private static int OffsetOf(string text, int line, int character)
    {
        int offset = 0;
        for (int l = 0; l < line && offset < text.Length; l++)
        {
            int next = text.IndexOf('\n', offset);
            if (next < 0)
                return text.Length;
            offset = next + 1;
        }
        return Math.Min(text.Length, offset + character);
    }

    /// <summary>The file a type's decompiled source (<c>{assembly, type, text, extension}</c>) is in (written when it changes).</summary>
    private static string Decompiled(JsonNode decompiled)
    {
        string assembly = decompiled["assembly"]!.GetValue<string>();
        string type = decompiled["type"]!.GetValue<string>();
        string text = decompiled["text"]!.GetValue<string>();
        string extension = decompiled["extension"]?.GetValue<string>() ?? ".txt";
        string folder = global::Larva.Build.LarvaFolders.DataOf("decompiled", assembly);
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, type.Replace('$', '_') + extension);
        if (!File.Exists(file) || File.ReadAllText(file) != text)
            File.WriteAllText(file, text);
        if (decompiled["tokens"] is not null)
            decompiledNames[Path.GetFullPath(file)] = decompiled.DeepClone();
        return file;
    }

    /// <summary>
    /// <c>textDocument/formatting</c>: the document in its language's one style (its pack's <c>format</c>), as one edit of
    /// the whole text; none when it is already so, or its language does not format.
    /// </summary>
    private JsonNode Formatting(string uri)
    {
        var edits = new JsonArray();
        if (!documents.TryGetValue(uri, out var text) || PackOf(uri) is not { } pack
            || Ask(pack, "format", new JsonObject { ["text"] = text })?["text"]?.GetValue<string>() is not { } formatted || formatted == text)
            return edits;
        int lines = text.Count(c => c == '\n');
        int last = text.Length - (text.LastIndexOf('\n') + 1);
        edits.Add(new JsonObject { ["range"] = Range(0, 0, lines, last), ["newText"] = formatted });
        return edits;
    }

    /// <summary>The places a language found for a name, as the editor's locations (each place's whole name).</summary>
    private static IEnumerable<(string Uri, int Line, int Character, int Length)> Places(JsonNode? found) =>
        found?["places"] is JsonArray places
            ? places.Select(p => (p!["uri"]!.GetValue<string>(), p["line"]!.GetValue<int>(), p["character"]!.GetValue<int>(), p["length"]!.GetValue<int>()))
            : [];

    /// <summary>
    /// <c>textDocument/references</c>: every place the name means the symbol, in the documents open with it. Without the
    /// declaration when the editor asks so (the place the symbol's definition is).
    /// </summary>
    private JsonNode References(JsonNode? found, bool declaration, JsonObject parameters)
    {
        var result = new JsonArray();
        JsonNode? definition = declaration ? null : Definition(At(parameters, "lsp.definition"));
        foreach (var (uri, line, character, length) in Places(found))
        {
            if (definition?["uri"]?.GetValue<string>() is { } declaredIn && string.Equals(Path.GetFullPath(PathOf(declaredIn)), Path.GetFullPath(PathOf(uri)), StringComparison.OrdinalIgnoreCase)
                && definition["range"]?["start"]?["line"]?.GetValue<int>() == line && definition["range"]?["start"]?["character"]?.GetValue<int>() == character)
                continue;
            result.Add(new JsonObject { ["uri"] = uri, ["range"] = Range(line, character, line, character + length) });
        }
        return result;
    }

    /// <summary>
    /// <c>textDocument/codeAction</c>: the quick fixes of the diagnostics the editor sends back (their <c>data.fixes</c>,
    /// which the language put there when it analyzed the document): each an edit of this document.
    /// </summary>
    private static JsonArray CodeActions(JsonObject parameters)
    {
        string uri = parameters["textDocument"]!["uri"]!.GetValue<string>();
        var actions = new JsonArray();
        foreach (var diagnostic in parameters["context"]?["diagnostics"] as JsonArray ?? [])
        {
            if (diagnostic?["data"]?["fixes"] is not JsonArray fixes)
                continue;
            foreach (var fix in fixes)
            {
                if (fix?["title"]?.GetValue<string>() is not { } title || fix["range"] is not JsonObject range)
                    continue;
                actions.Add(new JsonObject
                {
                    ["title"] = title,
                    ["kind"] = "quickfix",
                    ["diagnostics"] = new JsonArray(diagnostic.DeepClone()),
                    ["isPreferred"] = fixes.Count == 1,
                    ["edit"] = new JsonObject
                    {
                        ["changes"] = new JsonObject
                        {
                            [uri] = new JsonArray(new JsonObject { ["range"] = range.DeepClone(), ["newText"] = fix["newText"]?.GetValue<string>() ?? "" }),
                        },
                    },
                });
            }
        }
        return actions;
    }

    /// <summary><c>textDocument/documentHighlight</c>: the places of the name under the cursor in this document.</summary>
    private static JsonArray Highlights(JsonNode? found, string uri)
    {
        var result = new JsonArray();
        foreach (var (at, line, character, length) in Places(found))
            if (at == uri)
                result.Add(new JsonObject { ["range"] = Range(line, character, line, character + length), ["kind"] = 1 });
        return result;
    }

    /// <summary><c>textDocument/inlayHint</c>: the language's hints in the range the editor shows.</summary>
    private static JsonArray InlayHints(JsonArray? hints, JsonNode? range)
    {
        var result = new JsonArray();
        int from = range?["start"]?["line"]?.GetValue<int>() ?? 0, to = range?["end"]?["line"]?.GetValue<int>() ?? int.MaxValue;
        foreach (var hint in hints ?? [])
        {
            if (hint is not JsonObject h || h["line"]?.GetValue<int>() is not int line || line < from || line > to)
                continue;
            var entry = new JsonObject
            {
                ["position"] = new JsonObject { ["line"] = line, ["character"] = h["character"]?.GetValue<int>() ?? 0 },
                ["label"] = h["label"]?.DeepClone(),
            };
            foreach (string key in new[] { "kind", "paddingLeft", "paddingRight", "tooltip" })
                if (h[key] is { } value)
                    entry[key] = value.DeepClone();
            result.Add(entry);
        }
        return result;
    }

    /// <summary>Semantic tokens with a result id, kept to answer the next delta from.</summary>
    private JsonObject Remembered(JsonObject parameters, JsonObject tokens)
    {
        string uri = parameters["textDocument"]!["uri"]!.GetValue<string>();
        int[] data = [.. (tokens["data"] as JsonArray ?? []).Select(n => n!.GetValue<int>())];
        string resultId = (++nextTokensId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        sentTokens[uri] = (resultId, data);
        tokens["resultId"] = resultId;
        return tokens;
    }

    /// <summary>
    /// <c>textDocument/semanticTokens/full/delta</c>: what changed since the tokens the editor has, as one edit (what is
    /// the same at both ends is kept); all the tokens when it has others than the last ones sent.
    /// </summary>
    private JsonObject TokensDelta(JsonObject parameters)
    {
        string uri = parameters["textDocument"]!["uri"]!.GetValue<string>();
        var known = sentTokens.GetValueOrDefault(uri);
        var tokens = Remembered(parameters, Tokens(parameters) as JsonObject ?? new JsonObject { ["data"] = new JsonArray() });
        if (known.Data is null || parameters["previousResultId"]?.GetValue<string>() != known.Id)
            return tokens;
        int[] old = known.Data, now = sentTokens[uri].Data;
        int start = 0;
        while (start < old.Length && start < now.Length && old[start] == now[start])
            start++;
        int end = 0;
        while (end < old.Length - start && end < now.Length - start && old[^(end + 1)] == now[^(end + 1)])
            end++;
        var edits = new JsonArray();
        if (start < old.Length - end || start < now.Length - end)
        {
            edits.Add(new JsonObject
            {
                ["start"] = start,
                ["deleteCount"] = old.Length - end - start,
                ["data"] = new JsonArray([.. now[start..(now.Length - end)].Select(n => (JsonNode)n)]),
            });
        }
        return new JsonObject { ["resultId"] = tokens["resultId"]!.GetValue<string>(), ["edits"] = edits };
    }

    /// <summary>
    /// <c>textDocument/prepareRename</c>: the name under the cursor and its range, when it can be renamed (declared in the
    /// program's own source); else an error the editor shows.
    /// </summary>
    private JsonNode? PrepareRename(JsonNode? found, JsonObject parameters)
    {
        if (found is null)
            return null;
        if (found["renamable"]?.GetValue<bool>() != true)
            throw new LspError("this name is declared in a library: it cannot be renamed here");
        string uri = parameters["textDocument"]!["uri"]!.GetValue<string>();
        int line = parameters["position"]!["line"]!.GetValue<int>(), character = parameters["position"]!["character"]!.GetValue<int>();
        foreach (var place in Places(found))
        {
            if (place.Uri == uri && place.Line == line && place.Character <= character && character <= place.Character + place.Length)
                return new JsonObject { ["range"] = Range(place.Line, place.Character, place.Line, place.Character + place.Length), ["placeholder"] = found["name"]?.GetValue<string>() ?? "" };
        }
        return null;
    }

    /// <summary><c>textDocument/rename</c>: every place of the name, in the documents open with it, written as the new name.</summary>
    private JsonNode? Rename(JsonNode? found, string newName)
    {
        if (found is null)
            return null;
        if (found["renamable"]?.GetValue<bool>() != true)
            throw new LspError("this name is declared in a library: it cannot be renamed here");
        if (newName.Length == 0 || !(char.IsLetter(newName[0]) || newName[0] == '_') || !newName.All(c => char.IsLetterOrDigit(c) || c == '_'))
            throw new LspError($"`{newName}` is not a name: letters, digits and `_`, not starting with a digit");
        var changes = new JsonObject();
        foreach (var (uri, line, character, length) in Places(found))
        {
            if (changes[uri] is not JsonArray edits)
                changes[uri] = edits = [];
            edits.Add(new JsonObject { ["range"] = Range(line, character, line, character + length), ["newText"] = newName });
        }
        return new JsonObject { ["changes"] = changes };
    }

    private static JsonObject Location(string uri, int line, int character) =>
        new() { ["uri"] = uri, ["range"] = Range(line, character, line, character) };

    private JsonNode WorkspaceSymbols(string query)
    {
        var result = new JsonArray();
        if (query.Length == 0)
            return result;
        foreach (var pack in analyzed.Values.Distinct().ToList())
        {
            foreach (var hit in Ask(pack, "lsp.workspaceSymbols", new JsonObject { ["query"] = query }) as JsonArray ?? [])
            {
                string uri;
                int line = 0, character = 0;
                if (hit!["file"]?.GetValue<string>() is { } file)
                {
                    uri = UriOf(file);
                    line = hit["line"]!.GetValue<int>();
                    character = hit["character"]!.GetValue<int>();
                }
                else
                    uri = DecompiledUri(Decompiled(hit["decompiled"]!));
                result.Add((JsonNode)new JsonObject
                {
                    ["name"] = hit["name"]!.GetValue<string>(),
                    ["kind"] = hit["kind"]!.GetValue<int>(),
                    ["containerName"] = hit["container"]?.GetValue<string>(),
                    ["location"] = Location(uri, line, character),
                });
            }
        }
        return result;
    }
}

/// <summary>A request refused with a reason for the person (the editor shows its message): <c>RequestFailed</c>.</summary>
internal sealed class LspError(string message) : Exception(message);
