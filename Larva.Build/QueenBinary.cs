using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Larva.Build.Profiles;
using ValueType = Larva.Build.Profiles.ValueType;

namespace Larva.Build
{
    /// <summary>
    /// Binary queen files (<c>.qbin</c>): a queen document in fewer bytes than its text, its JSON or XML, read with no
    /// tokenizing. With its profile (the usual way) a chunk and a key are their number in the profile, not their name, and
    /// a value of an enumeration is its number among the options: <c>mode: safe</c> is three bytes. Bytes go as they are
    /// (no base64). Without a profile (<c>--self</c>) names go once, in a table, and entries name them by number.
    /// <code>
    /// "QBIN" 1                       magic, format
    /// flags                          1: by the profile (its name and the hash of its layout follow)
    /// varint terms…                  the queen version of the document (1.0)
    /// string profile, [u64 hash]     the profile (its name; with flag 1 the hash of its chunks, keys and options)
    /// varint names, string…          the names entries use that the profile has not
    /// varint chunks, chunk…          a chunk: its number, then varint entries, (key number, value)…
    /// </code>
    /// A number is a varint (LEB128); one that names the profile's chunk or key is below their count, else the count plus
    /// the number of a name in the table. A value is a tag and what it holds: text, a whole number (zig-zag varint), a
    /// number as written, false, true, a version, a name, a list, bytes, an option's number, an expression (as written).
    /// Strings are a varint length and UTF-8.
    /// </summary>
    public static class QueenBinary
    {
        public const string Extension = ".qbin";

        private static ReadOnlySpan<byte> Magic => "QBIN"u8;
        private const byte Format = 1;
        private const byte ByProfile = 1;
        private const int MaxVersionTerms = 64;

        private enum Tag : byte { Text, Int, Number, False, True, Version, Name, List, Bytes, Option, Expression }

        /// <summary>Whether <paramref name="data"/> starts like a binary queen file.</summary>
        public static bool Is(ReadOnlySpan<byte> data) => data.Length >= 5 && data[..4].SequenceEqual(Magic);

        /// <summary>
        /// The hash of a profile's layout: its chunks, their keys and their options, in order (what numbers mean). A file
        /// written with another layout is not read by it (QN161).
        /// </summary>
        public static ulong Hash(QueenProfile profile)
        {
            ulong hash = 14695981039346656037;
            void Add(string text)
            {
                foreach (byte b in Encoding.UTF8.GetBytes(text))
                    hash = (hash ^ b) * 1099511628211;
                hash = (hash ^ 0) * 1099511628211;
            }
            Add(profile.Name);
            foreach (var chunk in profile.Chunks)
            {
                Add("chunk " + chunk.Name);
                if (chunk.Open && OptionsOf(chunk.OtherKeys) is { } other)
                    Add("open " + string.Join(",", other.Options));
                foreach (var key in chunk.Keys)
                {
                    Add(key.Name);
                    if (OptionsOf(key.Type) is { } options)
                        Add(string.Join(",", options.Options));
                }
            }
            return hash;
        }

