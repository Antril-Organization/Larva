using System.Text;
using Larva.IR;
using Larva.IR.Lowering;

namespace Larva.X64
{
    /// <summary>Code from <paramref name="Offset"/> (from the function's start) on comes from <paramref name="Line"/> of <paramref name="File"/>; line 0: from no line a person wrote.</summary>
    public readonly record struct X64Line(int Offset, string File, int Line);

    /// <summary>A named local: where it is in the frame (from <c>rbp</c>) and its type.</summary>
    public readonly record struct X64Variable(string Name, int Offset, IrType Type);

    /// <summary>
    /// What a debugger reads, in CodeView (the format of MSVC's objects, which the linker gathers in a PDB): for each
    /// function its name, its named locals and the source line of each piece of its code.
    /// </summary>
    internal static class CodeView
    {
        public const string Section = ".debug$S";
        /// <summary>The section of the types (<see cref="Types"/>).</summary>
        public const string TypesSection = ".debug$T";

        /// <summary>The type every function is said to have (no arguments, no result): a debugger leaves out one without a type.</summary>
        private const uint FunctionType = 0x1001;

        private const ushort RelSection = 0x0A, RelSecRel = 0x0B;
        private const ushort ObjName = 0x1101, Compile3 = 0x113C, FrameProc = 0x1012, Proc = 0x1110, RegisterRelative = 0x1111, UserType = 0x1108, End = 0x0006;
        private const ushort Rbp = 334;

        /// <summary>The line of code a debugger passes over without stopping.</summary>
        private const int Hidden = 0xFEEFEE;

        /// <summary>The section's bytes and its relocations: where, to which function (its index) and of which type.</summary>
        public static (byte[] Bytes, List<(uint Offset, int Function, ushort Type)> Relocations) Write(IReadOnlyList<X64Function> functions, TypeNumbers types)
        {
            var bytes = new MemoryStream();
            var writer = new BinaryWriter(bytes);
            var relocations = new List<(uint, int, ushort)>();
            void Relocate(int function)
            {
                relocations.Add(((uint)bytes.Position, function, RelSecRel));
                writer.Write(0);
                relocations.Add(((uint)bytes.Position, function, RelSection));
                writer.Write((ushort)0);
            }
            void Pad()
            {
                while (bytes.Position % 4 != 0)
                    writer.Write((byte)0);
            }
            void Sized(Action content, bool record)
            {
                long at = bytes.Position;
                if (record)
                    writer.Write((ushort)0);
                else
                    writer.Write(0);
                long from = bytes.Position;
                content();
                long end = bytes.Position;
                bytes.Position = at;
                if (record)
                    writer.Write((ushort)(end - from));
                else
                    writer.Write((int)(end - from));
                bytes.Position = end;
            }
            void Subsection(int kind, Action content)
            {
                writer.Write(kind);
                Sized(content, record: false);
                Pad();
            }
            void Symbol(ushort kind, Action? content = null) => Sized(() =>
            {
                writer.Write(kind);
                content?.Invoke();
            }, record: true);
            void Name(string name)
            {
                var text = Encoding.UTF8.GetBytes(name);
                writer.Write(text.AsSpan(0, Math.Min(text.Length, 4000)));
                writer.Write((byte)0);
            }

            // The files, each once: its name in the string table, its record in the checksums (none is given).
            var names = new MemoryStream();
            names.WriteByte(0);
            var files = new Dictionary<string, (int Name, int Record)>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in functions.SelectMany(f => f.Lines))
            {
                if (line.File.Length == 0 || files.ContainsKey(line.File))
                    continue;
                files[line.File] = ((int)names.Position, files.Count * 8);
                names.Write(Encoding.UTF8.GetBytes(line.File));
                names.WriteByte(0);
            }

