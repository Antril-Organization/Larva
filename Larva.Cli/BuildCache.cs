using System.Security.Cryptography;
using System.Text;

/// <summary>
/// What the last build of a project left, by content (dates do not count): its program as its language's pack compiled it
/// (<c>.lva</c>), and which files came out of it. A build whose sources, libraries and settings are the same finds its
/// files there and does nothing; one that only changes how the program is built (<c>--release</c>, another back end) takes
/// the compiled program; and one where some functions changed, optimizing with LLVM, makes only the objects they are in.
/// One folder per project under <c>cache/builds</c> in the user's data, the last build's only.
/// </summary>
internal sealed class BuildCache : Larva.Llvm.IObjectCache
{
    private readonly string folder;

    private BuildCache(string folder) => this.folder = folder;

    /// <summary>The cache of the project (or, without one, the output) <paramref name="of"/>; its tests are another program.</summary>
    public static BuildCache For(string of, bool tests, bool takesObjects = true)
    {
        string path = Path.GetFullPath(of);
        if (OperatingSystem.IsWindows())
            path = path.ToUpperInvariant();
        return new BuildCache(Larva.Build.LarvaFolders.DataOf("cache", "builds", Hash($"{path}|{tests}")[..20])) { TakesObjects = takesObjects };
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>Whether the environment asks for something only a build that runs whole gives (dumps, timings of each phase).</summary>
    public static bool Off => new[] { "LARVA_DUMP", "LARVA_PARTITION_DUMP", "LARVA_TIMINGS", "LARVA_STATS", "LARVA_DEBUG" }
        .Any(name => Environment.GetEnvironmentVariable(name) is { Length: > 0 });

    /// <summary>This larva itself: its files (its libraries, LLVM's) with their sizes and dates, and the variables that change what it builds.</summary>
    public static string Tools()
    {
        var text = new StringBuilder();
        var files = new DirectoryInfo(AppContext.BaseDirectory).EnumerateFiles().Where(f => f.Extension.ToLowerInvariant() is ".dll" or ".exe" or ".so" or ".dylib").ToList();
        if (Environment.ProcessPath is { } process)
            files.Add(new FileInfo(process));
        foreach (var file in files.OrderBy(f => f.FullName, StringComparer.Ordinal))
            text.Append(file.FullName).Append('|').Append(file.Length).Append('|').Append(file.LastWriteTimeUtc.Ticks).Append('\n');
        var variables = Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(k => k.StartsWith("LARVA_", StringComparison.OrdinalIgnoreCase) && k is not ("LARVA_DATA" or "LARVA_CONFIG" or "LARVA_EXE")).Order(StringComparer.Ordinal);
        foreach (string variable in variables)
            text.Append(variable).Append('=').Append(Environment.GetEnvironmentVariable(variable)).Append('\n');
        return text.ToString();
    }

    /// <summary>A key made piece by piece: each with its length, so that two lists of pieces never read alike.</summary>
    public sealed class Key : IDisposable
    {
        private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public Key Add(ReadOnlySpan<byte> bytes)
        {
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
            return this;
        }

        public Key Add(string? text) => Add(Encoding.UTF8.GetBytes(text ?? "\0null"));

        public string Done() => Convert.ToHexString(hash.GetHashAndReset());

        public void Dispose() => hash.Dispose();
    }

    // ── The compiled program ───────────────────────────

    private string ProgramFile => Path.Combine(folder, "program.lva");

    /// <summary>The program compiled from what <paramref name="key"/> stands for, and what the pack said of it; null when it was not the last.</summary>
    public (byte[] Assembly, string Said)? Program(string key) => Read(ProgramFile, reader =>
    {
        if (reader.ReadString() != key)
            return ((byte[], string)?)null;
        string said = reader.ReadString();
        return (Bytes(reader), said);
    });

    public void KeepProgram(string key, byte[] assembly, string said) => Write(ProgramFile, writer =>
    {
        writer.Write(key);
        writer.Write(said);
        writer.Write(assembly.Length);
        writer.Write(assembly);
        writer.Write(SHA256.HashData(assembly));
    });

    /// <summary>The bytes as they were written: a damaged file is as if there were none.</summary>
    private static byte[] Bytes(BinaryReader reader)
    {
        int length = reader.ReadInt32();
        if (length < 0 || length > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException();
        byte[] bytes = reader.ReadBytes(length);
        return bytes.Length == length && reader.ReadBytes(32).AsSpan().SequenceEqual(SHA256.HashData(bytes)) ? bytes : throw new InvalidDataException();
    }

    // ── The files a build left ─────────────────────────

    private string OutputFile => Path.Combine(folder, "output");

    /// <summary>What the build <paramref name="key"/> stands for printed (its result, its warnings), when its files are still as it left them.</summary>
    public (string Message, string Said)? Output(string key) => Read(OutputFile, reader =>
    {
        if (reader.ReadString() != key)
            return ((string, string)?)null;
        string message = reader.ReadString(), said = reader.ReadString();
        for (int left = reader.ReadInt32(); left > 0; left--)
        {
            var file = new FileInfo(reader.ReadString());
            long length = reader.ReadInt64(), ticks = reader.ReadInt64();
            if (!file.Exists || file.Length != length || file.LastWriteTimeUtc.Ticks != ticks)
                return null;
        }
        return (message, said);
    });

    /// <summary>The files the last build left.</summary>
    public List<string> Files() => Read(OutputFile, reader =>
    {
        _ = (reader.ReadString(), reader.ReadString(), reader.ReadString());
        var files = new List<string>();
        for (int left = reader.ReadInt32(); left > 0; left--)
        {
            files.Add(reader.ReadString());
            _ = (reader.ReadInt64(), reader.ReadInt64());
        }
        return files;
    }) ?? [];

    public void KeepOutput(string key, string message, string said, IReadOnlyCollection<string> files) => Write(OutputFile, writer =>
    {
        writer.Write(key);
        writer.Write(message);
        writer.Write(said);
        writer.Write(files.Count);
        foreach (string path in files)
        {
            var file = new FileInfo(path);
            writer.Write(file.FullName);
            writer.Write(file.Length);
            writer.Write(file.LastWriteTimeUtc.Ticks);
        }
    });

    /// <summary>
    /// The files a build that started at <paramref name="since"/> left at <paramref name="output"/>: those called like it
    /// (NAME.exe, NAME.lib, NAME.map, NAME.wasm…) written since, and the shared runtime of a program that loads plugins.
    /// </summary>
    public static List<string> Written(string output, DateTime since, string? runtime)
    {
        string path = Path.GetFullPath(output), stem = Path.GetFileNameWithoutExtension(path);
        var files = new DirectoryInfo(Path.GetDirectoryName(path)!).EnumerateFiles().Where(f =>
            f.FullName == path || f.Name == runtime
            || Path.GetFileNameWithoutExtension(f.Name) == stem && f.LastWriteTimeUtc >= since && f.Extension != RunCommand.StampExtension).Select(f => f.FullName).ToList();
        // macOS keeps the debug information in a folder.
        if (Directory.Exists(path + ".dSYM"))
            files.AddRange(Directory.EnumerateFiles(path + ".dSYM", "*", SearchOption.AllDirectories));
        return files;
    }

    // ── The objects of its code ────────────────────────

    /// <summary>How many objects are kept for each one the last build used (its debug and release builds, a change undone).</summary>
    private const int ObjectsKept = 3;

    /// <summary>How many are kept at least: a small program has few, and a change may make them all again.</summary>
    private const int FewestObjects = 48;

    private string ObjectsFolder => Path.Combine(folder, "objects");
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> used = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lazy<string> tools = new(Tools);

    /// <summary>Whether objects already there are taken (<c>--rebuild</c> makes them all again).</summary>
    public bool TakesObjects { get; init; } = true;

    // Another larva may compile the same to something else.
    private string ObjectFile(string key) => Path.Combine(ObjectsFolder, Hash($"{key}|{tools.Value}")[..40]);

    private int made;

    /// <summary>What the last build did with its objects (<c>3 of 16 objects made</c>); null when it asked for none.</summary>
    public string? ObjectsSaid => used.IsEmpty ? null : $"{made} of {used.Count} objects made";

    public bool Take(string key, string file)
    {
        string kept = ObjectFile(key);
        if (!TakesObjects || Read(kept, reader => Bytes(reader)) is not { } bytes)
            return false;
        File.WriteAllBytes(file, bytes);
        used[kept] = true;
        try { File.SetLastWriteTimeUtc(kept, DateTime.UtcNow); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return true;
    }

    public void Keep(string key, string file)
    {
        string kept = ObjectFile(key);
        byte[] bytes = File.ReadAllBytes(file);
        Interlocked.Increment(ref made);
        Write(kept, writer =>
        {
            writer.Write(bytes.Length);
            writer.Write(bytes);
            writer.Write(SHA256.HashData(bytes));
        });
        used[kept] = true;
    }

    /// <summary>After a build: the objects used last stay, up to some times as many as it used.</summary>
    public void ForgetObjects()
    {
        if (used.IsEmpty)
            return;
        try
        {
            foreach (var old in new DirectoryInfo(ObjectsFolder).EnumerateFiles().OrderByDescending(f => f.LastWriteTimeUtc).Skip(Math.Max(used.Count * ObjectsKept, FewestObjects)))
            {
                if (!used.ContainsKey(old.FullName))
                    old.Delete();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // ── Reading and writing ────────────────────────────

    private static T? Read<T>(string file, Func<BinaryReader, T?> read)
    {
        try
        {
            if (!File.Exists(file))
                return default;
            using var reader = new BinaryReader(File.OpenRead(file));
            return read(reader);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or FormatException)
        {
            return default;
        }
    }

    /// <summary>Writes a file whole or not at all (another larva may read it meanwhile). Without it the next build does the work again.</summary>
    private static void Write(string file, Action<BinaryWriter> write)
    {
        using var content = new MemoryStream();
        using (var writer = new BinaryWriter(content, Encoding.UTF8, leaveOpen: true))
            write(writer);
        try
        {
            Whole(file, content.ToArray());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Puts <paramref name="bytes"/> in <paramref name="file"/> at once: who reads it finds what was there before or all of them.</summary>
    public static void Whole(string file, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string made = $"{file}.{Guid.NewGuid():N}";
        try
        {
            File.WriteAllBytes(made, bytes);
            File.Move(made, file, overwrite: true);
        }
        catch
        {
            try { File.Delete(made); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>The error output while a build runs: shown as always, and kept.</summary>
    public sealed class Listener : TextWriter
    {
        private readonly TextWriter shown = Console.Error;
        private readonly StringBuilder kept = new();

        public Listener() => Console.SetError(this);

        public string Said
        {
            get
            {
                lock (kept)
                    return kept.ToString();
            }
        }

        public override Encoding Encoding => shown.Encoding;

        public override void Write(char value)
        {
            lock (kept)
            {
                kept.Append(value);
                shown.Write(value);
            }
        }

        public override void Write(string? value)
        {
            lock (kept)
            {
                kept.Append(value);
                shown.Write(value);
            }
        }

        public override void WriteLine(string? value) => Write(value + Environment.NewLine);

        public override void WriteLine() => Write(Environment.NewLine);

        public override void Flush() => shown.Flush();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Console.SetError(shown);
            base.Dispose(disposing);
        }
    }
}