        /// <summary>
        /// <paramref name="document"/> in binary: by <paramref name="profile"/>'s numbers, or self-describing when it is
        /// null. A <c>@file</c>'s bytes are read from <paramref name="folder"/> (QN127 when missing).
        /// A version with more than 64 terms produces QN162 and no binary output.
        /// </summary>
        public static byte[] Write(QueenDocument document, QueenProfile? profile, string folder, List<QueenDiagnostic> diagnostics, bool self = false)
        {
            if (!CheckVersion(document.FormatVersion, document.File, diagnostics))
                return [];
            // Self-describing: names in the table, the profile's name only (to check it by when read).
            var layout = self ? null : profile;
            var names = new List<string>();
            var index = new Dictionary<string, int>(StringComparer.Ordinal);
            int Name(string name)
            {
                if (!index.TryGetValue(name, out int at))
                {
                    at = names.Count;
                    names.Add(name);
                    index[name] = at;
                }
                return at;
            }
            var chunkSpecs = layout?.Chunks.ToList() ?? [];
            var body = new Buffer();
            body.Varint((ulong)document.Chunks.Count);
            foreach (var chunk in document.Chunks)
            {
                int own = chunkSpecs.FindIndex(c => c.Name == chunk.Name);
                var spec = own >= 0 ? chunkSpecs[own] : null;
                body.Varint(own >= 0 ? (ulong)own : (ulong)(chunkSpecs.Count + Name(chunk.Name)));
                body.Varint((ulong)chunk.Entries.Count);
                foreach (var entry in chunk.Entries)
                {
                    int key = spec?.Keys.FindIndex(k => k.Name == entry.Key) ?? -1;
                    int keys = spec?.Keys.Count ?? 0;
                    body.Varint(key >= 0 ? (ulong)key : (ulong)(keys + Name(entry.Key)));
                    if (!Value(body, entry.Value, key >= 0 ? spec!.Keys[key].Type : spec?.OtherKeys, folder, document.File, diagnostics))
                        return [];
                }
            }
            var head = new Buffer();
            head.Bytes(Magic);
            head.Byte(Format);
            head.Byte(layout is null ? (byte)0 : ByProfile);
            head.Varint((ulong)document.FormatVersion.Terms.Length);
            foreach (uint term in document.FormatVersion.Terms)
                head.Varint(term);
            head.String(profile?.Name ?? "");
            if (layout is not null)
                head.U64(Hash(layout));
            head.Varint((ulong)names.Count);
            foreach (string name in names)
                head.String(name);
            head.Bytes(body.Span);
            return head.ToArray();
        }

        private static bool CheckVersion(QueenVersion version, string file, List<QueenDiagnostic> diagnostics)
        {
            if (version.Terms.Length <= MaxVersionTerms)
                return true;
            diagnostics.Add(new QueenDiagnostic("QN162", $"a binary queen version has at most {MaxVersionTerms} terms", file, version.Line, version.Column));
            return false;
        }

        private static bool Value(Buffer buffer, QueenValue value, ValueType? type, string folder, string file, List<QueenDiagnostic> diagnostics)
        {
            switch (value)
            {
                case QueenIdentifier name when OptionsOf(type) is { } options && Array.IndexOf(options.Options, name.Name) is >= 0 and var option:
                    buffer.Byte((byte)Tag.Option);
                    buffer.Varint((ulong)option);
                    break;
                case QueenIdentifier name:
                    buffer.Byte((byte)Tag.Name);
                    buffer.String(name.Name);
                    break;
                case QueenText text:
                    buffer.Byte((byte)Tag.Text);
                    buffer.String(text.Value);
                    break;
                case QueenNumber number when number.IsInteger && number.Value is >= long.MinValue and <= long.MaxValue
                                             && ((long)number.Value).ToString(CultureInfo.InvariantCulture) == number.Raw:
                    buffer.Byte((byte)Tag.Int);
                    long whole = (long)number.Value;
                    buffer.Varint((ulong)((whole << 1) ^ (whole >> 63)));
                    break;
                case QueenNumber number:
                    buffer.Byte((byte)Tag.Number);
                    buffer.String(number.Raw);
                    break;
                case QueenBool flag:
                    buffer.Byte((byte)(flag.Value ? Tag.True : Tag.False));
                    break;
                case QueenVersion version:
                    if (!CheckVersion(version, file, diagnostics))
                        return false;
                    buffer.Byte((byte)Tag.Version);
                    buffer.Varint((ulong)version.Terms.Length);
                    foreach (uint term in version.Terms)
                        buffer.Varint(term);
                    break;
                case QueenList list:
                    buffer.Byte((byte)Tag.List);
                    buffer.Varint((ulong)list.Items.Length);
                    foreach (var item in list.Items)
                        if (!Value(buffer, item, type is ListType { Item: var of } ? of : type, folder, file, diagnostics))
                            return false;
                    break;
                case QueenBytes bytes:
                    var data = bytes.Load(folder);
                    if (data is null)
                        diagnostics.Add(new QueenDiagnostic("QN127", $"`{bytes.File}` is not there (a path relative to the file's folder)", file, bytes.Line, bytes.Column));
                    buffer.Byte((byte)Tag.Bytes);
                    buffer.Varint((ulong)(data?.Length ?? 0));
                    buffer.Bytes(data ?? []);
                    break;
                default:
                    buffer.Byte((byte)Tag.Expression);
                    buffer.String(value.Display);
                    break;
            }
            return true;
        }

