using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using Larva.IR;

namespace Larva.Cli.Debugging;

/// <summary>A value as an editor shows it. <c>Reference</c>: the number to ask for what it holds (0: nothing); <c>Items</c>: how many elements it has.</summary>
internal sealed record Shown(string Name, string Text, string Type, int Reference, int Items);

/// <summary>
/// The program's values, read from its memory while it is stopped: numbers, text, objects with their fields, arrays and
/// lists with their elements. Used on the debugger's thread.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed partial class Values(WindowsDebugger debugger)
{
    /// <summary>Something in memory, of a type.</summary>
    private readonly record struct Place(string Name, ulong Address, TypeId Type);

    /// <summary>What a number given to the editor stands for: the places of a frame's locals, or what a place holds.</summary>
    private readonly List<(List<Place>? Locals, Place Holder)> references = [];

    private const int LongestText = 2000;

    public void Clear() => references.Clear();

    private Symbols Symbols => debugger.Symbols;

    public int Locals(StackFrame frame)
    {
        references.Add((LocalsOf(frame), default));
        return references.Count;
    }

    private int Holding(Place place)
    {
        references.Add((null, place));
        return references.Count;
    }

    /// <summary>A frame's locals, also those kept in an object: by an async function (its frame), or because a lambda captures them.</summary>
    private List<Place> LocalsOf(StackFrame frame)
    {
        var found = new List<Place>();
        var captured = new List<Place>();
        var seen = new HashSet<ulong>();
        var locals = debugger.Locals(frame).Select(l => new Place(l.Name, l.Address, l.Type)).ToList();
        foreach (var local in locals)
        {
            // Where a lambda begins, what it captures is still only in the argument it came in.
            if (local.Name == LocalDecl.Environment && Target(local) is null && locals.Where(l => l.Name == LocalDecl.Argument).Select(l => (Place?)l).FirstOrDefault() is { } argument)
                Add(local with { Address = argument.Address });
            else if (local.Name != LocalDecl.Argument)
                Add(local);
        }
        // A parameter that is captured is copied there: that copy is the one used.
        found.RemoveAll(f => captured.Any(c => c.Name == f.Name));
        return [.. found, .. captured];

        void Add(Place local)
        {
            if (!local.Name.StartsWith('$'))
                found.Add(local);
            else if (Target(local) is { } kept && seen.Add(kept.Address))
            {
                foreach (var member in Members(kept))
                {
                    if (local.Name != LocalDecl.Frame)
                    {
                        if (member.Name == "$parent")
                            Add(member);
                        else if (!member.Name.StartsWith('$'))
                            captured.Add(member);
                    }
                    else if (Kept().Match(member.Name) is { Success: true } named)
                        Add(member with { Name = named.Groups[1].Value });
                }
            }
        }
    }

    /// <summary>A local moved to an async function's frame: its name and its number (see <c>Coroutines</c>).</summary>
    [GeneratedRegex(@"^\$(.+)\.\d+$")]
    private static partial Regex Kept();

    /// <summary>What the number given for something holds: <paramref name="count"/> elements from <paramref name="start"/> (0: all).</summary>
    public List<Shown> Within(int reference, int start, int count)
    {
        if (reference < 1 || reference > references.Count)
            throw new InvalidOperationException("the program went on");
        var (locals, holder) = references[reference - 1];
        if (locals is not null)
            return [.. locals.Select(Show)];
        if (Elements(holder) is not { } elements)
            return [.. Fields(holder).Select(Show)];
        int end = count > 0 ? Math.Min(elements.Count, start + count) : Math.Min(elements.Count, start + 1000);
        return [.. Enumerable.Range(start, Math.Max(0, end - start)).Select(i => Show(elements.At(i)))];
    }

    // ── What is where ──────────────────────────────────

    private TypeInfo Info(TypeId type) => Symbols.Describe(type);

    /// <summary>What a pointer points to, or null (it points to nothing, or to something unknown).</summary>
    private Place? Target(Place pointer) =>
        Info(pointer.Type) is { Kind: TypeKind.Pointer, Target.Number: not 0 } type && Number(pointer.Address, 8) is > 0 and var address && Info(type.Target).Kind != TypeKind.Unknown
            ? new Place(pointer.Name, address, type.Target) : null;

    private ulong? Number(ulong address, int size)
    {
        if (debugger.Read(address, size) is not { } bytes)
            return null;
        Span<byte> whole = stackalloc byte[8];
        whole.Clear();
        bytes.CopyTo(whole);
        return BinaryPrimitives.ReadUInt64LittleEndian(whole);
    }

    private IEnumerable<Place> Members(Place holder) => Info(holder.Type).Members.Select(m => new Place(m.Name, holder.Address + (ulong)m.Offset, m.Type));

    /// <summary>The fields a person wrote: the value of a property is kept in one of its name (<c>$Name</c>); the others with <c>$</c> are the compiler's.</summary>
    private IEnumerable<Place> Fields(Place holder) =>
        Members(holder).Where(m => !Hidden().IsMatch(m.Name)).Select(m => m with { Name = m.Name.TrimStart('$') });

    [GeneratedRegex(@"^\$(class|vt|interfaces|parent|this|type|state|task|awaited|paused|instance|caught|unit|fixed\d+|p\d+|.*\W.*)?$")]
    private static partial Regex Hidden();

    private Place? Member(Place holder, string name) => Members(holder).Where(m => m.Name == name).Select(m => (Place?)m).FirstOrDefault();

    private readonly record struct ElementsOf(int Count, ulong First, long Stride, TypeId Type)
    {
        public Place At(int index) => new($"[{index}]", First + (ulong)(index * Stride), Type);
    }

    /// <summary>The size an element takes: an array in place tells its own; a pointer's is 8.</summary>
    private ElementsOf? Elements(Place holder)
    {
        var type = Info(holder.Type);
        if (type.Kind == TypeKind.Array && Info(type.Target) is { Size: > 0 } of)
            return new ElementsOf((int)(type.Size / of.Size), holder.Address, of.Size, type.Target);
        if (type.Kind != TypeKind.Struct)
            return null;
        if (type.Name.EndsWith("[]", StringComparison.Ordinal) && Length(holder) is { } length && Member(holder, "Items") is { } first && Info(first.Type) is { Size: > 0 } one)
            return new ElementsOf(length, first.Address, one.Size, first.Type);
        // A list: the first `count` of its array.
        if (Plain(type.Name).StartsWith("System.Collections.List<", StringComparison.Ordinal) && Member(holder, "items") is { } items && Member(holder, "count") is { } count
            && Number(count.Address, 4) is { } used)
        {
            if (Target(items) is { } array && Elements(array) is { } all)
                return all with { Count = (int)Math.Min(used, (ulong)all.Count) };
            return used == 0 ? new ElementsOf(0, 0, 1, default) : null;
        }
        return null;
    }

    private int? Length(Place holder) => Member(holder, "Length") is { } length && Number(length.Address, 8) is <= int.MaxValue and var value ? (int)value : null;

    // ── As text ────────────────────────────────────────

    /// <summary>
    /// A name without what only the compiler needs: the library each part comes from (<c>App::</c>), <c>gc</c> marks, the
    /// string's unit, the object an async function runs as.
    /// </summary>
    public static string Plain(string name) =>
        Async().Replace(Marks().Replace(Origin().Replace(name, ""), ""), "").Replace("System.String<u8>", "str", StringComparison.Ordinal).Replace("$Module.", "", StringComparison.Ordinal);

    [GeneratedRegex(@"[^\s<>,\[\]()]+::")]
    private static partial Regex Origin();

    [GeneratedRegex(@"\$async\d+(?=.*\.\$Step$)|\.\$Step$")]
    private static partial Regex Async();

    [GeneratedRegex(@"\b(gc|box) ")]
    private static partial Regex Marks();

    private Shown Show(Place place)
    {
        var type = Info(place.Type);
        if (type.Kind == TypeKind.Pointer)
        {
            string name = type.Target.Number == 0 ? "function" : NameOf(type.Target);
            if (Number(place.Address, 8) is not { } address)
                return new Shown(place.Name, "?", name, 0, 0);
            if (address == 0)
                return new Shown(place.Name, "null", name, 0, 0);
            return Target(place) is { } target ? Show(target) with { Name = place.Name } : new Shown(place.Name, $"0x{address:x}", name, 0, 0);
        }
        string typeName = NameOf(place.Type);
        if (type.Kind is TypeKind.Struct or TypeKind.Array)
        {
            if (typeName == "str")
                return new Shown(place.Name, Text(place) ?? "?", typeName, 0, 0);
            if (Elements(place) is { } elements)
                return new Shown(place.Name, typeName.EndsWith("[]", StringComparison.Ordinal) ? $"{typeName[..^1]}{elements.Count}]" : $"{typeName} ({elements.Count})", typeName,
                    elements.Count > 0 ? Holding(place) : 0, elements.Count);
            bool holds = Fields(place).Any();
            return new Shown(place.Name, debugger.Read(place.Address, 1) is null ? "?" : typeName, typeName, holds ? Holding(place) : 0, 0);
        }
        return new Shown(place.Name, debugger.Read(place.Address, (int)type.Size) is { } bytes ? Simple(type, bytes) : "?", typeName, 0, 0);
    }

    private string NameOf(TypeId type) => Info(type) is var info && info.Kind is TypeKind.Array ? $"{NameOf(info.Target)}[]" : info.Kind is TypeKind.Pointer ? NameOf(info.Target) : Plain(info.Name);

    private static string Simple(TypeInfo type, byte[] bytes)
    {
        var plain = CultureInfo.InvariantCulture;
        return (type.Kind, bytes.Length) switch
        {
            (TypeKind.Boolean, _) => bytes[0] != 0 ? "true" : "false",
            (TypeKind.Float, 2) => BitConverter.ToHalf(bytes).ToString(plain),
            (TypeKind.Float, 4) => BitConverter.ToSingle(bytes).ToString(plain),
            (TypeKind.Float, 8) => BitConverter.ToDouble(bytes).ToString(plain),
            (TypeKind.Signed, 1) => ((sbyte)bytes[0]).ToString(plain),
            (TypeKind.Signed, 2) => BitConverter.ToInt16(bytes).ToString(plain),
            (TypeKind.Signed, 4) => BitConverter.ToInt32(bytes).ToString(plain),
            (TypeKind.Signed, 8) => BitConverter.ToInt64(bytes).ToString(plain),
            (TypeKind.Signed, 16) => BitConverter.ToInt128(bytes).ToString(plain),
            (TypeKind.Unsigned, 1) => bytes[0].ToString(plain),
            (TypeKind.Unsigned, 2) => BitConverter.ToUInt16(bytes).ToString(plain),
            (TypeKind.Unsigned, 4) => BitConverter.ToUInt32(bytes).ToString(plain),
            (TypeKind.Unsigned, 8) => BitConverter.ToUInt64(bytes).ToString(plain),
            (TypeKind.Unsigned, 16) => BitConverter.ToUInt128(bytes).ToString(plain),
            _ => Convert.ToHexString(bytes),
        };
    }

    private string? Text(Place text)
    {
        if (Length(text) is not { } length || Member(text, "Items") is not { } first || debugger.Read(first.Address, Math.Min(length, LongestText)) is not { } bytes)
            return null;
        var shown = new StringBuilder("\"");
        foreach (char c in Encoding.UTF8.GetString(bytes))
        {
            shown.Append(c switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                < ' ' => $"\\u{(int)c:x4}",
                _ => c.ToString(),
            });
        }
        return shown.Append(length > LongestText ? "\"…" : "\"").ToString();
    }

    // ── Expressions ────────────────────────────────────

    [GeneratedRegex(@"\G\s*(?:\.?\s*([\p{L}_][\p{L}\p{N}_]*)|\[\s*(\d+)\s*\])\s*")]
    private static partial Regex Part();

    /// <summary>What <c>name.field[3].field</c> is: a local of the frame (or a field of its <c>this</c>), then fields and elements.</summary>
    public Shown Evaluate(StackFrame frame, string expression)
    {
        string text = expression.Trim();
        var parts = Part().Matches(text);
        if (parts.Count == 0 || parts.Sum(p => p.Length) != text.Length || !parts[0].Groups[1].Success || text.StartsWith('.'))
            throw new InvalidOperationException("only names, fields and elements can be looked at: name.field[0]");
        Place? at = null;
        foreach (Match part in parts)
        {
            string name = part.Groups[1].Value;
            if (at is null)
            {
                var locals = LocalsOf(frame);
                at = locals.Where(l => l.Name == name).Select(l => (Place?)l).LastOrDefault()
                    ?? (locals.Where(l => l.Name == "this").Select(l => (Place?)l).FirstOrDefault() is { } self ? Named(Whole(self), name) : null)
                    ?? throw new InvalidOperationException($"there is no `{name}` here");
                continue;
            }
            var holder = Whole(at.Value);
            if (part.Groups[2].Success)
            {
                if (Elements(holder) is not { } elements)
                    throw new InvalidOperationException("it has no elements");
                if (!int.TryParse(part.Groups[2].ValueSpan, out int index) || index >= elements.Count)
                    throw new InvalidOperationException($"it has {elements.Count} elements");
                at = elements.At(index);
            }
            else
                at = Named(holder, name) ?? throw new InvalidOperationException($"there is no `{name}` in it");
        }
        return Show(at!.Value);
    }

    private Place? Named(Place holder, string name) => Fields(holder).Where(m => m.Name == name).Select(m => (Place?)m).FirstOrDefault();

    /// <summary>What a place holds: the object, when it is a pointer to one.</summary>
    private Place Whole(Place place)
    {
        while (Info(place.Type).Kind == TypeKind.Pointer)
            place = Target(place) ?? throw new InvalidOperationException($"`{place.Name}` is null");
        return place;
    }
}
