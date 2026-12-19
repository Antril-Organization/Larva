using System.Text;

namespace Larva.IR
{
    /// <summary>
    /// The stream intrinsics (<c>stream.*</c>, see <see cref="Intrinsics"/>) for the runtimes that run on .NET (the VM and
    /// the in-process native runtime): open files by handle, 0, 1 and 2 being standard input, output and error. Standard
    /// output and error go to text writers (so a host can capture them), decoding UTF-8 as it comes; standard input is read
    /// from a text reader, encoded as UTF-8.
    /// </summary>
#if LARVA_NATIVE
    internal
#else
    public
#endif
    sealed class HostStreams(Func<TextReader> input, Func<TextWriter> output, Func<TextWriter> error)
    {
        private readonly Dictionary<long, Stream> files = [];
        private readonly Dictionary<long, System.Net.Sockets.TcpListener> listeners = [];
        private long next = 3;
        // Threads of a program open, read and close handles at once (the waits on the network run without the program's
        // turn): the tables are touched under this lock, the waits outside it.
        private readonly object sync = new();

        private bool Lookup(long handle, out Stream stream)
        {
            lock (sync)
                return files.TryGetValue(handle, out stream!);
        }

        private long Register(Stream stream)
        {
            lock (sync)
            {
                files[next] = stream;
                return next++;
            }
        }

        private readonly Dictionary<long, System.Diagnostics.Process> processes = [];

        /// <summary>A started program's other pipes (their handles, -1 when it has none) and whether closing it kills its tree.</summary>
        private readonly Dictionary<long, (long Input, long Error, bool Tree)> processPipes = [];

        /// <summary>The jobs that hold programs with a memory limit or killed with their tree (Windows), by handle.</summary>
        private readonly Dictionary<long, HostJob> jobs = [];

        /// <summary>The handles of programs' pipes other than their standard output (reads and writes wait on the program).</summary>
        private readonly HashSet<long> pipes = [];

        /// <summary>Whether a handle's reads wait on something outside (a connection, a listener, a program's output).</summary>
        public bool IsSocket(long handle)
        {
            lock (sync)
                return Lookup(handle, out var stream) ? stream is System.Net.Sockets.NetworkStream || processes.ContainsKey(handle) || pipes.Contains(handle) : listeners.ContainsKey(handle);
        }