        /// <summary>
        /// The document <paramref name="data"/> holds. <paramref name="resolve"/> gives the profile its header names (for a
        /// file written by a profile: without it, or with another layout, QN161); null on a broken file (QN160).
        /// </summary>
        public static (QueenDocument? Document, QueenProfile? Profile) Read(byte[] data, string file, Func<string, QueenProfile?> resolve, List<QueenDiagnostic> diagnostics)
        {
            var reader = new Reader(data);
            void Broken(string why) => diagnostics.Add(new QueenDiagnostic("QN160", $"not a binary queen file: {why}", file, 1, 1));
            try
            {
                if (!Is(data))
                {
                    Broken("it does not start with `QBIN`");
                    return (null, null);
                }
                reader.Skip(4);
                if (reader.Byte() is var format && format != Format)
                {
                    Broken($"format {format}, this larva reads {Format}");
                    return (null, null);
                }
                bool byProfile = (reader.Byte() & ByProfile) != 0;
                var terms = new uint[reader.Count(MaxVersionTerms)];
                for (int i = 0; i < terms.Length; i++)
                    terms[i] = checked((uint)reader.Varint());
                string profileName = reader.String();
                QueenProfile? profile = null;
                if (byProfile)
                {
                    ulong hash = reader.U64();
                    profile = resolve(profileName);
                    if (profile is null)
                    {
                        diagnostics.Add(new QueenDiagnostic("QN161", $"it is written by the `{profileName}` profile, and no profile has that name here", file, 1, 1));
                        return (null, null);
                    }
                    if (Hash(profile) != hash)
                    {
                        diagnostics.Add(new QueenDiagnostic("QN161", $"it is written by another version of the `{profileName}` profile (its chunks, keys or options differ): pack it again with this one", file, 1, 1));
                        return (null, profile);
                    }
                }
                else if (profileName.Length > 0)
                    profile = resolve(profileName);
                var names = new string[reader.Count()];
                for (int i = 0; i < names.Length; i++)
                    names[i] = reader.String();
                var chunkSpecs = byProfile ? profile!.Chunks.ToList() : [];
                string NameAt(ulong number, int declared) =>
                    number - (ulong)declared < (ulong)names.Length ? names[number - (ulong)declared] : throw new FormatException($"name {number} is not in the file");
                var chunks = new List<QueenChunk>();
                int count = reader.Count();
                for (int c = 0; c < count; c++)
                {
                    ulong number = reader.Varint();
                    var spec = number < (ulong)chunkSpecs.Count ? chunkSpecs[(int)number] : null;
                    string chunkName = spec?.Name ?? NameAt(number, chunkSpecs.Count);
                    spec ??= byProfile ? null : profile?.Chunk(chunkName);
                    var chunk = new QueenChunk(chunkName, [], 0, 0);
                    int entries = reader.Count();
                    for (int e = 0; e < entries; e++)
                    {
                        ulong keyNumber = reader.Varint();
                        var keys = byProfile && spec is not null ? spec.Keys : [];
                        var key = keyNumber < (ulong)keys.Count ? keys[(int)keyNumber] : null;
                        string keyName = key?.Name ?? NameAt(keyNumber, keys.Count);
                        chunk.Entries.Add(new QueenEntry(keyName, Value(ref reader, key?.Type ?? spec?.OtherKeys, file, 0), 0, 0));
                    }
                    chunks.Add(chunk);
                }
                if (!reader.AtEnd)
                {
                    Broken("bytes after its last chunk");
                    return (null, null);
                }
                return (new QueenDocument(file, new QueenVersion(terms, 0, 0), chunks), profile);
            }
            catch (Exception e) when (e is FormatException or OverflowException or IndexOutOfRangeException or ArgumentOutOfRangeException or DecoderFallbackException)
            {
                Broken(e.Message);
                return (null, null);
            }
        }

