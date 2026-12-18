using System.Text;
using Larva.IR;
using Larva.Native;

namespace Larva.Tests;

/// <summary>
/// The stream intrinsics of the runtimes that run on .NET, in both of their copies: the VM's (<see cref="HostStreams"/>
/// itself) and the in-process native runtime's (behind <c>larva_stream_*</c>, <c>larva_net_*</c> and <c>larva_proc_*</c>,
/// called as compiled code calls them). Each test runs on both and must find the same: files and their modes, the
/// standard streams as UTF-8, connections and started programs.
/// </summary>
public sealed unsafe class HostStreamsTests : CheckedTest
{
    private readonly string folder = TestEnvironment.TempFolder("streams");

    public override void Dispose()
    {
        if (OperatingSystem.IsWindows()) // the in-process runtime is Windows only
        {
            NativeRuntime.Output = null;
            NativeRuntime.Input = null;
        }
        try { Directory.Delete(folder, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        base.Dispose();
    }

    /// <summary>The stream operations, however they are reached.</summary>
    private abstract class Streams
    {
        public abstract string Name { get; }
        public StringWriter Output { get; } = new();
        public abstract void Input(string text);
        public abstract long Open(string path, long mode);
        public abstract long Close(long handle);
        public abstract long Read(long handle, byte[] target, int count);
        public abstract long Write(long handle, byte[] source);
        public abstract long Seek(long handle, long offset, long origin);
        public abstract long Length(long handle);
        public abstract long Flush(long handle);
        public abstract long Connect(string host, long port);
        public abstract long Listen(long port);
        public abstract long Accept(long handle);
        public abstract long Port(long handle);
        public abstract long Start(string command, string arguments);
        public abstract long Wait(long handle);
        public abstract void CloseAll();

        public string ReadAll(long handle)
        {
            var bytes = new List<byte>();
            var buffer = new byte[64];
            for (long n; (n = Read(handle, buffer, buffer.Length)) > 0;)
                bytes.AddRange(buffer.Take((int)n));
            return Encoding.UTF8.GetString([.. bytes]);
        }
    }

    /// <summary>The VM's copy, called directly.</summary>
    private sealed class Direct : Streams
    {
        private TextReader input = new StringReader("");
        private readonly HostStreams streams;
        public StringWriter Errors { get; } = new();

        public Direct() => streams = new HostStreams(() => input, () => Output, () => Errors);

        public override string Name => "VM";
        public override void Input(string text) => input = new StringReader(text);
        public override long Open(string path, long mode) => streams.Open(path, mode);
        public override long Close(long handle) => streams.Close(handle);
        public override long Read(long handle, byte[] target, int count) => streams.Read(handle, target.AsSpan(0, count));
        public override long Write(long handle, byte[] source) => streams.Write(handle, source);
        public override long Seek(long handle, long offset, long origin) => streams.Seek(handle, offset, origin);
        public override long Length(long handle) => streams.Length(handle);
        public override long Flush(long handle) => streams.Flush(handle);
        public override long Connect(string host, long port) => streams.Connect(host, port);
        public override long Listen(long port) => streams.Listen(port);
        public override long Accept(long handle) => streams.Accept(handle);
        public override long Port(long handle) => streams.Port(handle);
        public override long Start(string command, string arguments) => streams.Start(command, arguments);
        public override long Wait(long handle) => streams.Wait(handle);
        public override void CloseAll() => streams.CloseAll();
    }

    /// <summary>The native runtime's copy, through its symbols: a text is a length and its UTF-16 units, bytes a length and the bytes.</summary>
    private sealed class Native : Streams
    {
        public Native()
        {
            NativeRuntime.Reset();
            NativeRuntime.Output = Output;
        }

        private static nint Symbol(string name) => NativeRuntime.Symbols[name];

        private static long[] Text(string text)
        {
            var cells = new long[1 + (text.Length + 3) / 4 + 1];
            cells[0] = text.Length;
            fixed (long* at = cells)
                text.AsSpan().CopyTo(new Span<char>(at + 1, text.Length));
            return cells;
        }

        public override string Name => "native";
        public override void Input(string text) => NativeRuntime.Input = new StringReader(text);

        public override long Open(string path, long mode)
        {
            fixed (long* text = Text(path))
                return ((delegate* unmanaged<long*, long, long>)Symbol("larva_stream_open"))(text, mode);
        }

        public override long Close(long handle) => ((delegate* unmanaged<long, long>)Symbol("larva_stream_close"))(handle);

        public override long Read(long handle, byte[] target, int count)
        {
            var cells = new long[1 + (target.Length + 7) / 8];
            cells[0] = target.Length;
            fixed (long* bytes = cells)
            {
                long n = ((delegate* unmanaged<long, long*, long, long, long>)Symbol("larva_stream_read"))(handle, bytes, 0, count);
                if (n > 0)
                    new Span<byte>(bytes + 1, (int)n).CopyTo(target);
                return n;
            }
        }

        public override long Write(long handle, byte[] source) => WriteAt(handle, source, 0, source.Length);

        public long WriteAt(long handle, byte[] source, long offset, long count)
        {
            var cells = new long[1 + (source.Length + 7) / 8];
            cells[0] = source.Length;
            fixed (long* bytes = cells)
            {
                source.CopyTo(new Span<byte>(bytes + 1, source.Length));
                return ((delegate* unmanaged<long, long*, long, long, long>)Symbol("larva_stream_write"))(handle, bytes, offset, count);
            }
        }

        public long ReadAt(long handle, int length, long offset, long count)
        {
            var cells = new long[1 + (length + 7) / 8];
            cells[0] = length;
            fixed (long* bytes = cells)
                return ((delegate* unmanaged<long, long*, long, long, long>)Symbol("larva_stream_read"))(handle, bytes, offset, count);
        }

        public override long Seek(long handle, long offset, long origin) => ((delegate* unmanaged<long, long, long, long>)Symbol("larva_stream_seek"))(handle, offset, origin);
        public override long Length(long handle) => ((delegate* unmanaged<long, long>)Symbol("larva_stream_length"))(handle);
        public override long Flush(long handle) => ((delegate* unmanaged<long, long>)Symbol("larva_stream_flush"))(handle);

        public override long Connect(string host, long port)
        {
            fixed (long* text = Text(host))
                return ((delegate* unmanaged<long*, long, long>)Symbol("larva_net_connect"))(text, port);
        }

        public override long Listen(long port) => ((delegate* unmanaged<long, long>)Symbol("larva_net_listen"))(port);
        public override long Accept(long handle) => ((delegate* unmanaged<long, long>)Symbol("larva_net_accept"))(handle);
        public override long Port(long handle) => ((delegate* unmanaged<long, long>)Symbol("larva_net_port"))(handle);

        public override long Start(string command, string arguments)
        {
            fixed (long* program = Text(command))
            fixed (long* args = Text(arguments))
                return ((delegate* unmanaged<long*, long*, long>)Symbol("larva_proc_start"))(program, args);
        }

        public override long Wait(long handle) => ((delegate* unmanaged<long, long>)Symbol("larva_proc_wait"))(handle);
        public override void CloseAll() => NativeRuntime.Reset();
    }

    /// <summary>Runs <paramref name="test"/> on the VM's copy and (on Windows, where the in-process runtime runs) on the native one.</summary>
    private void OnBoth(Action<Streams, string> test)
    {
        test(new Direct(), "VM: ");
        if (!OperatingSystem.IsWindows())
            return;
        var native = new Native();
        try
        {
            test(native, "native: ");
        }
        finally
        {
            NativeRuntime.Output = null;
            NativeRuntime.Input = null;
            NativeRuntime.Reset();
        }
    }

    private const long ReadMode = 1, WriteMode = 2, Create = 4, Truncate = 8, Append = 16, OnlyNew = 32;

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>A temporary folder is made by the call that gives it: one that was there already is not given as new.</summary>
    [Fact]
    public void A_folder_that_exists_is_not_made_again()
    {
        string path = Path.Combine(Path.GetTempPath(), "larva-" + Guid.NewGuid().ToString("N") + "-ñ");
        Check("the first time it is made", HostStreams.FileMore(13, path, "", out _) == 0 && Directory.Exists(path), path);
        Check("the second one fails", HostStreams.FileMore(13, path, "", out _) == -1, path);
        Directory.Delete(path);
    }

    /// <summary>
    /// The open modes: a missing file needs <c>create</c>, <c>only new</c> refuses one that exists, <c>truncate</c> empties
    /// it, <c>append</c> starts at its end (and can read back with <c>read</c>); what cannot be opened is -1.
    /// </summary>
    [Fact]
    public void Files_open_by_their_modes()
    {
        OnBoth((s, on) =>
        {
            string path = Path.Combine(folder, s.Name + "-modes.txt");
            Check(on + "a missing file is not opened without create", s.Open(path, ReadMode) == -1 && s.Open(path, WriteMode) == -1 && !File.Exists(path));
            long made = s.Open(path, WriteMode | Create | OnlyNew);
            Check(on + "created: the first handle is 3", made == 3, made.ToString());
            Check(on + "5 bytes written", s.Write(made, Utf8("hello")) == 5 && s.Length(made) == 5 && s.Flush(made) == 0);
            Check(on + "a write-only handle does not read", s.Read(made, new byte[4], 4) == -1);
            Check(on + "closed once", s.Close(made) == 0 && s.Close(made) == -1 && s.Length(made) == -1 && s.Flush(made) == -1);
            Check(on + "only-new refuses a file that exists", s.Open(path, WriteMode | Create | OnlyNew) == -1);

            long appending = s.Open(path, Append);
            Check(on + "append starts at the end", appending > 3 && s.Seek(appending, 0, 1) == 5 && s.Write(appending, Utf8(", you")) == 5 && s.Close(appending) == 0, appending.ToString());
            long both = s.Open(path, Append | ReadMode);
            Check(on + "append with read: at the end, and readable from the start", s.Seek(both, 0, 1) == 10 && s.Seek(both, 0, 0) == 0 && s.ReadAll(both) == "hello, you" && s.Write(both, Utf8("!")) == 1);
            Check(on + "the end is where reads stop", s.Read(both, new byte[4], 4) == 0 && s.Close(both) == 0);

            long reading = s.Open(path, ReadMode);
            var four = new byte[4];
            Check(on + "read up to the buffer", s.Read(reading, four, 4) == 4 && Encoding.UTF8.GetString(four) == "hell" && s.Read(reading, four, 2) == 2 && four[0] == (byte)'o');
            Check(on + "a read-only handle does not write", s.Write(reading, Utf8("x")) == -1);
            Check(on + "seek from the start, the position and the end", s.Seek(reading, 1, 0) == 1 && s.Seek(reading, 2, 1) == 3 && s.Seek(reading, -1, 2) == 10 && s.ReadAll(reading) == "!");
            Check(on + "a seek before the start fails", s.Seek(reading, -5, 0) == -1);
            Check(on + "the length does not move", s.Length(reading) == 11 && s.Close(reading) == 0);

            long emptied = s.Open(path, WriteMode | Truncate);
            Check(on + "truncate empties a file that exists", emptied >= 3 && s.Length(emptied) == 0 && s.Close(emptied) == 0, emptied.ToString());
            string other = Path.Combine(folder, s.Name + "-new.txt");
            long created = s.Open(other, WriteMode | Create | Truncate);
            Check(on + "and creates one that does not, with create", created >= 3 && File.Exists(other) && s.Close(created) == 0, created.ToString());
            Check(on + "but not without", s.Open(Path.Combine(folder, s.Name + "-none.txt"), WriteMode | Truncate) == -1);
            Check(on + "a folder is no file", s.Open(folder, ReadMode | Create) == -1 && s.Open(Path.Combine(folder, "no", "such", "folder.txt"), WriteMode | Create) == -1);

            Check(on + "handles that are not open: -1", s.Read(99, four, 4) == -1 && s.Write(99, four) == -1 && s.Seek(99, 0, 0) == -1 && s.Length(99) == -1 && s.Flush(99) == -1 && s.Close(99) == -1);
            Check(on + "the standard streams close and flush to nothing", s.Close(0) == 0 && s.Close(1) == 0 && s.Close(2) == 0 && s.Flush(0) == 0 && s.Flush(1) == 0 && s.Flush(2) == 0);
            Check(on + "they have no length and no position", s.Length(1) == -1 && s.Seek(1, 0, 0) == -1);

            long left = s.Open(path, ReadMode);
            s.CloseAll();
            Check(on + "the end of the program closes what is open (and the handles start again)", s.Read(left, four, 4) == -1 && s.Open(path, ReadMode) == 3);
            s.CloseAll();
        });
    }

    /// <summary>
    /// Standard input is read as UTF-8, a line at a time (a character is never split from its surrogate pair, though a
    /// small buffer takes its bytes in several reads); standard output decodes UTF-8 as it comes, a character's bytes
    /// arriving in different writes.
    /// </summary>
    [Fact]
    public void Standard_streams_are_utf8()
    {
        OnBoth((s, on) =>
        {
            s.Input("hé\nwörld 😀!");
            var buffer = new byte[64];
            long n = s.Read(0, buffer, 64);
            Check(on + "the first line, with its end: h é(2) \\n", n == 4 && Encoding.UTF8.GetString(buffer, 0, 4) == "hé\n", n.ToString());
            var small = new byte[3];
            var rest = new List<byte>();
            int reads = 0;
            for (long got; (got = s.Read(0, small, 3)) > 0; reads++)
                rest.AddRange(small.Take((int)got));
            Check(on + "the rest, three bytes at a time", Encoding.UTF8.GetString([.. rest]) == "wörld 😀!" && reads == 4, $"{Encoding.UTF8.GetString([.. rest])} in {reads} reads");
            Check(on + "then the end", s.Read(0, buffer, 64) == 0);

            var bytes = Utf8("añ€😀\n");
            Check(on + "written in pieces that split characters", s.Write(1, bytes[..2]) == 2 && s.Write(1, bytes[2..4]) == 2 && s.Write(1, bytes[4..8]) == 4 && s.Write(1, bytes[8..]) == bytes.Length - 8 && s.Flush(1) == 0);
            Check(on + "the text comes out whole", s.Output.ToString() == "añ€😀\n", s.Output.ToString());
            Check(on + "an empty write to the error stream", s.Write(2, []) == 0);
            if (s is Direct direct)
                Check(on + "errors go to their own writer", s.Write(2, Utf8("oops")) == 4 && direct.Errors.ToString() == "oops" && s.Output.ToString() == "añ€😀\n");
            if (s is Native native)
            {
                Check(on + "a range outside the array is refused", native.WriteAt(1, bytes, 4, bytes.Length) == -1 && native.WriteAt(1, bytes, -1, 1) == -1 && native.WriteAt(1, bytes, 0, -1) == -1
                    && native.ReadAt(0, 8, 4, 8) == -1 && native.ReadAt(0, 8, -1, 2) == -1 && native.ReadAt(0, 8, 0, -2) == -1);
                Check(on + "nothing more was written", s.Output.ToString() == "añ€😀\n", s.Output.ToString());
            }
        });
    }

    /// <summary>A listener, a connection to it and the accepted end: bytes go both ways, each end knows its port, and what does not exist is -1.</summary>
    [Fact]
    public void Connections_listen_connect_and_accept()
    {
        OnBoth((s, on) =>
        {
            long listener = s.Listen(0);
            long port = s.Port(listener);
            Check(on + "a listener on any port knows which", listener >= 3 && port is > 0 and < 65536, $"{listener} {port}");
            long client = s.Connect("127.0.0.1", port);
            long server = s.Accept(listener);
            Check(on + "connected and accepted", client > listener && server > client, $"{client} {server}");
            Check(on + "the accepted end is on the listener's port, the other on its own", s.Port(server) == port && s.Port(client) is > 0 and < 65536 && s.Port(client) != port, $"{s.Port(server)} {s.Port(client)}");
            Check(on + "sent", s.Write(client, Utf8("ping")) == 4 && s.Flush(client) == 0);
            var buffer = new byte[16];
            Check(on + "received", s.Read(server, buffer, 4) == 4 && Encoding.UTF8.GetString(buffer, 0, 4) == "ping");
            Check(on + "and back", s.Write(server, Utf8("pong!")) == 5 && s.Read(client, buffer, 16) == 5 && Encoding.UTF8.GetString(buffer, 0, 5) == "pong!");
            Check(on + "a connection has no length and no position", s.Length(client) == -1 && s.Seek(client, 0, 0) == -1);
            Check(on + "closing one end ends the other's reads", s.Close(client) == 0 && s.Read(server, buffer, 16) == 0 && s.Close(server) == 0);
            Check(on + "what is no listener accepts nothing; what is neither has no port", s.Accept(client) == -1 && s.Accept(99) == -1 && s.Port(99) == -1 && s.Port(1) == -1);
            Check(on + "a port that does not exist cannot be listened on", s.Listen(70000) == -1 && s.Listen(-1) == -1);
            Check(on + "the listener closes", s.Close(listener) == 0 && s.Port(listener) == -1 && s.Accept(listener) == -1);
            Check(on + "nobody listens there now", s.Connect("127.0.0.1", port) == -1);
            Check(on + "a port that does not exist cannot be connected to", s.Connect("127.0.0.1", 70000) == -1);
            s.CloseAll();
        });
    }

    /// <summary>A started program's output is read from its handle; waiting gives its exit code and closes the handle.</summary>
    [Fact]
    public void Programs_are_started_read_and_waited_for()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the command lines are cmd's");
        OnBoth((s, on) =>
        {
            long program = s.Start("cmd", "/c echo hello& exit 3");
            Check(on + "started", program >= 3, program.ToString());
            Check(on + "its output", s.ReadAll(program).Trim() == "hello");
            Check(on + "its exit code", s.Wait(program) == 3);
            Check(on + "waited for, it is gone", s.Wait(program) == -1 && s.Read(program, new byte[4], 4) == -1 && s.Close(program) == -1);
            Check(on + "what is no program is not waited for", s.Wait(1) == -1 && s.Wait(99) == -1);
            Check(on + "a program that does not exist is not started", s.Start("larva-no-such-program-here", "") == -1);
            long left = s.Start("cmd", "/c exit 0");
            Check(on + "a program can be closed without waiting", left >= 3 && s.Close(left) == 0 && s.Wait(left) == -1, left.ToString());
            s.CloseAll();
        });
    }
}