            writer.Write(4);
            Subsection(0xF1, () =>
            {
                Symbol(ObjName, () =>
                {
                    writer.Write(0);
                    Name("larva");
                });
                Symbol(Compile3, () =>
                {
                    writer.Write(0);              // language: C, whose expressions every debugger reads
                    writer.Write((ushort)0xD0);   // x64
                    for (int i = 0; i < 8; i++)
                        writer.Write((ushort)(i is 0 or 4 ? 19 : 0)); // versions of the front and back ends
                    Name("Larva");
                });
            });
            for (int f = 0; f < functions.Count; f++)
            {
                var function = functions[f];
                int index = f;
                if (function.Lines.Count == 0)
                    continue;
                Subsection(0xF1, () =>
                {
                    Symbol(Proc, () =>
                    {
                        writer.Write(0);
                        writer.Write(0);
                        writer.Write(0);
                        writer.Write(function.Size);
                        writer.Write(function.BodyStart);
                        writer.Write(function.BodyEnd);
                        writer.Write(FunctionType);
                        Relocate(index);
                        writer.Write((byte)0);
                        Name(function.DisplayName);
                    });
                    Symbol(FrameProc, () =>
                    {
                        writer.Write(function.FrameSize);
                        writer.Write(0);
                        writer.Write(0);
                        writer.Write(0);
                        writer.Write(0);
                        writer.Write((ushort)0);
                        writer.Write(2 << 14 | 2 << 16); // locals and parameters from rbp
                    });
                    foreach (var variable in function.Variables)
                    {
                        Symbol(RegisterRelative, () =>
                        {
                            writer.Write(variable.Offset);
                            writer.Write(types.Of(variable.Type));
                            writer.Write(Rbp);
                            Name(variable.Name);
                        });
                    }
                    Symbol(End);
                });
                Subsection(0xF2, () =>
                {
                    Relocate(index);
                    writer.Write((ushort)0);
                    writer.Write(function.Size);
                    // A block for each run of lines of one file (code of no line goes with the file before it).
                    string file = function.Lines.First(l => l.File.Length > 0).File;
                    int at = 0;
                    while (at < function.Lines.Count)
                    {
                        int end = at;
                        while (end < function.Lines.Count && (function.Lines[end].File.Length == 0 || string.Equals(function.Lines[end].File, file, StringComparison.OrdinalIgnoreCase)))
                            end++;
                        if (end > at)
                        {
                            writer.Write(files[file].Record);
                            writer.Write(end - at);
                            writer.Write(12 + 8 * (end - at));
                            for (; at < end; at++)
                            {
                                var line = function.Lines[at];
                                writer.Write(line.Offset);
                                writer.Write((uint)(line.Line == 0 ? Hidden : Math.Min(line.Line, 0xFFFFFF)) | 0x80000000); // a statement
                            }
                        }
                        if (at < function.Lines.Count)
                            file = function.Lines[at].File;
                    }
                });
            }
            if (types.Defined.Count > 0)
            {
                Subsection(0xF1, () =>
                {
                    foreach (var (name, number) in types.Defined)
                    {
                        Symbol(UserType, () =>
                        {
                            writer.Write(number);
                            Name(name);
                        });
                    }
                });
            }
            Subsection(0xF4, () =>
            {
                foreach (var (name, _) in files.Values.OrderBy(v => v.Record))
                {
                    writer.Write(name);
                    writer.Write(0); // no checksum, and the padding to 4 bytes
                }
            });
            Subsection(0xF3, () => writer.Write(names.ToArray()));
            return (bytes.ToArray(), relocations);
        }

        /// <summary>
        /// The types of the locals, as records numbered from 0x1000: each struct is first declared by its name, which is how
        /// the others refer to it (two may hold each other), and defined at the end.
        /// </summary>
        public sealed class TypeNumbers
        {
            private const ushort Pointer = 0x1002, ArgumentList = 0x1201, FieldList = 0x1203, Index = 0x1404, Array = 0x1503, Structure = 0x1505, Procedure = 0x1008, Member = 0x150D;
            private const uint Near64 = 0x1000C; // a 64-bit pointer, of 8 bytes

            private readonly DebugTypes types;
            private readonly MemoryStream bytes = new();
            private readonly BinaryWriter writer;
            private readonly uint[] numbers;
            private uint next = 0x1000;

            public byte[] Section => bytes.ToArray();

            /// <summary>The definitions of the structs: the linker drops one nothing names.</summary>
            public List<(string Name, uint Number)> Defined { get; } = [];

            public TypeNumbers(IrModule module, IEnumerable<X64Function> functions)
            {
                writer = new BinaryWriter(bytes);
                writer.Write(4);
                Record(ArgumentList, () => writer.Write(0));
                Record(Procedure, () =>
                {
                    writer.Write(3); // void
                    writer.Write(0); // near C, no attributes, no parameters
                    writer.Write(next - 1);
                });
                types = new DebugTypes(module);
                foreach (var variable in functions.SelectMany(f => f.Variables))
                    types.Of(variable.Type);
                numbers = new uint[types.All.Count];
                for (int t = 0; t < numbers.Length; t++)
                {
                    if (types.All[t] is DebugStruct named)
                        numbers[t] = Struct(named, 0, 0, forward: true);
                }
                for (int t = 0; t < numbers.Length; t++)
                    Number(t);
                foreach (var type in types.All.OfType<DebugStruct>())
                    Define(type);
            }