        private static QueenValue Value(ref Reader reader, ValueType? type, string file, int depth)
        {
            switch ((Tag)reader.Byte())
            {
                case Tag.Text:
                    return new QueenText(reader.String(), 0, 0);
                case Tag.Int:
                    ulong zigzag = reader.Varint();
                    long whole = (long)(zigzag >> 1) ^ -(long)(zigzag & 1);
                    return new QueenNumber(whole, whole.ToString(CultureInfo.InvariantCulture), 0, 0);
                case Tag.Number:
                    string raw = reader.String();
                    return decimal.TryParse(raw, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal number)
                        ? new QueenNumber(number, raw, 0, 0)
                        : throw new FormatException($"`{raw}` is not a number");
                case Tag.False:
                    return new QueenBool(false, 0, 0);
                case Tag.True:
                    return new QueenBool(true, 0, 0);
                case Tag.Version:
                    var terms = new uint[reader.Count(MaxVersionTerms)];
                    for (int i = 0; i < terms.Length; i++)
                        terms[i] = checked((uint)reader.Varint());
                    return new QueenVersion(terms, 0, 0);
                case Tag.Name:
                    return new QueenIdentifier(reader.String(), 0, 0);
                case Tag.List:
                    if (depth >= QueenParser.MaxListDepth)
                        throw new FormatException($"lists nest more than {QueenParser.MaxListDepth} deep");
                    var items = new QueenValue[reader.Count()];
                    for (int i = 0; i < items.Length; i++)
                        items[i] = Value(ref reader, type is ListType { Item: var of } ? of : type, file, depth + 1);
                    return new QueenList(items, 0, 0);
                case Tag.Bytes:
                    return new QueenBytes(reader.Take(reader.Count()).ToArray(), null, 0, 0);
                case Tag.Option:
                    ulong option = reader.Varint();
                    return OptionsOf(type) is { } options && option < (ulong)options.Options.Length
                        ? new QueenIdentifier(options.Options[option], 0, 0)
                        : throw new FormatException($"option {option} is not one of the key's");
                case Tag.Expression:
                    // As written: read again as a queen value.
                    string written = reader.String();
                    var document = QueenParser.Parse($"queen 1.0;\nchunk X:\n   x: {written}\n", file, []);
                    return document?.Chunks.FirstOrDefault()?.Entries.FirstOrDefault()?.Value ?? new QueenText(written, 0, 0);
                case var tag:
                    throw new FormatException($"a value tagged {(byte)tag}");
            }
        }

        /// <summary>The enumeration a key's type is (or its list's items, or one alternative), whose options go by number.</summary>
        private static EnumType? OptionsOf(ValueType? type) => type switch
        {
            EnumType options => options,
            ListType { Item: var item } => OptionsOf(item),
            UnionType { Alternatives: var alternatives } => alternatives.OfType<EnumType>().FirstOrDefault(),
            _ => null,
        };

        /// <summary>
        /// A document as queen text (what <c>larva queen unpack</c> writes): bytes as <c>b64"…"</c>, text quoted when it
        /// would read as something else.
        /// </summary>
        /// <exception cref="FormatException">A text value contains a line break, which Queen text cannot represent.</exception>
        public static string Text(QueenDocument document)
        {
            var text = new StringBuilder($"queen {string.Join('.', document.FormatVersion.Terms)};\n");
            foreach (var chunk in document.Chunks)
            {
                text.Append($"\nchunk {chunk.Name}:\n");
                for (int i = 0; i < chunk.Entries.Count; i++)
                    text.Append($"   {chunk.Entries[i].Key}: {Written(chunk.Entries[i].Value)}{(i < chunk.Entries.Count - 1 ? "," : "")}\n");
            }
            return text.ToString();
        }

