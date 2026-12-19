namespace Larva.IR
{
    /// <summary>
    /// Operations the runtime provides (input/output), reached with <see cref="IntrinsicRvalue"/>. Each has a fixed
    /// signature, an id (the operand of the IL's <c>sys.intrinsic</c>) and the C function native code calls
    /// (<c>larva_print_i64</c>…): the VM and both native runtimes implement the same table.
    /// <para>
    /// Input never allocates in the runtime: <c>read.line</c> reads a line into the runtime's buffer and gives its length
    /// in UTF-16 code units (-1 at the end of the input), and <c>read.unit(i)</c> reads unit i of it. The command line is
    /// read the same way (<c>args.count</c>, <c>args.length(i)</c>, <c>args.unit(i, j)</c>); the language builds its own
    /// strings from the units. Those intrinsics take and give <c>i64</c> only. <c>format.f64</c> writes a float as text (what
    /// <c>print.f64</c> prints) into another buffer, read with <c>format.unit</c>.
    /// </para>
    /// </summary>
    public static class Intrinsics
    {
        public sealed record Info(int Id, string Name, IrType[] Parameters, IrType Result, string Symbol);

        private static readonly IrType Str = new ReferenceType(new ArrayType(IrType.U16), Mutable: false);

        /// <summary>Bytes the runtime reads (<c>&amp;[u8]</c>) and bytes it fills (<c>&amp;mut [u8]</c>): a <c>u8[]</c> in the language.</summary>
        public static readonly IrType Bytes = new ReferenceType(new ArrayType(IrType.U8), Mutable: false);
        public static readonly IrType MutableBytes = new ReferenceType(new ArrayType(IrType.U8), Mutable: true);

        /// <summary>
        /// A function value's code and environment (<c>thread.start</c>): in the IR any <c>fn(env) -&gt; ()</c> and the
        /// handle it takes, which the type checker matches; the runtime calls <c>code(environment)</c> on the new thread.
        /// </summary>
        public static readonly IrType Callback = new FunctionType([IrType.U8], IrType.Unit);
        public static readonly IrType CallbackEnvironment = new PointerType(IrType.Unit, Mutable: false);

        private static readonly IrType I64Ptr = IrType.PtrMut(IrType.I64);
        private static readonly IrType I32Ptr = IrType.PtrMut(IrType.I32);

        public static readonly Info[] All =
        [
            new(0, "print.i64", [IrType.I64], IrType.Unit, "larva_print_i64"),
            new(1, "print.u64", [IrType.U64], IrType.Unit, "larva_print_u64"),
            new(2, "print.f64", [IrType.F64], IrType.Unit, "larva_print_f64"),
            new(3, "print.bool", [IrType.Bool], IrType.Unit, "larva_print_bool"),
            new(4, "print.str", [Str], IrType.Unit, "larva_print_str"),
            new(5, "print.line", [], IrType.Unit, "larva_print_line"),
            new(6, "read.line", [], IrType.I64, "larva_read_line"),
            new(7, "read.unit", [IrType.I64], IrType.I64, "larva_read_unit"),
            new(8, "args.count", [], IrType.I64, "larva_args_count"),
            new(9, "args.length", [IrType.I64], IrType.I64, "larva_args_length"),
            new(10, "args.unit", [IrType.I64, IrType.I64], IrType.I64, "larva_args_unit"),
            new(11, "format.f64", [IrType.F64], IrType.I64, "larva_format_f64"),
            new(12, "format.unit", [IrType.I64], IrType.I64, "larva_format_unit"),
            // The collector (System.Runtime.GC): ask for a collection at the next safepoint, and what it has done.
            new(13, "gc.request", [], IrType.Unit, "larva_gc_request"),
            new(14, "gc.collections", [], IrType.I64, "larva_gc_collections"),
            new(15, "gc.objects", [], IrType.I64, "larva_gc_objects"),
            // Native memory and code (interop): zeroed memory C can use, freed explicitly; a C function's address.
            new(16, "mem.alloc", [IrType.I64], IrType.PtrMut(IrType.U8), "larva_mem_alloc"),
            new(17, "mem.free", [IrType.PtrMut(IrType.U8)], IrType.Unit, "larva_mem_free"),
            new(18, "native.symbol", [Str, Str], IrType.U64, "larva_native_symbol"),
            // Files, folders, the environment and processes (System.IO). A file is read whole into the runtime's buffer
            // (`file.read` gives its size, -1 when it cannot be read) and copied out with `file.take`; a folder's entries
            // are listed into another buffer (`dir.list` gives how many) and read a unit at a time, like the command line.
            // Paths are text; results are 0 for done and -1 for failed unless said otherwise.
            new(19, "file.read", [Str], IrType.I64, "larva_file_read"),
            new(20, "file.take", [MutableBytes], IrType.Unit, "larva_file_take"),
            new(21, "file.write", [Str, Bytes, IrType.I64], IrType.I64, "larva_file_write"),
            new(22, "file.kind", [Str], IrType.I64, "larva_file_kind"),
            new(23, "file.delete", [Str], IrType.I64, "larva_file_delete"),
            new(24, "file.time", [Str], IrType.I64, "larva_file_time"),
            new(25, "dir.create", [Str], IrType.I64, "larva_dir_create"),
            new(26, "dir.list", [Str], IrType.I64, "larva_dir_list"),
            new(27, "dir.length", [IrType.I64], IrType.I64, "larva_dir_length"),
            new(28, "dir.unit", [IrType.I64, IrType.I64], IrType.I64, "larva_dir_unit"),
            new(29, "env.get", [Str], IrType.I64, "larva_env_get"),
            new(30, "env.unit", [IrType.I64], IrType.I64, "larva_env_unit"),
            new(31, "process.run", [Str], IrType.I64, "larva_process_run"),
            // Text to a float, correctly rounded (the library checks the syntax first): its bits.
            new(32, "parse.f64", [Str], IrType.I64, "larva_parse_f64"),
            // The program's own collector (System.Runtime.GC.Install, `gc: custom`): the addresses of its allocate(u64 size) : u8*,
            // release(u8* block) and poll(i64 allocated, i64 live) : i32 functions, all 0 to put the runtime's back. The
            // interpreter and WebAssembly keep their own heaps and ignore it.
            new(33, "gc.custom", [IrType.U64, IrType.U64, IrType.U64], IrType.Unit, "larva_gc_custom"),
            // Time (System.Threading.Tasks): a monotonic clock in milliseconds (from an arbitrary start), and waiting.
            new(34, "time.now", [], IrType.I64, "larva_time_now"),
            new(35, "time.sleep", [IrType.I64], IrType.Unit, "larva_time_sleep"),
            // Streams (System.IO): files opened by handle (0, 1 and 2 are standard input, output and error). `stream.open`
            // takes a path and mode bits (1 read, 2 write, 4 create, 8 truncate, 16 append, 32 only a new file) and gives a
            // handle or -1; reads and writes take a range of a u8[] and give the bytes moved (0 at the end), or -1.
            new(36, "stream.open", [Str, IrType.I64], IrType.I64, "larva_stream_open"),
            new(37, "stream.close", [IrType.I64], IrType.I64, "larva_stream_close"),
            new(38, "stream.read", [IrType.I64, MutableBytes, IrType.I64, IrType.I64], IrType.I64, "larva_stream_read"),
            new(39, "stream.write", [IrType.I64, Bytes, IrType.I64, IrType.I64], IrType.I64, "larva_stream_write"),
            new(40, "stream.seek", [IrType.I64, IrType.I64, IrType.I64], IrType.I64, "larva_stream_seek"),
            new(41, "stream.length", [IrType.I64], IrType.I64, "larva_stream_length"),
            new(42, "stream.flush", [IrType.I64], IrType.I64, "larva_stream_flush"),
            // Floating-point functions (System.Math): floats travel to the C functions as their bits (an i64), and
            // come back the same way; the back ends reinterpret them. f64.bits and f64.from_bits are that reinterpretation.
            new(43, "math.sqrt", [IrType.F64], IrType.F64, "larva_math_sqrt"),
            new(44, "math.sin", [IrType.F64], IrType.F64, "larva_math_sin"),
            new(45, "math.cos", [IrType.F64], IrType.F64, "larva_math_cos"),
            new(46, "math.tan", [IrType.F64], IrType.F64, "larva_math_tan"),
            new(47, "math.asin", [IrType.F64], IrType.F64, "larva_math_asin"),
            new(48, "math.acos", [IrType.F64], IrType.F64, "larva_math_acos"),
            new(49, "math.atan", [IrType.F64], IrType.F64, "larva_math_atan"),
            new(50, "math.exp", [IrType.F64], IrType.F64, "larva_math_exp"),
            new(51, "math.log", [IrType.F64], IrType.F64, "larva_math_log"),
            new(52, "math.log10", [IrType.F64], IrType.F64, "larva_math_log10"),
            new(53, "math.floor", [IrType.F64], IrType.F64, "larva_math_floor"),
            new(54, "math.ceil", [IrType.F64], IrType.F64, "larva_math_ceil"),
            new(55, "math.atan2", [IrType.F64, IrType.F64], IrType.F64, "larva_math_atan2"),
            new(56, "math.pow", [IrType.F64, IrType.F64], IrType.F64, "larva_math_pow"),
            new(57, "f64.bits", [IrType.F64], IrType.I64, "larva_f64_bits"),
            new(58, "f64.from_bits", [IrType.I64], IrType.F64, "larva_f64_from_bits"),
            // Text in UTF-8 (str is String<u8>): its bytes written as they are.
            new(59, "print.utf8", [Bytes], IrType.Unit, "larva_print_utf8"),
            // The calendar clock (System.DateTime): now in 100-nanosecond ticks since 1970-01-01 UTC; the local time zone's
            // offset from UTC in seconds (east positive) at a moment given in seconds since 1970 UTC; and a monotonic clock
            // in nanoseconds (System.Diagnostics.Stopwatch).
            new(60, "time.utc", [], IrType.I64, "larva_time_utc"),
            new(61, "time.offset", [IrType.I64], IrType.I64, "larva_time_offset"),
            new(62, "time.precise", [], IrType.I64, "larva_time_precise"),
            // Threads (System.Threading). `thread.start` runs a function value on a new thread and gives its handle;
            // `thread.join` waits for it (a timeout in milliseconds, -1 for none) and gives 1 when it has finished, 0 on a
            // timeout (a joined handle is freed); `thread.id` is the current thread's number (1: the first).
            new(63, "thread.start", [Callback, CallbackEnvironment], IrType.I64, "larva_thread_start"),
            new(64, "thread.join", [IrType.I64, IrType.I64], IrType.I64, "larva_thread_join"),
            new(65, "thread.id", [], IrType.I64, "larva_thread_id"),
            new(66, "thread.yield", [], IrType.Unit, "larva_thread_yield"),
            new(67, "cpu.count", [], IrType.I64, "larva_cpu_count"),
            // Locks and conditions, by handle: a lock is held by one thread at a time (not re-entrant); a condition
            // releases its lock while it waits (a timeout in milliseconds, -1 for none; 1 woken, 0 timed out).
            new(68, "mutex.new", [], IrType.I64, "larva_mutex_new"),
            new(69, "mutex.lock", [IrType.I64], IrType.Unit, "larva_mutex_lock"),
            new(70, "mutex.trylock", [IrType.I64], IrType.I64, "larva_mutex_trylock"),
            new(71, "mutex.unlock", [IrType.I64], IrType.Unit, "larva_mutex_unlock"),
            new(72, "mutex.free", [IrType.I64], IrType.Unit, "larva_mutex_free"),
            new(73, "cond.new", [], IrType.I64, "larva_cond_new"),
            new(74, "cond.wait", [IrType.I64, IrType.I64, IrType.I64], IrType.I64, "larva_cond_wait"),
            new(75, "cond.signal", [IrType.I64], IrType.Unit, "larva_cond_signal"),
            new(76, "cond.broadcast", [IrType.I64], IrType.Unit, "larva_cond_broadcast"),
            new(77, "cond.free", [IrType.I64], IrType.Unit, "larva_cond_free"),
            // Atomic operations on an i64 or i32 in memory (sequentially consistent): add, exchange and
            // compare-exchange give the value before.
            new(78, "atomic.load.i64", [I64Ptr], IrType.I64, "larva_atomic_load_i64"),
            new(79, "atomic.store.i64", [I64Ptr, IrType.I64], IrType.Unit, "larva_atomic_store_i64"),
            new(80, "atomic.add.i64", [I64Ptr, IrType.I64], IrType.I64, "larva_atomic_add_i64"),
            new(81, "atomic.xchg.i64", [I64Ptr, IrType.I64], IrType.I64, "larva_atomic_xchg_i64"),
            new(82, "atomic.cas.i64", [I64Ptr, IrType.I64, IrType.I64], IrType.I64, "larva_atomic_cas_i64"),
            new(83, "atomic.load.i32", [I32Ptr], IrType.I32, "larva_atomic_load_i32"),
            new(84, "atomic.store.i32", [I32Ptr, IrType.I32], IrType.Unit, "larva_atomic_store_i32"),
            new(85, "atomic.add.i32", [I32Ptr, IrType.I32], IrType.I32, "larva_atomic_add_i32"),
            new(86, "atomic.xchg.i32", [I32Ptr, IrType.I32], IrType.I32, "larva_atomic_xchg_i32"),
            new(87, "atomic.cas.i32", [I32Ptr, IrType.I32, IrType.I32], IrType.I32, "larva_atomic_cas_i32"),
            // mem.copy(target, source, count): `count` bytes moved (the ranges may overlap).
            new(88, "mem.copy", [IrType.PtrMut(IrType.U8), IrType.PtrMut(IrType.U8), IrType.I64], IrType.Unit, "larva_mem_copy"),
            // mem.cmp(a, b, count): the first `count` bytes compared as unsigned values: < 0, 0 or > 0 (as C's memcmp).
            new(89, "mem.cmp", [IrType.PtrMut(IrType.U8), IrType.PtrMut(IrType.U8), IrType.I64], IrType.I64, "larva_mem_cmp"),
            // gc.domain(object): the GC domain the gc object belongs to (its header's byte; 0 in the program's own domain).
            new(90, "gc.domain", [IrType.PtrMut(IrType.U8)], IrType.I64, "larva_gc_domain"),
            // TCP (System.Net): connections are stream handles (stream.read/write/close work on them; no seek, no length).
            // connect(host, port) and accept(listener) give a connection's handle, listen(port) a listener's (0: any port,
            // net.port says which); -1 when it fails.
            new(91, "net.connect", [Str, IrType.I64], IrType.I64, "larva_net_connect"),
            new(92, "net.listen", [IrType.I64], IrType.I64, "larva_net_listen"),
            new(93, "net.accept", [IrType.I64], IrType.I64, "larva_net_accept"),
            new(94, "net.port", [IrType.I64], IrType.I64, "larva_net_port"),
            // Processes (System.Diagnostics.Process): start(command, arguments) runs a program with its standard output
            // captured, as a stream handle to read it from (-1 when it cannot start); wait(handle) waits for it to end and
            // gives its exit code, closing the handle.
            new(95, "proc.start", [Str, Str], IrType.I64, "larva_proc_start"),
            new(96, "proc.wait", [IrType.I64], IrType.I64, "larva_proc_wait"),
            // Handles (Larva.Polyglot): an object another language holds is a u64, a root until it is freed. handle.new of
            // a gc object (cast to a pointer; null gives 0), handle.get its object again (a handle that was freed stops the
            // program), handle.free gives it back; handle.count how many are held.
            new(97, "handle.new", [IrType.PtrMut(IrType.U8)], IrType.U64, "larva_handle_new"),
            new(98, "handle.get", [IrType.U64], IrType.PtrMut(IrType.U8), "larva_handle_get"),
            new(99, "handle.free", [IrType.U64], IrType.Unit, "larva_handle_free"),
            new(100, "handle.count", [], IrType.I64, "larva_handle_count"),
            // Calls in from another language: runtime.enter when one starts (the thread's first attaches it), runtime.leave
            // when it returns or calls out (the thread is stopped for collections until it enters again), thread.detach
            // when the thread will not call in again.
            new(101, "runtime.enter", [], IrType.Unit, "larva_runtime_enter"),
            new(102, "runtime.leave", [], IrType.Unit, "larva_runtime_leave"),
            new(103, "thread.detach", [], IrType.Unit, "larva_thread_detach"),
            // The lock a program's static constructors run under ($StaticInit: whichever threads make their first calls at
            // the same time, one runs them and the others wait). Re-entrant for the thread that holds it; a thread that
            // waits for it waits in the runtime (a collection does not wait for it).
            new(104, "init.lock", [], IrType.Unit, "larva_init_lock"),
            new(105, "init.unlock", [], IrType.Unit, "larva_init_unlock"),
            // A call out to another language's function (a callback) from Larva code, on any thread: runtime.callout
            // before it (the thread is stopped for collections while it runs the other language's code, which may call in
            // again), runtime.callin after.
            new(106, "runtime.callout", [], IrType.Unit, "larva_runtime_callout"),
            new(107, "runtime.callin", [], IrType.Unit, "larva_runtime_callin"),
            // Code loaded at run time (Assembly.Load of a plugin built for this program's runtime, native only). class.is:
            // whether loaded class `id` (an id the runtime gave, past the program's) is in [low, high), going up its bases.
            // ids.publish: the program's ids, as text lines `kind id name` (kind 0 type, 1 class, 2 class end), for plugins
            // to share. ids.resolve: a plugin's ids by its manifest (lines `slot kind name`, a class's base after `|`), the ids the
            // program gave, or new ones for what only the plugin has. plugin.load: loads the plugin at a path (UTF-8): 0, or
            // what failed (1 not loadable, 2 not a plugin, 3 built for another runtime, 4 its start failed); ids.resolve gives 3 too.
            new(108, "class.is", [IrType.I32, IrType.I32, IrType.I32], IrType.I64, "larva_class_is"),
            new(109, "ids.publish", [Bytes], IrType.Unit, "larva_ids_publish"),
            new(110, "ids.resolve", [Bytes, new ReferenceType(new ArrayType(IrType.I32), Mutable: true)], IrType.I64, "larva_ids_resolve"),
            new(111, "plugin.load", [Bytes], IrType.I64, "larva_plugin_load"),
            // JavaScript (WebAssembly only; elsewhere they stop the program). A JavaScript value is held by a handle (an
            // i64; 0 is undefined) until `js.free`. Text crosses as UTF-8: in as bytes, out by `js.text` (a transfer handle),
            // `js.text.length` and `js.text.take` (copy into bytes), then `js.free`. Arguments of `js.call` and `js.new` are pushed
            // first with `js.arg`. A call that throws gives -1, and `js.thrown` the error's handle. `js.callback` makes
            // a JavaScript function of a function value (kept until `js.free`): when called, its arguments are read with
            // `js.callback.count` and `js.callback.arg`, and `js.callback.return` gives what it returns.
            new(112, "js.global", [Bytes], IrType.I64, "larva_js_global"),
            new(113, "js.string", [Bytes], IrType.I64, "larva_js_string"),
            new(114, "js.number", [IrType.F64], IrType.I64, "larva_js_number"),
            new(115, "js.bool", [IrType.Bool], IrType.I64, "larva_js_bool"),
            new(116, "js.get", [IrType.I64, Bytes], IrType.I64, "larva_js_get"),
            new(117, "js.set", [IrType.I64, Bytes, IrType.I64], IrType.I64, "larva_js_set"),
            new(118, "js.arg", [IrType.I64], IrType.Unit, "larva_js_arg"),
            new(119, "js.call", [IrType.I64, Bytes], IrType.I64, "larva_js_call"),
            new(120, "js.new", [IrType.I64], IrType.I64, "larva_js_new"),
            new(121, "js.kind", [IrType.I64], IrType.I64, "larva_js_kind"),
            new(122, "js.to.number", [IrType.I64], IrType.F64, "larva_js_to_number"),
            new(123, "js.text", [IrType.I64], IrType.I64, "larva_js_text"),
            new(124, "js.text.take", [IrType.I64, MutableBytes], IrType.Unit, "larva_js_text_take"),
            new(125, "js.free", [IrType.I64], IrType.Unit, "larva_js_free"),
            new(126, "js.thrown", [], IrType.I64, "larva_js_thrown"),
            new(127, "js.callback", [Callback, CallbackEnvironment], IrType.I64, "larva_js_callback"),
            new(128, "js.callback.count", [], IrType.I64, "larva_js_callback_count"),
            new(129, "js.callback.arg", [IrType.I64], IrType.I64, "larva_js_callback_arg"),
            new(130, "js.callback.return", [IrType.I64], IrType.Unit, "larva_js_callback_return"),
            new(131, "js.same", [IrType.I64, IrType.I64], IrType.I64, "larva_js_same"),
            new(132, "js.eval", [Bytes], IrType.I64, "larva_js_eval"),
            new(133, "js.has", [IrType.I64, Bytes], IrType.I64, "larva_js_has"),
            new(134, "js.error.text", [IrType.I64], IrType.I64, "larva_js_error_text"),
            new(135, "js.callback.dispose", [IrType.I64], IrType.Unit, "larva_js_callback_dispose"),
            new(136, "js.text.length", [IrType.I64], IrType.I64, "larva_js_text_length"),
            // TCP, more: net.listen.at(host, port) listens on one address (numeric: "" or "0.0.0.0" every IPv4 one, "::"
            // every one, "127.0.0.1" this machine only); net.option(handle, option, value) sets 1 the receive timeout, 2 the
            // send timeout (ms; 0 none: a read that times out gives -1), 3 shuts down reading (0), writing (1) or both (2);
            // net.peer(handle, bytes) writes the other end's address as text into bytes: its length, or -1.
            new(137, "net.listen.at", [Str, IrType.I64], IrType.I64, "larva_net_listen_at"),
            new(138, "net.option", [IrType.I64, IrType.I64, IrType.I64], IrType.I64, "larva_net_option"),
            new(139, "net.peer", [IrType.I64, MutableBytes], IrType.I64, "larva_net_peer"),
            // Processes, more: proc.spawn(command, arguments, directory, environment, flags, memory) starts a program in a
            // folder ("" this one's) with its environment changed by lines `NAME=value` (`NAME=` removes it); flags 1 a pipe to
            // its standard input, 2 one from its standard error, 4 its error into its output's pipe, 8 it and what it starts
            // end when its handle is closed; memory > 0 the most it may commit (native runtime). proc.pipe(handle, which) the
            // handle of its input (0) or error (2) pipe, or -1; proc.poll(handle, ms) waits up to ms (< 0 forever): the exit
            // code, or -2 while it runs (the handle stays open); proc.kill(handle) ends it.
            new(140, "proc.spawn", [Str, Str, Str, Str, IrType.I64, IrType.I64], IrType.I64, "larva_proc_spawn"),
            new(141, "proc.pipe", [IrType.I64, IrType.I64], IrType.I64, "larva_proc_pipe"),
            new(142, "proc.poll", [IrType.I64, IrType.I64], IrType.I64, "larva_proc_poll"),
            new(143, "proc.kill", [IrType.I64], IrType.I64, "larva_proc_kill"),
            // A program that runs until it is told to end: host.start(name) starts to listen for that (Ctrl+C, SIGTERM and, when
            // the system's service manager started it, the service `name` being stopped): 1 when it runs as a service, else 0;
            // host.wait(ms) waits up to ms (< 0 forever): 1 when it was told, else 0; host.end(code) says it ended.
            new(144, "host.start", [Str], IrType.I64, "larva_host_start"),
            new(145, "host.wait", [IrType.I64], IrType.I64, "larva_host_wait"),
            new(146, "host.end", [IrType.I64], IrType.I64, "larva_host_end"),
            // Files, more: file.more(what, path, to): 1 moves path to `to` (2: replacing what is there), 3 copies a file (4:
            // replacing), 0 or -1; 5 whether path is a link (1, 0, or -1 when there is none); 6 a file's size, or -1; 7 makes
            // path the current folder; 8 path in full, 9 the current folder, 10 the program's own file: the text's length, or
            // -1, and env.unit its units; 11 sets when path was last written to the milliseconds since 1970 that `to` says in
            // digits; 12 makes an empty file and 13 a folder that only this user can open, when nothing has that name.
            new(147, "file.more", [IrType.I64, Str, Str], IrType.I64, "larva_file_more"),
            // TCP without waiting: net.try(handle, what, bytes, offset, count) reads (what 0) or writes (1) what can be at once,
            // or accepts a connection that is there (2): how many bytes or the connection's handle, -1 when it fails, -2 when
            // it would have to wait. net.watch(handle, what) asks to be told once when a connection or a listener can go on (what
            // 1: read or accept, 2: write): 0, or -1. net.poll(told, ms) waits up to ms (< 0: as long as it takes) and writes
            // into `told` (16 bytes or more), 8 bytes each, `handle * 4 + what` of those that can (or failed): how many, 0 on a timeout or after
            // net.wake(), which ends the wait going on or the next one. One thread polls at a time.
            new(148, "net.try", [IrType.I64, IrType.I64, MutableBytes, IrType.I64, IrType.I64], IrType.I64, "larva_net_try"),
            new(149, "net.poll", [MutableBytes, IrType.I64], IrType.I64, "larva_net_poll"),
            new(150, "net.wake", [], IrType.I64, "larva_net_wake"),
            new(151, "net.watch", [IrType.I64, IrType.I64], IrType.I64, "larva_net_watch"),
        ];

        private static readonly Dictionary<string, Info> byName = All.ToDictionary(i => i.Name);

        public static Info? Find(string name) => byName.GetValueOrDefault(name);

        /// <summary>
        /// What a library's name for a runtime service starts with: <c>larva.v1.env.get</c> is <c>env.get</c> as version 1 of
        /// the services has it. A service that changes its values or what it does is a new version; version 1 stays as it is,
        /// for the libraries compiled with it. A name without it is one of version 1 (libraries from before the names said it).
        /// </summary>
        public const string ServicePrefix = "larva.v1.";

        /// <summary>The service a library names, or null with why there is none.</summary>
        public static Info? Service(string name, out string? problem)
        {
            string own = name.StartsWith(ServicePrefix, StringComparison.Ordinal) ? name[ServicePrefix.Length..] : name;
            var info = Find(own);
            problem = info is not null ? null
                : own == name && OtherVersion(name) is { } version ? $"the runtime service \"{name}\" is of version {version}; this Larva has those of version 1: update Larva"
                : $"there is no runtime service \"{name}\"";
            return info;
        }

        /// <summary>The N of <c>larva.vN.…</c>, or null.</summary>
        private static string? OtherVersion(string name)
        {
            const string start = "larva.v";
            if (!name.StartsWith(start, StringComparison.Ordinal))
                return null;
            int dot = name.IndexOf('.', start.Length);
            return dot > start.Length && name[start.Length..dot].All(char.IsAsciiDigit) ? name[start.Length..dot] : null;
        }

        /// <summary>
        /// Whether a service takes arguments of these types: its parameters exactly, except that a <see cref="Callback"/>
        /// takes any <c>fn(env) -&gt; ()</c> and the <see cref="CallbackEnvironment"/> after it that function's env.
        /// </summary>
        public static bool Accepts(Info info, IrType[] arguments)
        {
            if (arguments.Length != info.Parameters.Length)
                return false;
            for (int i = 0; i < arguments.Length; i++)
            {
                var want = info.Parameters[i];
                if (ReferenceEquals(want, Callback))
                {
                    if (arguments[i] is not FunctionType { Parameters: [var environment], Result.IsUnit: true } || i + 1 >= arguments.Length || arguments[i + 1] != environment)
                        return false;
                    i++;
                    continue;
                }
                if (want != arguments[i])
                    return false;
            }
            return true;
        }

        /// <summary>Whether a program that calls this service runs more than one thread (every loop then polls).</summary>
        public const string ThreadStart = "thread.start";

        /// <summary>
        /// The attribute on an entry that reads its command line as text (<c>args.*</c>) and returns the process's exit
        /// code: executables pass it no numbers and do not print its result.
        /// </summary>
        public const string ProgramAttribute = "Larva.Program";

        /// <summary>Floats print with up to 15 significant digits, the same in the VM and native code.</summary>
        public const int FloatDigits = 15;
    }

    /// <summary><c>intrinsic "print.i64"(x)</c>: a call into the runtime (see <see cref="Intrinsics"/>).</summary>
    public sealed record IntrinsicRvalue(string Name, Operand[] Arguments) : Rvalue;
}