        /// <summary>
        /// Starts a program (see <c>proc.spawn</c>): in <paramref name="directory"/> ("" this one's), with
        /// <paramref name="environment"/> changed by lines <c>NAME=value</c> (<c>NAME=</c> removes it); flags 1 a pipe to its
        /// standard input, 2 one from its standard error, 4 its standard error into its standard output, 8 its whole tree is
        /// killed when it is closed. <paramref name="memory"/> (&gt; 0): the most it may commit, in bytes (Windows; elsewhere
        /// the shell that runs it is given the limit). Its handle, or -1.
        /// </summary>
        public long Spawn(string command, string arguments, string directory, string environment, long flags, long memory)
        {
            try
            {
                bool input = (flags & 1) != 0, merge = (flags & 4) != 0, error = (flags & 2) != 0 && !merge;
                var info = CommandLine(command, arguments, memory);
                info.RedirectStandardError = error || merge;
                info.RedirectStandardInput = input;
                if (directory.Length > 0)
                    info.WorkingDirectory = directory;
                foreach (string line in environment.Split('\n'))
                {
                    int equals = line.IndexOf('=');
                    if (equals <= 0)
                        continue;
                    string name = line[..equals], value = line[(equals + 1)..];
                    if (value.Length == 0)
                        info.Environment.Remove(name);
                    else
                        info.Environment[name] = value;
                }
                var process = System.Diagnostics.Process.Start(info);
                if (process is null)
                    return -1;
                HostJob? job = null;
                if (OperatingSystem.IsWindows() && ((flags & 8) != 0 || memory > 0))
                {
                    job = HostJob.Holding(process, memory, (flags & 8) != 0);
                    if (job is null && !process.HasExited)
                    {
                        // It cannot be held to what was asked: it does not run without it.
                        process.Kill(entireProcessTree: true);
                        process.Dispose();
                        return -1;
                    }
                }
                Stream output = process.StandardOutput.BaseStream;
                if (merge)
                {
                    // Both into one pipe: the error's bytes copied into a stream the output's reader also gets.
                    var joined = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.In);
                    var writer = new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.Out, joined.ClientSafePipeHandle);
                    var gate = new object();
                    int open = 2;
                    void Pump(Stream from)
                    {
                        var buffer = new byte[4096];
                        try
                        {
                            int n;
                            while ((n = from.Read(buffer)) > 0)
                                lock (gate)
                                    writer.Write(buffer, 0, n);
                        }
                        catch (IOException) { }
                        lock (gate)
                        {
                            if (--open == 0)
                                writer.Dispose();
                        }
                    }
                    var outputStream = process.StandardOutput.BaseStream;
                    var errorStream = process.StandardError.BaseStream;
                    new Thread(() => Pump(outputStream)) { IsBackground = true }.Start();
                    new Thread(() => Pump(errorStream)) { IsBackground = true }.Start();
                    output = joined;
                }
                lock (sync)
                {
                    long handle = next++;
                    processes[handle] = process;
                    files[handle] = output;
                    long inputHandle = -1, errorHandle = -1;
                    if (input)
                    {
                        inputHandle = next++;
                        files[inputHandle] = process.StandardInput.BaseStream;
                        pipes.Add(inputHandle);
                    }
                    if (error)
                    {
                        errorHandle = next++;
                        files[errorHandle] = process.StandardError.BaseStream;
                        pipes.Add(errorHandle);
                    }
                    processPipes[handle] = (inputHandle, errorHandle, (flags & 8) != 0);
                    if (job is not null)
                        jobs[handle] = job;
                    return handle;
                }
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or ArgumentException)
            {
                return -1;
            }
        }

        /// <summary>The command line as the native runtime runs it: as it is on Windows, through <c>/bin/sh -c</c> elsewhere.</summary>
        private static System.Diagnostics.ProcessStartInfo CommandLine(string command, string arguments, long memory)
        {
            var info = OperatingSystem.IsWindows() ? new System.Diagnostics.ProcessStartInfo(command, arguments) : new System.Diagnostics.ProcessStartInfo("/bin/sh");
            if (!OperatingSystem.IsWindows())
            {
                string line = arguments.Length > 0 ? command + " " + arguments : command;
                info.ArgumentList.Add("-c");
                info.ArgumentList.Add(memory > 0 ? $"ulimit -v {Math.Max(1, memory / 1024)} || exit 127\n{line}" : line);
            }
            info.UseShellExecute = false;
            info.RedirectStandardOutput = true;
            return info;
        }

        /// <summary>A started program's pipe: 0 its standard input, 1 its output (the handle), 2 its error; -1 when it has none.</summary>
        public long Pipe(long handle, long which)
        {
            lock (sync)
            {
                if (!processPipes.TryGetValue(handle, out var pipesOf))
                    return -1;
                return which switch { 0 => pipesOf.Input, 1 => handle, 2 => pipesOf.Error, _ => -1 };
            }
        }

        /// <summary>Waits up to <paramref name="milliseconds"/> (&lt; 0: as long as it takes): the exit code, or -2 while it runs.</summary>
        public long Poll(long handle, long milliseconds)
        {
            System.Diagnostics.Process? process;
            lock (sync)
            {
                if (!processes.TryGetValue(handle, out process))
                    return -1;
            }
            try
            {
                if (milliseconds < 0)
                    process.WaitForExit();
                else if (!process.WaitForExit((int)Math.Min(milliseconds, int.MaxValue)))
                    return -2;
                return process.ExitCode;
            }
            catch (InvalidOperationException)
            {
                return -1; // closed meanwhile by another thread
            }
        }

        /// <summary>Ends a started program (its tree when it was started so): 0, or -1.</summary>
        public long Kill(long handle)
        {
            System.Diagnostics.Process? process;
            HostJob? job;
            bool tree;
            lock (sync)
            {
                if (!processes.TryGetValue(handle, out process))
                    return -1;
                tree = processPipes.TryGetValue(handle, out var pipesOf) && pipesOf.Tree;
                jobs.TryGetValue(handle, out job);
            }
            try
            {
                // The job holds what it started even once it has ended itself.
                if (job is not null && tree)
                    return job.Kill() ? 0 : -1;
                process.Kill(tree);
                return 0;
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException)
            {
                return -1;
            }
        }

        /// <summary>A listener on <paramref name="host"/> (a numeric address; "" any IPv4 address, "::" any address) at <paramref name="port"/>: its handle, or -1.</summary>
        public long ListenAt(string host, long port)
        {
            try
            {
                var address = host.Length == 0 ? System.Net.IPAddress.Any : System.Net.IPAddress.Parse(host);
                var listener = new System.Net.Sockets.TcpListener(address, (int)port);
                if (address.Equals(System.Net.IPAddress.IPv6Any))
                    listener.Server.DualMode = true;
                listener.Start(128);
                lock (sync)
                {
                    listeners[next] = listener;
                    return next++;
                }
            }
            catch (Exception e) when (e is System.Net.Sockets.SocketException or ArgumentException or FormatException)
            {
                return -1;
            }
        }

        /// <summary>A connection's setting (see <c>net.option</c>): 1 receive timeout, 2 send timeout (ms), 3 shutdown. 0, or -1.</summary>
        public long Option(long handle, long option, long value)
        {
            if (!Lookup(handle, out var stream) || stream is not System.Net.Sockets.NetworkStream network)
                return -1;
            try
            {
                switch (option)
                {
                    case 1:
                        network.Socket.ReceiveTimeout = (int)Math.Clamp(value, 0, int.MaxValue);
                        return 0;
                    case 2:
                        network.Socket.SendTimeout = (int)Math.Clamp(value, 0, int.MaxValue);
                        return 0;
                    case 3:
                        try
                        {
                            network.Socket.Shutdown(value == 0 ? System.Net.Sockets.SocketShutdown.Receive : value == 1 ? System.Net.Sockets.SocketShutdown.Send : System.Net.Sockets.SocketShutdown.Both);
                        }
                        finally
                        {
                            lock (sync)
                            {
                                if (value != 1)
                                    over.Add(handle * 4 + 1);
                                if (value != 0)
                                    over.Add(handle * 4 + 2);
                            }
                            WakePoll();
                        }
                        return 0;
                    default:
                        return -1;
                }
            }
            catch (Exception e) when (e is System.Net.Sockets.SocketException or ObjectDisposedException)
            {
                return -1;
            }
        }

        /// <summary>Reads (0), writes (1) or accepts (2) what can be at once (see <c>net.try</c>): -2 when it would wait.</summary>
        public long Try(long handle, long what, Span<byte> bytes)
        {
            System.Net.Sockets.TcpListener? listener;
            lock (sync)
                listeners.TryGetValue(handle, out listener);
            try
            {
                if (what == 2)
                    return listener is null ? -1 : listener.Pending() ? Accept(handle) : -2;
                if (!Lookup(handle, out var stream) || stream is not System.Net.Sockets.NetworkStream network)
                    return -1;
                if (bytes.Length == 0)
                    return 0;
                if (what == 0)
                    return Over(handle * 4 + 1) || network.Socket.Poll(0, System.Net.Sockets.SelectMode.SelectRead) ? network.Socket.Receive(bytes) : -2;
                // A little at a time: what a connection that can be written to takes without a wait.
                return Over(handle * 4 + 2) || network.Socket.Poll(0, System.Net.Sockets.SelectMode.SelectWrite) ? network.Socket.Send(bytes[..Math.Min(bytes.Length, 2048)]) : -2;
            }
            catch (Exception e) when (e is System.Net.Sockets.SocketException or ObjectDisposedException or InvalidOperationException)
            {
                return -1;
            }
        }

        /// <summary>A datagram socket connected to itself: what is sent to it ends a <see cref="PollSockets"/>.</summary>
        private System.Net.Sockets.Socket? waker;

        private System.Net.Sockets.Socket Waker()
        {
            lock (sync)
            {
                if (waker is null)
                {
                    var made = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, System.Net.Sockets.ProtocolType.Udp);
                    made.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
                    made.Connect(made.LocalEndPoint!);
                    waker = made;
                }
                return waker;
            }
        }

        public long WakePoll()
        {
            try
            {
                return Waker().Send([1]) == 1 ? 0 : -1;
            }
            catch (Exception e) when (e is System.Net.Sockets.SocketException or ObjectDisposedException)
            {
                return -1;
            }
        }

        /// <summary>What <see cref="Watch"/> was asked for and <see cref="PollSockets"/> did not tell yet (<c>handle * 4 + what</c>).</summary>
        private readonly HashSet<long> watched = [];

        /// <summary>What this end shut down (<c>handle * 4</c> and 1, 2 or both): what waits on it goes on, though Windows does not tell.</summary>
        private readonly HashSet<long> over = [];

        private bool Over(long token)
        {
            lock (sync)
                return over.Contains(token);
        }

        /// <summary>Asks <see cref="PollSockets"/> to tell once when a handle can be read or accept (1), or written (2).</summary>
        public long Watch(long handle, long what)
        {
            lock (sync)
            {
                if (!listeners.ContainsKey(handle) && !(files.TryGetValue(handle, out var stream) && stream is System.Net.Sockets.NetworkStream))
                    return -1;
                watched.Add(handle * 4 + what);
            }
            return WakePoll();
        }

        /// <summary>Waits until something watched can go on and writes which into <paramref name="told"/>: how many, 0 on a timeout or a wake.</summary>
        public long PollSockets(Span<byte> told, long timeout)
        {
            System.Net.Sockets.Socket wake;
            try
            {
                wake = Waker();
            }
            catch (System.Net.Sockets.SocketException)
            {
                return -1;
            }
            List<System.Net.Sockets.Socket> reads = [wake], writes = [], errors = [];
            List<(long Token, System.Net.Sockets.Socket Socket)> sockets = [];
            bool some = false;
            lock (sync)
            {
                foreach (long token in watched.ToArray())
                {
                    var socket = listeners.TryGetValue(token >> 2, out var listener) ? listener.Server
                        : files.TryGetValue(token >> 2, out var stream) && stream is System.Net.Sockets.NetworkStream network ? network.Socket : null;
                    if (socket is null)
                    {
                        watched.Remove(token); // closed meanwhile
                        continue;
                    }
                    sockets.Add((token, socket));
                    some |= over.Contains(token);
                    ((token & 2) != 0 ? writes : reads).Add(socket);
                    errors.Add(socket);
                }
            }
            try
            {
                System.Net.Sockets.Socket.Select(reads, writes, errors, some ? 0 : timeout < 0 ? -1 : (int)(Math.Min(timeout, int.MaxValue / 1000) * 1000));
            }
            catch (Exception e) when (e is System.Net.Sockets.SocketException or ObjectDisposedException)
            {
                return 0; // one was closed meanwhile: the next turn goes without it
            }
            if (reads.Contains(wake))
            {
                Span<byte> dropped = stackalloc byte[16];
                while (wake.Available > 0)
                    wake.Receive(dropped);
            }
            int count = 0;
            lock (sync)
            {
                foreach (var (token, socket) in sockets)
                {
                    if (count * 8 + 8 > told.Length)
                        break;
                    if (((token & 2) != 0 ? writes : reads).Contains(socket) || errors.Contains(socket) || over.Contains(token))
                    {
                        watched.Remove(token);
                        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(told[(count++ * 8)..], token);
                    }
                }
            }
            return count;
        }

        /// <summary>The address of a connection's other end as text (an IPv4 client of a dual-stack listener as IPv4), or null.</summary>
        public string? Peer(long handle)
        {
            if (!Lookup(handle, out var stream) || stream is not System.Net.Sockets.NetworkStream network)
                return null;
            try
            {
                if (network.Socket.RemoteEndPoint is not System.Net.IPEndPoint end)
                    return null;
                var address = end.Address.IsIPv4MappedToIPv6 ? end.Address.MapToIPv4() : end.Address;
                return address.ToString();
            }
            catch (Exception e) when (e is System.Net.Sockets.SocketException or ObjectDisposedException)
            {
                return null;
            }
        }

        /// <summary>Starts a program with its standard output captured: the handle to read it from, or -1.</summary>
        public long Start(string command, string arguments)
        {
            try
            {
                // The program itself, no shell: its name may have spaces.
                var info = new System.Diagnostics.ProcessStartInfo(command, arguments) { UseShellExecute = false, RedirectStandardOutput = true };
                var process = System.Diagnostics.Process.Start(info);
                if (process is null)
                    return -1;
                lock (sync)
                {
                    processes[next] = process;
                    files[next] = process.StandardOutput.BaseStream;
                    return next++;
                }
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or ArgumentException)
            {
                return -1;
            }
        }

        /// <summary>Waits for a started program: its exit code (-1 when it is no program); the handle is closed.</summary>
        public long Wait(long handle)
        {
            // Its pipes stay as they are while it runs: another thread may be writing to it or reading it.
            long code = Poll(handle, -1);
            return Close(handle) == 0 ? code : -1;
        }

        /// <summary>A TCP connection to <paramref name="host"/> at <paramref name="port"/>: its handle, or -1.</summary>
        public long Connect(string host, long port)
        {
            try
            {
                var client = new System.Net.Sockets.TcpClient();
                client.NoDelay = true;
                client.Connect(host, (int)port);
                return Register(client.GetStream());
            }
            catch (Exception e) when (e is System.Net.Sockets.SocketException or IOException or ArgumentException or InvalidOperationException)
            {
                return -1;
            }
        }

        /// <summary>A listener on <paramref name="port"/> (0: any): its handle, or -1.</summary>
        public long Listen(long port)
        {
            try
            {
                var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, (int)port);
                listener.Start(16);
                lock (sync)
                {
                    listeners[next] = listener;
                    return next++;
                }
            }
            catch (Exception e) when (e is System.Net.Sockets.SocketException or ArgumentException)
            {
                return -1;
            }
        }

        /// <summary>Waits for a connection on a listener: its handle, or -1.</summary>
        public long Accept(long handle)
        {
            System.Net.Sockets.TcpListener? listener;
            lock (sync)
            {
                if (!listeners.TryGetValue(handle, out listener))
                    return -1;
            }
            try
            {
                var socket = listener.AcceptSocket();
                socket.NoDelay = true;
                return Register(new System.Net.Sockets.NetworkStream(socket, ownsSocket: true));
            }
            catch (Exception e) when (e is System.Net.Sockets.SocketException or ObjectDisposedException or InvalidOperationException)
            {
                return -1;
            }
        }

        /// <summary>The local port of a listener or a connection, or -1.</summary>
        public long Port(long handle)
        {
            lock (sync)
            {
                if (listeners.TryGetValue(handle, out var listener))
                    return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
                if (Lookup(handle, out var stream) && stream is System.Net.Sockets.NetworkStream network)
                    return ((System.Net.IPEndPoint?)network.Socket.LocalEndPoint)?.Port ?? -1;
                return -1;
            }
        }
        private readonly Decoder outputDecoder = new UTF8Encoding(false).GetDecoder();
        private readonly Decoder errorDecoder = new UTF8Encoding(false).GetDecoder();
        private byte[] pendingInput = [];
        private int pendingAt;

        /// <summary>Mode bits: 1 read, 2 write, 4 create, 8 truncate, 16 append, 32 only a new file. A handle, or -1.</summary>
        public long Open(string path, long mode)
        {
            bool read = (mode & 1) != 0, write = (mode & 2) != 0 || (mode & 16) != 0;
            bool exists = File.Exists(path);
            if ((mode & 32) != 0 && exists || !exists && (mode & 4) == 0)
                return -1;
            var fileMode = (mode & 16) != 0 ? FileMode.Append
                : (mode & 8) != 0 ? (exists ? FileMode.Truncate : FileMode.Create)
                : exists ? FileMode.Open : FileMode.CreateNew;
            var access = read && write ? FileAccess.ReadWrite : write ? FileAccess.Write : FileAccess.Read;
            if (fileMode == FileMode.Append && read)
            {
                fileMode = FileMode.OpenOrCreate;
                access = FileAccess.ReadWrite;
            }
            try
            {
                var stream = new FileStream(path, fileMode, access, FileShare.ReadWrite);
                if ((mode & 16) != 0)
                    stream.Seek(0, SeekOrigin.End);
                return Register(stream);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return -1;
            }
        }

        /// <summary>Makes <see cref="PollSockets"/> let go of a socket about to be closed: the system keeps it open while something waits on it.</summary>
        private void Unwatch()
        {
            if (waker is not null)
                WakePoll();
        }

        public long Close(long handle)
        {
            if (handle < 3)
                return 0;
            System.Net.Sockets.TcpListener? listener;
            System.Diagnostics.Process? process;
            HostJob? job;
            Stream? stream;
            List<Stream> others = [];
            bool tree = false;
            lock (sync)
            {
                if (listeners.Remove(handle, out listener))
                {
                    Unwatch();
                    listener.Stop();
                    return 0;
                }
                over.Remove(handle * 4 + 1);
                over.Remove(handle * 4 + 2);
                processes.Remove(handle, out process);
                jobs.Remove(handle, out job);
                pipes.Remove(handle);
                if (process is not null && processPipes.Remove(handle, out var pipesOf))
                {
                    tree = pipesOf.Tree;
                    foreach (long pipe in new[] { pipesOf.Input, pipesOf.Error })
                    {
                        if (pipe >= 0 && files.Remove(pipe, out var other))
                            others.Add(other);
                        pipes.Remove(pipe);
                    }
                }
                if (!files.Remove(handle, out stream))
                    return -1;
            }
            if (stream is System.Net.Sockets.NetworkStream)
                Unwatch();
            job?.Dispose(); // ends what is left in it
            if (process is not null && tree && job is null)
            {
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            }
            process?.Dispose();
            stream.Dispose();
            foreach (var other in others)
                other.Dispose();
            return 0;
        }

        /// <summary>Reads up to <paramref name="target"/>'s length: how many (0 at the end), or -1.</summary>
        public long Read(long handle, Span<byte> target)
        {
            if (handle == 0)
            {
                output().Flush();
                int count = 0;
                while (count < target.Length)
                {
                    if (pendingAt >= pendingInput.Length)
                    {
                        // A character at a time, as UTF-8 (a pair of surrogates together).
                        int c = input().Read();
                        if (c < 0)
                            break;
                        string text = char.IsHighSurrogate((char)c) && input().Peek() >= 0 ? new string([(char)c, (char)input().Read()]) : ((char)c).ToString();
                        pendingInput = System.Text.Encoding.UTF8.GetBytes(text);
                        pendingAt = 0;
                    }
                    target[count++] = pendingInput[pendingAt++];
                    if (pendingAt >= pendingInput.Length && target[count - 1] == (byte)'\n')
                        break; // a line at a time, as a console gives it
                }
                return count;
            }
            if (!Lookup(handle, out var stream) || !stream.CanRead)
                return -1;
            try
            {
                return stream.Read(target);
            }
            catch (IOException)
            {
                return -1;
            }
        }

        /// <summary>Writes <paramref name="source"/>: how many bytes, or -1.</summary>
        public long Write(long handle, ReadOnlySpan<byte> source)
        {
            if (handle is 1 or 2)
            {
                var decoder = handle == 1 ? outputDecoder : errorDecoder;
                var chars = new char[decoder.GetCharCount(source, flush: false)];
                decoder.GetChars(source, chars, flush: false);
                (handle == 1 ? output() : error()).Write(chars);
                return source.Length;
            }
            if (!Lookup(handle, out var stream) || !stream.CanWrite)
                return -1;
            try
            {
                stream.Write(source);
                return source.Length;
            }
            catch (IOException)
            {
                return -1;
            }
        }

        /// <summary>Moves to <paramref name="offset"/> from the start (0), the position (1) or the end (2): the new position, or -1.</summary>
        public long Seek(long handle, long offset, long origin)
        {
            if (!Lookup(handle, out var stream) || !stream.CanSeek)
                return -1;
            try
            {
                return stream.Seek(offset, origin == 0 ? SeekOrigin.Begin : origin == 1 ? SeekOrigin.Current : SeekOrigin.End);
            }
            catch (IOException)
            {
                return -1;
            }
        }

        public long Length(long handle) => Lookup(handle, out var stream) && stream.CanSeek ? stream.Length : -1;

        public long Flush(long handle)
        {
            if (handle is 1 or 2)
            {
                (handle == 1 ? output() : error()).Flush();
                return 0;
            }
            if (handle == 0)
                return 0;
            if (!Lookup(handle, out var stream))
                return -1;
            stream.Flush();
            return 0;
        }

        /// <summary><c>file.more</c> (see <see cref="Intrinsics"/>): its result, and the text a path operation gives.</summary>
        public static long FileMore(long what, string path, string to, out string? said)
        {
            said = null;
            try
            {
                switch (what)
                {
                    case 1 or 2 when Directory.Exists(path):
                        Directory.Move(path, to);
                        return 0;
                    case 1 or 2:
                        File.Move(path, to, what == 2);
                        return 0;
                    case 3 or 4:
                        File.Copy(path, to, what == 4);
                        return 0;
                    case 5:
                        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ? 1 : 0;
                    case 6:
                        return File.Exists(path) ? new FileInfo(path).Length : -1;
                    case 7:
                        Directory.SetCurrentDirectory(path);
                        return 0;
                    case 8 or 9 or 10:
                        said = what == 8 ? Path.GetFullPath(path) : what == 9 ? Directory.GetCurrentDirectory() : Environment.ProcessPath;
                        return said?.Length ?? -1;
                    case 11:
                        if (!File.Exists(path) && !Directory.Exists(path))
                            return -1;
                        File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch.AddMilliseconds(long.Parse(to, System.Globalization.CultureInfo.InvariantCulture)));
                        return 0;
                    case 12:
                    {
                        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                        if (!OperatingSystem.IsWindows())
                            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                        new FileStream(path, options).Dispose();
                        return 0;
                    }
                    case 13:
                        // The system's own call: Directory.CreateDirectory takes one that is there already.
                        return OperatingSystem.IsWindows() ? CreateDirectoryW(path, 0) ? 0 : -1 : mkdir(path, 0x1C0 /* 0700 */) == 0 ? 0 : -1;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
            }
            return -1;
        }

        private readonly ManualResetEventSlim told = new();
        private List<System.Runtime.InteropServices.PosixSignalRegistration>? signals;

        /// <summary><c>host.start</c>: from here on Ctrl+C and the system's request to end tell the program (<see cref="HostWait"/>) instead of ending it. 0: it is no service.</summary>
        public long HostStart()
        {
            lock (sync)
            {
                if (signals is not null)
                    return 0;
                told.Reset(); // what an earlier run was told is not for this one
                void Told(System.Runtime.InteropServices.PosixSignalContext context)
                {
                    context.Cancel = true;
                    told.Set();
                }
                signals =
                [
                    System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGINT, Told),
                    System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, Told),
                ];
                return 0;
            }
        }

        /// <summary><c>host.wait</c>: waits up to <paramref name="milliseconds"/> (&lt; 0: as long as it takes) to be told to end: 1 when it was, else 0.</summary>
        public long HostWait(long milliseconds) => told.Wait(milliseconds < 0 ? Timeout.Infinite : (int)Math.Min(milliseconds, int.MaxValue)) ? 1 : 0;

        /// <summary><c>host.end</c>: the program has finished what it had to: the signals are the system's again.</summary>
        public long HostEnd()
        {
            List<System.Runtime.InteropServices.PosixSignalRegistration>? taken;
            lock (sync)
                (taken, signals) = (signals, null);
            foreach (var signal in taken ?? [])
                signal.Dispose();
            return 0;
        }

        /// <summary>Closes every file still open (when the program ends).</summary>
        public void CloseAll()
        {
            HostEnd();
            told.Reset();
            long[] started;
            lock (sync)
                started = [.. processes.Keys];
            // As the program would close them: with their pipes, and their tree when it was asked.
            foreach (long handle in started)
                Close(handle);
            lock (sync)
            {
                foreach (var stream in files.Values)
                    stream.Dispose();
                files.Clear();
                foreach (var listener in listeners.Values)
                    listener.Stop();
                listeners.Clear();
                foreach (var job in jobs.Values)
                    job.Dispose();
                jobs.Clear();
                processes.Clear();
                processPipes.Clear();
                pipes.Clear();
                watched.Clear();
                over.Clear();
                next = 3;
            }
        }

        [System.Runtime.InteropServices.DllImport("kernel32", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern bool CreateDirectoryW(string path, nint security);

        [System.Runtime.InteropServices.DllImport("libc")]
        private static extern int mkdir([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string path, uint mode);
    }

    /// <summary>A Windows job: a program and everything it starts, with a memory limit, ended together (also when this process ends).</summary>
    internal sealed class HostJob : IDisposable
    {
        private nint handle;

        private HostJob(nint handle) => this.handle = handle;

        /// <summary>A job holding <paramref name="process"/> (what it started before this is not in it), or null.</summary>
        public static HostJob? Holding(System.Diagnostics.Process process, long memory, bool tree)
        {
            nint job = CreateJobObjectW(0, 0);
            if (job == 0)
                return null;
            var limits = new Limits { Flags = 0x400 | (tree ? 0x2000u : 0) | (memory > 0 ? 0x200u : 0), JobMemory = memory > 0 ? (nuint)memory : 0 }; // die on an unhandled exception, kill on close, the job's memory
            if (SetInformationJobObject(job, 9, ref limits, (uint)System.Runtime.InteropServices.Marshal.SizeOf<Limits>()) && AssignProcessToJobObject(job, process.Handle))
                return new HostJob(job);
            CloseHandle(job);
            return null;
        }

        public bool Kill()
        {
            lock (this)
                return handle != 0 && TerminateJobObject(handle, 137);
        }

        public void Dispose()
        {
            lock (this)
            {
                if (handle != 0)
                    CloseHandle(handle);
                handle = 0;
            }
        }

        /// <summary>JOBOBJECT_EXTENDED_LIMIT_INFORMATION.</summary>
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct Limits
        {
            public long ProcessTime, JobTime;
            public uint Flags;
            public nuint SmallestSet, LargestSet;
            public uint Processes;
            public nuint Affinity;
            public uint Priority, Scheduling;
            public ulong Reads, Writes, Others, ReadBytes, WriteBytes, OtherBytes;
            public nuint ProcessMemory, JobMemory, PeakProcess, PeakJob;
        }

        [System.Runtime.InteropServices.DllImport("kernel32", SetLastError = true)]
        private static extern nint CreateJobObjectW(nint security, nint name);

        [System.Runtime.InteropServices.DllImport("kernel32", SetLastError = true)]
        private static extern bool SetInformationJobObject(nint job, int kind, ref Limits limits, uint size);

        [System.Runtime.InteropServices.DllImport("kernel32", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(nint job, nint process);

        [System.Runtime.InteropServices.DllImport("kernel32", SetLastError = true)]
        private static extern bool TerminateJobObject(nint job, uint code);

        [System.Runtime.InteropServices.DllImport("kernel32")]
        private static extern bool CloseHandle(nint handle);
    }
}