        private static string Written(QueenValue value) => value switch
        {
            QueenText text when text.Value.AsSpan().ContainsAny('\r', '\n') =>
                throw new FormatException("a text value contains a line break that Queen text cannot represent"),
            QueenText text when QueenParser.Classify(text.Value.Trim(), 0, 0) is QueenText && text.Value == text.Value.Trim()
                                && text.Value.Length > 0 && !text.Value.Contains(',') && !text.Value.Contains("//") && !System.Text.RegularExpressions.Regex.IsMatch(text.Value, @"\s/\*") && !text.Value.Contains("$[")
                                && !text.Value.Contains(']')
                                && text.Value[0] is not ('"' or '\'' or '[' or '@') && !text.Value.StartsWith("b64\"") && !text.Value.StartsWith("hex\"") => text.Value,
            QueenText text => "\"" + text.Value.Replace("\"", "\\\"") + "\"",
            QueenList list => "[" + string.Join(", ", list.Items.Select(Written)) + "]",
            QueenBytes { Data: var data } => $"b64\"{Convert.ToBase64String(data ?? [])}\"",
            _ => value.Display,
        };

        private sealed class Buffer
        {
            private byte[] bytes = new byte[256];
            private int length;

            public ReadOnlySpan<byte> Span => bytes.AsSpan(0, length);

            private Span<byte> Room(int count)
            {
                if (length + count > bytes.Length)
                    Array.Resize(ref bytes, Math.Max(bytes.Length * 2, length + count));
                var room = bytes.AsSpan(length, count);
                length += count;
                return room;
            }

            public void Byte(byte value) => Room(1)[0] = value;
            public void Bytes(ReadOnlySpan<byte> value) => value.CopyTo(Room(value.Length));
            public void U64(ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(Room(8), value);

            public void Varint(ulong value)
            {
                while (value >= 0x80)
                {
                    Byte((byte)(value | 0x80));
                    value >>= 7;
                }
                Byte((byte)value);
            }

            public void String(string value)
            {
                int count = Encoding.UTF8.GetByteCount(value);
                Varint((ulong)count);
                Encoding.UTF8.GetBytes(value, Room(count));
            }

            public byte[] ToArray() => Span.ToArray();
        }

        private ref struct Reader(byte[] data)
        {
            private readonly ReadOnlySpan<byte> data = data;
            private int position;

            public readonly bool AtEnd => position == data.Length;

            public void Skip(int count) => Take(count);

            public ReadOnlySpan<byte> Take(int count)
            {
                if (count < 0 || count > data.Length - position)
                    throw new FormatException("it ends before it should");
                var taken = data.Slice(position, count);
                position += count;
                return taken;
            }

            public byte Byte() => Take(1)[0];
            public ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));

            public ulong Varint()
            {
                ulong value = 0;
                for (int shift = 0; shift < 64; shift += 7)
                {
                    byte b = Byte();
                    int payload = b & 0x7F;
                    if (shift == 63 && payload > 1)
                        throw new FormatException("a number longer than 64 bits");
                    value |= (ulong)payload << shift;
                    if (b < 0x80)
                        return value;
                }
                throw new FormatException("a number longer than 64 bits");
            }

            /// <summary>A count: no more than the bytes left could hold (a broken file does not allocate gigabytes).</summary>
            public int Count(int most = int.MaxValue)
            {
                ulong count = Varint();
                if (count > (ulong)(data.Length - position) && count > 0 || count > (ulong)most)
                    throw new FormatException($"a count of {count}, more than it holds");
                return (int)count;
            }

            public string String() => Encoding.UTF8.GetString(Take(Count()));
        }
    }
}
