namespace Larva.IR.Lowering
{
    /// <summary>A type as a debugger is told of it; the others are named by their place in <see cref="DebugTypes.All"/>.</summary>
    public abstract record DebugType;

    public sealed record DebugPrimitive(PrimitiveType Type) : DebugType;

    /// <summary>A handle, a reference or an address: 8 bytes (<paramref name="Target"/> -1: of nothing known).</summary>
    public sealed record DebugPointer(int Target) : DebugType;

    public sealed record DebugArray(int Element, int Count, int Size) : DebugType;

    /// <summary>A struct, or the object a handle points to.</summary>
    public sealed record DebugStruct(string Name) : DebugType
    {
        public int Size { get; set; }
        public List<(string Name, int Offset, int Type)> Members { get; } = [];
    }

    /// <summary>
    /// The types of a program's locals and everything they hold, for what back ends write for debuggers. An array is a
    /// struct <c>T[]</c> with its <c>Length</c> and its first element, <c>Items</c>; so is what a type ends in when it ends
    /// in its elements (a string's units).
    /// </summary>
    public sealed class DebugTypes(IrModule module)
    {
        private readonly Dictionary<IrType, int> indices = [];
        private readonly Queue<(IrType Type, DebugStruct Described)> pending = [];

        public List<DebugType> All { get; } = [];

        /// <summary>The place in <see cref="All"/> of a type, or -1 for one with nothing to show.</summary>
        public int Of(IrType type)
        {
            int index = Place(type);
            while (pending.TryDequeue(out var next))
                Describe(next.Type, next.Described);
            return index;
        }

        private int Add(IrType type, DebugType described)
        {
            indices[type] = All.Count;
            All.Add(described);
            return All.Count - 1;
        }

        private int Place(IrType type)
        {
            if (indices.TryGetValue(type, out int known))
                return known;
            switch (type)
            {
                case PrimitiveType { Kind: not Primitive.Unit } primitive:
                    return Add(type, new DebugPrimitive(primitive));
                case OptionalType optional:
                    return indices[type] = Place(optional.Inner);
                case ReferenceType or GcType or BoxType or PointerType:
                    return Add(type, new DebugPointer(Place(type.Pointee()!)));
                case FunctionType:
                    return Add(type, new DebugPointer(-1));
                case ArrayType array when Layouts.Of(array.Element, module) is not null:
                    return Struct(type, $"{Name(array.Element)}[]");
                case StructType of when of.Id < module.Structs.Length:
                    return Struct(type, module.Structs[of.Id].Name);
                case FixedArrayType inline when Layouts.Of(inline, module) is { } layout && Place(inline.Element) is >= 0 and var element && Layouts.Of(inline.Element, module) is { Size: > 0 } one:
                    return Add(type, new DebugArray(element, layout.Size / one.Size, layout.Size));
                default:
                    return indices[type] = -1;
            }
        }

        private int Struct(IrType type, string name)
        {
            var described = new DebugStruct(name);
            pending.Enqueue((type, described));
            return Add(type, described);
        }

        private string Name(IrType type) => type switch
        {
            StructType of when of.Id < module.Structs.Length => module.Structs[of.Id].Name,
            ArrayType array => $"{Name(array.Element)}[]",
            OptionalType or GcType or BoxType => Name(type is OptionalType optional ? optional.Inner : type.Pointee()!),
            _ => type.ToString(),
        };

        private void Describe(IrType type, DebugStruct described)
        {
            if (type is ArrayType array)
            {
                int header = Math.Max(8, Layouts.Of(array.Element, module)!.Align);
                Elements(described, 0, header, array.Element);
                return;
            }
            var definition = module.Structs[((StructType)type).Id];
            var trailing = Layouts.Trailing((StructType)type, module);
            if (Offsets((StructType)type) is not { } offsets)
                return;
            for (int f = 0; f < definition.Fields.Length && f < offsets.Length; f++)
            {
                if (f >= definition.FieldNames.Length || trailing is not null && f == definition.Fields.Length - 1)
                    continue;
                if (Layouts.Of(definition.Fields[f].Substitute(((StructType)type).Arguments), module) is not { } layout)
                    continue;
                described.Size = Math.Max(described.Size, offsets[f] + layout.Size);
                if (Place(definition.Fields[f].Substitute(((StructType)type).Arguments)) is >= 0 and var member)
                    described.Members.Add((definition.FieldNames[f], offsets[f], member));
            }
            if (trailing is { } end)
                Elements(described, end.LengthOffset, end.Header, end.Element);
            else if (Layouts.Of(type, module) is { } whole)
                described.Size = whole.Size;
        }

        private void Elements(DebugStruct described, int lengthOffset, int header, IrType element)
        {
            described.Members.Add(("Length", lengthOffset, Place(IrType.I64)));
            if (Place(element) is >= 0 and var items)
                described.Members.Add(("Items", header, items));
            described.Size = header;
        }

        private int[]? Offsets(StructType type) => Layouts.FieldOffsets(type, module);
    }
}
