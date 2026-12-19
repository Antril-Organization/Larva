using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Larva.Cli.Debugging;

/// <summary>A type of the program, as its PDB numbers it; 0: none.</summary>
internal readonly record struct TypeId(uint Number);

internal enum TypeKind { Unknown, Boolean, Signed, Unsigned, Float, Pointer, Struct, Array }

internal sealed record TypeInfo(TypeKind Kind, string Name, long Size, TypeId Target, IReadOnlyList<(string Name, int Offset, TypeId Type)> Members);

/// <summary>A place of the source: a line (from 1) of a file.</summary>
internal readonly record struct SourceLine(string File, int Line);

/// <summary>
/// What the program's PDB says (see <c>X64Options.Debug</c>), read with the system's <c>dbghelp</c>: which line each piece of
/// code comes from, where the locals are, the types, and how to walk the stack. <c>dbghelp</c> takes one caller at a time:
/// only the debugger's thread uses this.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed unsafe class Symbols : IDisposable
{
    private readonly nint process;
    private ulong module;
    private readonly List<(ulong Address, SourceLine Line)> lines = []; // in order; line 0: code of no line
    private readonly Dictionary<uint, TypeInfo> types = [];
    private readonly delegate* unmanaged<nint, ulong, nint> functionTable;
    private readonly delegate* unmanaged<nint, ulong, ulong> moduleBase;

    public Symbols(nint process, string folder)
    {
        this.process = process;
        SymSetOptions(0x10 | 0x4 | 0x200); // lines; the modules of the system read when asked for; no message boxes
        if (!SymInitializeW(process, folder, false))
            throw new InvalidOperationException($"the symbols cannot be read (error {Marshal.GetLastPInvokeError()})");
        nint library = NativeLibrary.Load("dbghelp", typeof(Symbols).Assembly, DllImportSearchPath.System32);
        functionTable = (delegate* unmanaged<nint, ulong, nint>)NativeLibrary.GetExport(library, "SymFunctionTableAccess64");
        moduleBase = (delegate* unmanaged<nint, ulong, ulong>)NativeLibrary.GetExport(library, "SymGetModuleBase64");
    }

    /// <summary>Whether the program says where its code comes from.</summary>
    public bool HasLines => lines.Count > 0;

    public void LoadProgram(nint file, string path, ulong at)
    {
        module = SymLoadModuleExW(process, file, path, null, at, 0, 0, 0);
        if (module == 0)
            return;
        var handle = GCHandle.Alloc(lines);
        try
        {
            SymEnumLinesW(process, module, null, null, &OnLine, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }
        lines.Sort((a, b) => a.Address.CompareTo(b.Address));
    }

    [UnmanagedCallersOnly]
    private static int OnLine(byte* info, nint context)
    {
        // SRCCODEINFOW: size, key, module, object [261], source [261], line, address.
        const int Line = 24 + 2 * 2 * 261;
        var found = (List<(ulong, SourceLine)>)GCHandle.FromIntPtr(context).Target!;
        int line = *(int*)(info + Line);
        bool written = line is > 0 and < 0xF00000; // 0xFEEFEE: code of no line
        found.Add((*(ulong*)(info + Line + 4), written ? new SourceLine(new string((char*)(info + 24 + 2 * 261)), line) : default));
        return 1;
    }

    /// <summary>A library the process loaded: the stack is walked through it.</summary>
    public void LoadLibrary(nint file, ulong at)
    {
        // By its path: it is read when something asks, and the handle is closed by then.
        char* path = stackalloc char[1024];
        if (GetFinalPathNameByHandleW(file, path, 1024, 0) is > 0 and < 1024)
            SymLoadModuleExW(process, 0, new string(path).Replace(@"\\?\", ""), null, at, ImageSize(at), 0, 0);
    }

    /// <summary>The memory a loaded library takes, from its headers: until it is read, only that says which addresses are its own.</summary>
    private uint ImageSize(ulong at)
    {
        uint headers, size;
        return ReadProcessMemory(process, at + 0x3C, &headers, 4, null) && ReadProcessMemory(process, at + headers + 0x50, &size, 4, null) ? size : 0;
    }

    public void UnloadLibrary(ulong at) => SymUnloadModule64(process, at);

    // ── Code ───────────────────────────────────────────

    private int IndexOf(ulong address)
    {
        int low = 0, high = lines.Count - 1, found = -1;
        while (low <= high)
        {
            int middle = (low + high) / 2;
            if (lines[middle].Address <= address)
            {
                found = middle;
                low = middle + 1;
            }
            else
                high = middle - 1;
        }
        return found;
    }

    /// <summary>The line the code at <paramref name="address"/> comes from, or null.</summary>
    public SourceLine? LineAt(ulong address) =>
        IndexOf(address) is >= 0 and var index && lines[index].Line.Line > 0 && FunctionAt(address) is { Size: > 0 } function && lines[index].Address >= function.Start
            ? lines[index].Line : null;

    private readonly Dictionary<ulong, (string Name, ulong Start, uint Size)> functions = [];

    /// <summary>The function the code at <paramref name="address"/> is of (its size is 0 when only a name near it is known: the runtime's, the system's).</summary>
    public (string Name, ulong Start, uint Size)? FunctionAt(ulong address)
    {
        if (functions.TryGetValue(address, out var known))
            return known;
        byte* info = stackalloc byte[SymbolSize + 2 * 1024];
        new Span<byte>(info, SymbolSize).Clear();
        *(uint*)info = SymbolSize;
        *(uint*)(info + 80) = 1000;
        ulong displacement;
        if (!SymFromAddrW(process, address, &displacement, info))
            return null;
        const uint Function = 5; // SymTagFunction; others are names a library gives to its addresses
        var found = (new string((char*)(info + 84)), *(ulong*)(info + 56), *(uint*)(info + 72) == Function ? *(uint*)(info + 28) : 0);
        if (functions.Count > 100000)
            functions.Clear();
        return functions[address] = found;
    }

    /// <summary>Where each line of the function at <paramref name="address"/> begins.</summary>
    public IEnumerable<(ulong Address, SourceLine Line)> LinesOf(ulong address)
    {
        if (FunctionAt(address) is not { Size: > 0 } function)
            yield break;
        for (int i = Math.Max(0, IndexOf(function.Start)); i < lines.Count && lines[i].Address < function.Start + function.Size; i++)
        {
            if (lines[i].Address >= function.Start && lines[i].Line.Line > 0)
                yield return lines[i];
        }
    }

    /// <summary>Where the first line of each function with lines of <paramref name="mine"/> begins.</summary>
    public List<ulong> Entries(Func<string, bool> mine)
    {
        var entries = new List<ulong>();
        ulong end = 0;
        foreach (var (address, line) in lines)
        {
            if (address < end || line.Line == 0 || !mine(line.File) || FunctionAt(address) is not { Size: > 0 } function)
                continue;
            entries.Add(Entered(address));
            end = function.Start + function.Size;
        }
        return entries;
    }

    /// <summary>Where the first line of the function at <paramref name="address"/> begins, its parameters already in place.</summary>
    public ulong Entry(ulong address) => Entered(LinesOf(address).Select(l => l.Address).DefaultIfEmpty(address).First());

    /// <summary>
    /// Where to stop for a line: in each function (each instance of a generic one) with code of it, where it begins. A line
    /// without code stands for the next one with some.
    /// </summary>
    public (int Line, List<ulong> Addresses) Places(string file, int line)
    {
        var mine = lines.Where(l => l.Line.Line >= line && Same(l.Line.File, file)).ToList();
        if (mine.Count == 0)
            return (line, []);
        int chosen = mine.Min(l => l.Line.Line);
        return (chosen, [.. mine.Where(l => l.Line.Line == chosen).GroupBy(l => FunctionAt(l.Address)?.Start ?? l.Address).Select(g => Entered(g.Min(l => l.Address)))]);
    }

    /// <summary>At the very start of a function its parameters are not in their places yet: the next line's beginning (the same one's, usually) is after that.</summary>
    private ulong Entered(ulong address) =>
        FunctionAt(address) is { Size: > 0 } function && function.Start == address ? LinesOf(address).Select(l => l.Address).Where(a => a > address).DefaultIfEmpty(address).First() : address;

    private readonly Dictionary<string, string> full = [];

    private bool Same(string written, string file)
    {
        if (!full.TryGetValue(written, out string? path))
            full[written] = path = Path.GetFullPath(written);
        return path.Equals(Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase);
    }

    // ── Locals and types ───────────────────────────────

    /// <summary>The named locals of the function at <paramref name="address"/>: where each is, from rbp or (<c>FromStack</c>) from rsp.</summary>
    public List<(string Name, long Offset, bool FromStack, TypeId Type)> LocalsAt(ulong address)
    {
        var found = new List<(string, long, bool, TypeId)>();
        SymSetScopeFromAddr(process, address);
        var handle = GCHandle.Alloc(found);
        try
        {
            SymEnumSymbolsW(process, 0, "*", &OnLocal, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }
        return found;
    }

    [UnmanagedCallersOnly]
    private static int OnLocal(byte* info, uint size, nint context)
    {
        const uint RegisterRelative = 0x10, FrameRelative = 0x20, Rsp = 335;
        uint flags = *(uint*)(info + 40);
        if ((flags & (RegisterRelative | FrameRelative)) != 0)
        {
            var found = (List<(string, long, bool, TypeId)>)GCHandle.FromIntPtr(context).Target!;
            found.Add((new string((char*)(info + 84)), (int)*(long*)(info + 56), *(uint*)(info + 64) == Rsp, new TypeId(*(uint*)(info + 4))));
        }
        return 1;
    }

    private const int SymbolSize = 88;

    private uint Ask(uint type, int what)
    {
        uint answer = 0;
        return SymGetTypeInfo(process, module, type, what, &answer) ? answer : 0;
    }

    private string NameOf(uint type)
    {
        char* text = null;
        if (!SymGetTypeInfo(process, module, type, 1, &text) || text == null)
            return "";
        string name = new(text);
        LocalFree((nint)text);
        return name;
    }

    public TypeInfo Describe(TypeId id)
    {
        if (types.TryGetValue(id.Number, out var known))
            return known;
        const int Tag = 0, Length = 2, Target = 3, BaseType = 5, Children = 7, Offset = 10, ChildCount = 13;
        ulong size = 0;
        SymGetTypeInfo(process, module, id.Number, Length, &size);
        TypeInfo made;
        switch (Ask(id.Number, Tag))
        {
            case 16: // a simple one
                var kind = Ask(id.Number, BaseType) switch
                {
                    2 or 6 or 13 => TypeKind.Signed,
                    7 or 14 => TypeKind.Unsigned,
                    8 => TypeKind.Float,
                    10 => TypeKind.Boolean,
                    _ => TypeKind.Unknown,
                };
                string name = kind switch { TypeKind.Boolean => "bool", TypeKind.Signed => $"i{size * 8}", TypeKind.Unsigned => $"u{size * 8}", TypeKind.Float => $"f{size * 8}", _ => "?" };
                made = new TypeInfo(kind, name, (long)size, default, []);
                break;
            case 14:
                made = new TypeInfo(TypeKind.Pointer, "", 8, new TypeId(Ask(id.Number, Target)), []);
                break;
            case 15:
                made = new TypeInfo(TypeKind.Array, "", (long)size, new TypeId(Ask(id.Number, Target)), []);
                break;
            case 11:
                made = new TypeInfo(TypeKind.Struct, NameOf(id.Number), (long)size, default, Members(Ask(id.Number, ChildCount)));
                break;
            default:
                made = new TypeInfo(TypeKind.Unknown, "?", (long)size, default, []);
                break;
        }
        return types[id.Number] = made;

        List<(string, int, TypeId)> Members(uint count)
        {
            var members = new List<(string, int, TypeId)>();
            if (count is 0 or > 100000)
                return members;
            var children = new uint[count + 2];
            children[0] = count;
            fixed (uint* at = children)
            {
                if (!SymGetTypeInfo(process, module, id.Number, Children, at))
                    return members;
            }
            foreach (uint child in children.AsSpan(2).ToArray())
                members.Add((NameOf(child), (int)Ask(child, Offset), new TypeId(Ask(child, Target))));
            return members;
        }
    }

    // ── The stack ──────────────────────────────────────

    /// <summary>The frames of a thread stopped with <paramref name="context"/> (a copy, which is used up): for each, its code, rbp and rsp.</summary>
    public List<(ulong Code, ulong Base, ulong Stack)> Walk(nint thread, byte* context, int most)
    {
        var frames = new List<(ulong, ulong, ulong)>();
        byte* frame = stackalloc byte[512];
        new Span<byte>(frame, 512).Clear();
        const int Code = 0, Base = 32, Stack = 48, Mode = 12, Flat = 3;
        *(ulong*)(frame + Code) = *(ulong*)(context + ThreadContext.Rip);
        *(ulong*)(frame + Base) = *(ulong*)(context + ThreadContext.Rbp);
        *(ulong*)(frame + Stack) = *(ulong*)(context + ThreadContext.Rsp);
        *(int*)(frame + Code + Mode) = *(int*)(frame + Base + Mode) = *(int*)(frame + Stack + Mode) = Flat;
        while (frames.Count < most && StackWalk64(0x8664, process, thread, frame, context, 0, functionTable, moduleBase, 0) && *(ulong*)frame != 0)
            frames.Add((*(ulong*)frame, *(ulong*)(context + ThreadContext.Rbp), *(ulong*)(context + ThreadContext.Rsp)));
        return frames;
    }

    public void Dispose() => SymCleanup(process);

    private const string Library = "dbghelp";

    [DllImport(Library)] private static extern uint SymSetOptions(uint options);
    [DllImport(Library, CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SymInitializeW(nint process, string searchPath, bool invade);
    [DllImport(Library, CharSet = CharSet.Unicode)] private static extern ulong SymLoadModuleExW(nint process, nint file, string? image, string? name, ulong at, uint size, nint data, uint flags);
    [DllImport(Library)] private static extern bool SymUnloadModule64(nint process, ulong at);
    [DllImport(Library, CharSet = CharSet.Unicode)] private static extern bool SymEnumLinesW(nint process, ulong module, string? obj, string? file, delegate* unmanaged<byte*, nint, int> each, nint context);
    [DllImport(Library)] private static extern bool SymFromAddrW(nint process, ulong address, ulong* displacement, byte* symbol);
    [DllImport(Library)] private static extern bool SymSetScopeFromAddr(nint process, ulong address);
    [DllImport(Library, CharSet = CharSet.Unicode)] private static extern bool SymEnumSymbolsW(nint process, ulong module, string mask, delegate* unmanaged<byte*, uint, nint, int> each, nint context);
    [DllImport(Library)] private static extern bool SymGetTypeInfo(nint process, ulong module, uint type, int what, void* answer);
    [DllImport(Library)] private static extern bool StackWalk64(uint machine, nint process, nint thread, byte* frame, byte* context, nint read, delegate* unmanaged<nint, ulong, nint> table, delegate* unmanaged<nint, ulong, ulong> module, nint translate);
    [DllImport(Library)] private static extern bool SymCleanup(nint process);
    [DllImport("kernel32")] private static extern nint LocalFree(nint memory);
    [DllImport("kernel32")] private static extern bool ReadProcessMemory(nint process, ulong address, void* into, nuint count, nuint* read);
    [DllImport("kernel32")] private static extern uint GetFinalPathNameByHandleW(nint file, char* path, uint size, uint flags);
}

/// <summary>Where the registers the debugger uses are in an x64 <c>CONTEXT</c>.</summary>
internal static class ThreadContext
{
    public const int Size = 1232, Flags = 0x30, EFlags = 0x44, Rsp = 0x98, Rbp = 0xA0, Rip = 0xF8;
}
