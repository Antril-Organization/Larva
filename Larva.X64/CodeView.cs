using System.Text;

namespace Larva.X64
{
    /// <summary>Code from <paramref name="Offset"/> (from the function's start) on comes from <paramref name="Line"/> of <paramref name="File"/>; line 0: from no line a person wrote.</summary>
    public readonly record struct X64Line(int Offset, string File, int Line);

    /// <summary>A named local: where it is in the frame (from <c>rbp</c>) and its type as CodeView numbers the simple ones.</summary>
    public readonly record struct X64Variable(string Name, int Offset, uint Type);

    /// <summary>
    /// What a debugger reads, in CodeView (the format of MSVC's objects, which the linker gathers in a PDB): for each
    /// function its name, its named locals and the source line of each piece of its code.
    /// </summary>
    internal static class CodeView
    {
        public const string Section = ".debug$S";
        /// <summary>The section of the types: only the one every function is said to have (no arguments, no result), as a debugger leaves out one without a type.</summary>
        public const string TypesSection = ".debug$T";

        /// <summary>The number of that type: the second of the section (they start at 0x1000).</summary>
        private const int FunctionType = 0x1001;

        public static byte[] Types { get; } =
        [
            4, 0, 0, 0,
            6, 0, 0x01, 0x12, 0, 0, 0, 0,                                        // LF_ARGLIST: none
            14, 0, 0x08, 0x10, 3, 0, 0, 0, 0, 0, 0, 0, 0x00, 0x10, 0, 0,         // LF_PROCEDURE: void, near C, no parameters, that list
        ];

        private const ushort RelSection = 0x0A, RelSecRel = 0x0B;
        private const ushort ObjName = 0x1101, Compile3 = 0x113C, FrameProc = 0x1012, Proc = 0x1110, RegisterRelative = 0x1111, End = 0x0006;
        private const ushort Rbp = 334;

        /// <summary>The line of code a debugger passes over without stopping.</summary>
        private const int Hidden = 0xFEEFEE;

        /// <summary>The section's bytes and its relocations: where, to which function (its index) and of which type.</summary>
        public static (byte[] Bytes, List<(uint Offset, int Function, ushort Type)> Relocations) Write(IReadOnlyList<X64Function> functions)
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
                            writer.Write(variable.Type);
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
    }
}