            public uint Of(IrType type) => types.Of(type) is >= 0 and var index ? numbers[index] : 0;

            private uint Record(ushort kind, Action content)
            {
                long at = bytes.Position;
                writer.Write((ushort)0);
                writer.Write(kind);
                content();
                for (int pad = (int)(-bytes.Position & 3); pad > 0; pad--)
                    writer.Write((byte)(0xF0 | pad));
                long end = bytes.Position;
                bytes.Position = at;
                writer.Write((ushort)(end - at - 2));
                bytes.Position = end;
                return next++;
            }

            private uint Number(int index)
            {
                if (numbers[index] != 0)
                    return numbers[index];
                switch (types.All[index])
                {
                    case DebugPrimitive primitive:
                        return numbers[index] = Simple(primitive.Type.Kind);
                    case DebugPointer pointer:
                        uint target = pointer.Target < 0 ? 3 : Number(pointer.Target);
                        return numbers[index] = Record(Pointer, () =>
                        {
                            writer.Write(target == 0 ? 3 : target);
                            writer.Write(Near64);
                        });
                    case DebugArray array:
                        uint element = Number(array.Element);
                        return numbers[index] = Record(Array, () =>
                        {
                            writer.Write(element);
                            writer.Write(0x23); // u64
                            Numeric(array.Size);
                            Name("");
                        });
                    default:
                        return 0;
                }
            }

            private void Define(DebugStruct type)
            {
                // A record holds less than 64 KB: a longer list goes on in the one made before it.
                uint rest = 0;
                for (int from = (Math.Max(type.Members.Count, 1) - 1) / 200 * 200; from >= 0; from -= 200)
                {
                    uint after = rest;
                    int first = from;
                    rest = Record(FieldList, () =>
                    {
                        foreach (var (name, offset, member) in type.Members.Skip(first).Take(200))
                        {
                            writer.Write(Member);
                            writer.Write((ushort)3); // public
                            writer.Write(numbers[member]);
                            Numeric(offset);
                            Name(name);
                            for (int pad = (int)(-bytes.Position & 3); pad > 0; pad--)
                                writer.Write((byte)(0xF0 | pad));
                        }
                        if (after != 0)
                        {
                            writer.Write(Index);
                            writer.Write((ushort)0);
                            writer.Write(after);
                        }
                    });
                }
                Defined.Add((type.Name, Struct(type, rest, type.Members.Count, forward: false)));
            }

            private uint Struct(DebugStruct type, uint fields, int count, bool forward) => Record(Structure, () =>
            {
                writer.Write((ushort)Math.Min(count, ushort.MaxValue));
                writer.Write((ushort)(forward ? 0x80 : 0));
                writer.Write(fields);
                writer.Write(0);
                writer.Write(0);
                Numeric(forward ? 0 : type.Size);
                Name(type.Name);
            });

            private void Numeric(int value)
            {
                if (value < 0x8000)
                    writer.Write((ushort)value);
                else
                {
                    writer.Write((ushort)0x8004); // a 32-bit one follows
                    writer.Write(value);
                }
            }

            private void Name(string name)
            {
                var text = Encoding.UTF8.GetBytes(name);
                writer.Write(text.AsSpan(0, Math.Min(text.Length, 250)));
                writer.Write((byte)0);
            }

            private static uint Simple(Primitive kind) => kind switch
            {
                Primitive.Bool => 0x30,
                Primitive.I8 => 0x68,
                Primitive.U8 => 0x69,
                Primitive.I16 => 0x72,
                Primitive.U16 => 0x73,
                Primitive.I32 => 0x74,
                Primitive.U32 => 0x75,
                Primitive.I64 => 0x76,
                Primitive.U64 => 0x77,
                Primitive.I128 => 0x78,
                Primitive.U128 => 0x79,
                Primitive.F16 => 0x46,
                Primitive.F32 => 0x40,
                Primitive.F64 => 0x41,
                _ => 0,
            };
        }
    }
}
