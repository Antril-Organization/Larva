using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Larva.Cli.Debugging;

internal enum StopReason { Breakpoint, Step, Pause, Exception }

internal enum StepKind { Over, Into, Out }

/// <param name="Described">Whether the program says what its function is (the runtime's and the system's: only a name).</param>
/// <param name="At">The address that says the line and the locals: for a caller, the one of its call.</param>
internal readonly record struct StackFrame(string Function, bool Described, SourceLine? Line, ulong Code, ulong At, ulong Base, ulong Stack);

/// <summary>
/// Runs a program under the system's debugging interface: breakpoints at source lines, steps by line, the stack and memory.
/// One thread starts the program and takes its events, as the system asks; the others hand it what to do
/// (<see cref="Ask{T}"/>).
/// </summary>
/// <param name="mine">Whether a source file is the user's: steps do not stop in the others.</param>
[SupportedOSPlatform("windows")]
internal sealed unsafe class WindowsDebugger(DebuggedProcess program, Func<string, bool> mine)
{
    private const uint Continue = 0x00010002, NotHandled = 0x80010001;
    private const uint BreakpointException = 0x80000003, SingleStepException = 0x80000004, LarvaException = 0xE04C5641, AccessViolation = 0xC0000005;

    private readonly BlockingCollection<Action> work = [];
    private readonly TaskCompletionSource started = new();
    private nint process;
    private int mainThread;
    private Symbols symbols = null!;
    private readonly Dictionary<int, nint> threads = [];
    private bool exited, stopped, resume, pausing, loaded;
    private int exitCode;

    /// <summary>Told each time the program stops: why, on which thread, and the text of an exception.</summary>
    public required Action<StopReason, int, string?> Stopped { get; init; }
    public required Action<int> Exited { get; init; }
    public required Action<int, bool> ThreadChanged { get; init; }

    /// <summary>Whether an exception stops the program where it is thrown.</summary>
    public bool StopAtThrow { get; set; }

    /// <summary>Starts the program and waits until it is loaded, before its first instruction.</summary>
    public void Start()
    {
        new Thread(Run) { IsBackground = true, Name = "debugger" }.Start();
        started.Task.GetAwaiter().GetResult();
    }

    public bool HasLines => symbols.HasLines;

    public Symbols Symbols => symbols;

    /// <summary>Whether a source file is the user's.</summary>
    public bool IsMine(string file) => mine(file);

    /// <summary>Runs something on the debugger's thread and gives what it gives.</summary>
    public T Ask<T>(Func<T> what)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            work.Add(() =>
            {
                try
                {
                    done.SetResult(what());
                }
                catch (Exception e)
                {
                    done.SetException(e);
                }
            });
        }
        catch (InvalidOperationException)
        {
            throw new InvalidOperationException("the program ended");
        }
        return done.Task.GetAwaiter().GetResult();
    }

    private void NeedsStop()
    {
        if (!stopped)
            throw new InvalidOperationException("the program is running");
    }

    // ── The events ─────────────────────────────────────

    private void Run()
    {
        try
        {
            process = program.Create();
            symbols = new Symbols(process, Path.GetDirectoryName(program.File)!);
        }
        catch (Exception e)
        {
            if (process != 0)
                TerminateProcess(process, 1);
            started.SetException(e);
            return;
        }
        byte* data = stackalloc byte[256];
        while (!exited)
        {
            if (!WaitForDebugEvent(data, 20))
            {
                while (work.TryTake(out var asked))
                    asked();
                continue;
            }
            int thread = *(int*)(data + 8);
            uint answer = Handle(*(int*)data, data + 16, thread);
            if (stopped)
            {
                resume = false;
                while (!resume)
                    work.Take()();
                stopped = false;
                if (threads.ContainsKey(thread))
                    Past(thread, Register(thread, ThreadContext.Rip));
                // Another thread stepped, from where a breakpoint is.
                if (step is { } current && current.Thread != thread)
                    Past(current.Thread, Register(current.Thread, ThreadContext.Rip));
            }
            ContinueDebugEvent(program.Id, thread, answer);
        }
        // What it wrote last comes before its end.
        program.Finish();
        work.CompleteAdding();
        while (work.TryTake(out var late))
            late();
        symbols.Dispose();
        CloseHandle(process);
        Exited(exitCode);
    }

    private uint Handle(int kind, byte* detail, int thread)
    {
        switch (kind)
        {
            case 3: // the process
                mainThread = thread;
                threads[thread] = *(nint*)(detail + 16);
                symbols.LoadProgram(*(nint*)detail, program.File, *(ulong*)(detail + 24));
                CloseHandle(*(nint*)detail);
                break;
            case 2: // a thread
                threads[thread] = *(nint*)detail;
                if (loaded)
                    ThreadChanged(thread, true);
                break;
            case 4: // the end of one
                threads.Remove(thread);
                if (step?.Thread == thread)
                    EndStep();
                if (rearm?.Thread == thread)
                    Rearm();
                ThreadChanged(thread, false);
                break;
            case 5:
                exited = true;
                exitCode = *(int*)detail;
                // Before it was loaded: something it needs is missing.
                started.TrySetException(new InvalidOperationException($"{program.File} ended before it started (0x{exitCode:X8})"));
                break;
            case 6: // a library
                symbols.LoadLibrary(*(nint*)detail, *(ulong*)(detail + 8));
                CloseHandle(*(nint*)detail);
                break;
            case 7:
                symbols.UnloadLibrary(*(ulong*)detail);
                break;
            case 1:
                // EXCEPTION_RECORD: code, flags, another, address, how many details, the details; then whether it is the first chance.
                return Exception(*(uint*)detail, *(ulong*)(detail + 16), *(ulong*)(detail + 40), *(int*)(detail + 152) != 0, thread);
        }
        return Continue;
    }

    private uint Exception(uint code, ulong address, ulong accessed, bool first, int thread)
    {
        if (code == BreakpointException)
        {
            if (!loaded)
            {
                loaded = stopped = true; // the system's own, once everything is loaded
                started.SetResult();
            }
            else if (patched.ContainsKey(address))
                Hit(address, thread);
            else if (removed.Contains(address))
                Move(thread, address); // taken out while this thread was at it
            else
            {
                EndStep();
                Stop(StopReason.Pause, pausing && threads.ContainsKey(mainThread) ? mainThread : thread, null);
                pausing = false;
            }
            return Continue;
        }
        if (rearm is { } waiting && waiting.Thread == thread)
            Rearm();
        if (code == SingleStepException)
        {
            // One that runs until some place goes on: this was only to put a breakpoint back.
            if (step is { } current && current.Thread == thread && temporary.Count == 0)
                Stepped(current);
            return Continue;
        }
        // Where it is thrown: a cleanup on its way that throws it again is of no line.
        if (first && !(StopAtThrow && code == LarvaException && Walk(thread, 5).FirstOrDefault(f => f.Described).Line is not null))
            return NotHandled;
        EndStep();
        Stop(StopReason.Exception, thread, code switch
        {
            LarvaException => first ? "An exception is thrown." : "Nothing catches this exception.",
            AccessViolation => $"The program used memory that is not its own, at 0x{accessed:x}.",
            _ => $"The system stops the program: 0x{code:X8}.",
        });
        return NotHandled;
    }

    private void Stop(StopReason reason, int thread, string? text)
    {
        stopped = true;
        frames.Clear();
        Stopped(reason, thread, text);
    }

    // ── Breakpoints ────────────────────────────────────

    /// <summary>The instructions replaced by a breakpoint, each with its first byte.</summary>
    private readonly Dictionary<ulong, byte> patched = [];
    private readonly HashSet<ulong> removed = [];

    /// <summary>The user's, by file, and those of the step in course.</summary>
    private readonly Dictionary<string, HashSet<ulong>> asked = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<ulong> temporary = [];

    /// <summary>A thread that goes past a breakpoint one instruction, the others held, to put it back after.</summary>
    private (int Thread, ulong Address, List<nint> Held)? rearm;

    private bool Asked(ulong address) => asked.Values.Any(a => a.Contains(address));

    private void Patch(ulong address)
    {
        byte original;
        if (patched.ContainsKey(address) || !Read(address, &original, 1))
            return;
        patched[address] = original;
        removed.Remove(address);
        if (rearm?.Address != address)
            Write(address, 0xCC);
    }

    private void Unpatch(ulong address)
    {
        if (temporary.Contains(address) || Asked(address) || !patched.Remove(address, out byte original))
            return;
        Write(address, original);
        removed.Add(address);
    }

    /// <summary>The breakpoints of a file, instead of those it had: for each line asked, the one it is at (null: no code).</summary>
    public List<int?> SetBreakpoints(string file, IReadOnlyList<int> lines)
    {
        asked.Remove(file, out var before);
        var now = asked[file] = [];
        var placed = new List<int?>();
        foreach (int line in lines)
        {
            var (at, addresses) = symbols.Places(file, line);
            placed.Add(addresses.Count > 0 ? at : null);
            foreach (ulong address in addresses)
            {
                now.Add(address);
                Patch(address);
            }
        }
        foreach (ulong address in before ?? [])
            Unpatch(address);
        return placed;
    }

    private void Hit(ulong address, int thread)
    {
        Move(thread, address);
        if (Asked(address))
        {
            EndStep();
            Stop(StopReason.Breakpoint, thread, null);
            return;
        }
        // One of a step counts only for its thread, and not in a deeper call of the same function: but a step into a call
        // gets to whatever code of the user's that call reaches.
        if (step is { } current && current.Thread == thread)
        {
            ulong frame = FrameOf(thread);
            if (frame >= current.Frame || current.Kind == StepKind.Into && entries!.Contains(address))
            {
                ClearTemporary();
                // In another activation, which caught what this one threw or was called by it, any line counts.
                Stepped(frame == current.Frame ? current : current with { From = null }, landed: true);
                return;
            }
        }
        Past(thread, address);
    }

    /// <summary>The thread goes on from where a breakpoint is: its instruction runs alone, then the breakpoint is put back.</summary>
    private void Past(int thread, ulong address)
    {
        if (rearm is not null || !patched.TryGetValue(address, out byte original))
            return;
        Write(address, original);
        rearm = (thread, address, [.. threads.Where(t => t.Key != thread && SuspendThread(t.Value) != uint.MaxValue).Select(t => t.Value)]);
        Trap(thread);
    }

    private void Rearm()
    {
        var (_, address, held) = rearm!.Value;
        rearm = null;
        if (patched.ContainsKey(address))
            Write(address, 0xCC);
        foreach (nint handle in held)
            ResumeThread(handle);
    }

    // ── Steps ──────────────────────────────────────────

    /// <summary>
    /// A step in course: the line it left (null: any ends it), the activation where it began (<see cref="FrameOf"/>; 0: any),
    /// and the address and stack of the last instruction, which tell a call.
    /// </summary>
    private readonly record struct Step(int Thread, StepKind Kind, SourceLine? From, ulong Frame, ulong Last, ulong LastStack);

    /// <summary>What tells a call of a function from its others: where the stack is for its caller (inside it, it may move).</summary>
    private ulong FrameOf(int thread) => Walk(thread, 2) is [_, var caller] ? caller.Stack : ulong.MaxValue;

    private Step? step;

    /// <summary>Where the user's functions begin (found when a step goes into code that is not the user's).</summary>
    private HashSet<ulong>? entries;

    private void ClearTemporary()
    {
        ulong[] all = [.. temporary];
        temporary.Clear();
        foreach (ulong address in all)
            Unpatch(address);
    }

    private void EndStep()
    {
        step = null;
        ClearTemporary();
    }

    private void Until(ulong address)
    {
        temporary.Add(address);
        Patch(address);
    }

    private SourceLine? MyLine(ulong address) => symbols.LineAt(address) is { } line && mine(line.File) ? line : null;

    private bool HasMyLines(ulong address) => symbols.LinesOf(address).Any(l => mine(l.Line.File));

    public void Go()
    {
        NeedsStop();
        resume = true;
    }

    public void StepFrom(int thread, StepKind kind)
    {
        NeedsStop();
        if (!threads.ContainsKey(thread))
            throw new InvalidOperationException("the thread ended");
        EndStep();
        ulong code = Register(thread, ThreadContext.Rip), stack = Register(thread, ThreadContext.Rsp);
        if (kind == StepKind.Out || MyLine(code) is not { } line)
            Leave(thread, kind);
        else
        {
            step = new Step(thread, kind, line, FrameOf(thread), code, stack);
            Trap(thread);
        }
        resume = true;
    }

    /// <summary>On to the nearest caller in the user's code (without one the program just goes on).</summary>
    private void Leave(int thread, StepKind kind)
    {
        var stack = Walk(thread);
        if (stack is [{ Function: "RaiseException" }, ..])
        {
            // Nothing returns from a throw: on to the function of the user's that catches it.
            int from = stack.FindIndex(f => MyLine(f.At) is not null);
            if (from < 0 || from + 1 >= stack.Count)
                return;
            step = new Step(thread, kind, null, stack[from + 1].Stack, 0, 0);
            foreach (var frame in stack.Skip(from).Where(f => MyLine(f.At) is not null))
            {
                foreach (var (address, _) in symbols.LinesOf(frame.At).ToList())
                    Until(address);
            }
            return;
        }
        for (int f = 1; f < stack.Count; f++)
        {
            if (MyLine(stack[f].At) is null)
                continue;
            step = new Step(thread, kind, null, f + 1 < stack.Count ? stack[f + 1].Stack : 0, 0, 0);
            Until(stack[f].Code);
            return;
        }
    }

    private void Stepped(Step current, bool landed = false)
    {
        ulong code = Register(current.Thread, ThreadContext.Rip), stack = Register(current.Thread, ThreadContext.Rsp);
        ulong back;
        // Right after a call the stack has its return address.
        if (!landed && stack == current.LastStack - 8 && Read(stack, &back, 8) && back > current.Last && back <= current.Last + 15)
        {
            if (current.Kind == StepKind.Into && HasMyLines(code))
            {
                step = current with { From = null, Frame = 0, Last = code, LastStack = stack };
                Until(symbols.Entry(code));
                return;
            }
            // Over it: to its return or, if it throws, to wherever this function goes on.
            step = current with { Last = back, LastStack = stack + 8 };
            Until(back);
            if (current.Kind == StepKind.Into)
            {
                foreach (ulong entry in entries ??= [.. symbols.Entries(mine)])
                    Until(entry);
            }
            if (current.Frame != 0)
            {
                foreach (var (address, _) in symbols.LinesOf(current.Last).ToList())
                    Until(address);
            }
            return;
        }
        byte last = 0;
        bool returned = !landed && current.Frame != 0 && Read(current.Last, &last, 1) && last == 0xC3;
        if (MyLine(code) is { } line)
        {
            if (returned || line != current.From)
            {
                EndStep();
                Stop(StopReason.Step, current.Thread, null);
                return;
            }
        }
        else if (returned && !HasMyLines(code))
        {
            EndStep();
            Leave(current.Thread, current.Kind);
            return;
        }
        step = current with { Last = code, LastStack = stack };
        Trap(current.Thread);
    }

    // ── Registers, memory, the stack ───────────────────

    private readonly Dictionary<int, List<StackFrame>> frames = [];

    public int MainThread => mainThread;

    public List<int> Threads() => [.. threads.Keys.Order()];

    public List<StackFrame> Stack(int thread)
    {
        NeedsStop();
        if (!frames.TryGetValue(thread, out var found))
            frames[thread] = found = Walk(thread);
        return found;
    }

    private List<StackFrame> Walk(int thread, int most = 256)
    {
        var found = new List<StackFrame>();
        if (!threads.TryGetValue(thread, out nint handle))
            return found;
        WithContext(handle, context =>
        {
            foreach (var (code, @base, stack) in symbols.Walk(handle, (byte*)context, most))
            {
                // A caller goes on at the address after its call.
                ulong at = found.Count == 0 ? code : code - 1;
                var function = symbols.FunctionAt(at);
                found.Add(new StackFrame(function?.Name ?? $"0x{code:x}", function is { Size: > 0 }, symbols.LineAt(at), code, at, @base, stack));
            }
            return false;
        });
        return found;
    }

    /// <summary>The locals of a frame: their names, addresses and types.</summary>
    public List<(string Name, ulong Address, TypeId Type)> Locals(StackFrame frame)
    {
        NeedsStop();
        return [.. symbols.LocalsAt(frame.At).Select(l => (l.Name, (ulong)((long)(l.FromStack ? frame.Stack : frame.Base) + l.Offset), l.Type))];
    }

    private bool Read(ulong address, void* into, int count) => ReadProcessMemory(process, address, into, (nuint)count, out nuint read) && (int)read == count;

    /// <summary>The program's memory, or null when it has none there.</summary>
    public byte[]? Read(ulong address, int count)
    {
        var bytes = new byte[count];
        fixed (byte* at = bytes)
            return count == 0 || Read(address, at, count) ? bytes : null;
    }

    private void Write(ulong address, byte value)
    {
        uint before;
        VirtualProtectEx(process, address, 1, 0x40, &before);
        WriteProcessMemory(process, address, &value, 1, out _);
        VirtualProtectEx(process, address, 1, before, &before);
        FlushInstructionCache(process, address, 1);
    }

    /// <summary>Reads a thread's registers; when <paramref name="use"/> says so, writes them back.</summary>
    private static void WithContext(nint thread, Func<nint, bool> use)
    {
        byte* memory = (byte*)NativeMemory.AlignedAlloc(ThreadContext.Size, 16);
        try
        {
            new Span<byte>(memory, ThreadContext.Size).Clear();
            *(uint*)(memory + ThreadContext.Flags) = 0x10000B; // control, integer, floating point
            if (GetThreadContext(thread, memory) && use((nint)memory))
                SetThreadContext(thread, memory);
        }
        finally
        {
            NativeMemory.AlignedFree(memory);
        }
    }

    private ulong Register(int thread, int which)
    {
        ulong value = 0;
        if (threads.TryGetValue(thread, out nint handle))
        {
            WithContext(handle, context =>
            {
                value = *(ulong*)((byte*)context + which);
                return false;
            });
        }
        return value;
    }

    private void Move(int thread, ulong code)
    {
        if (threads.TryGetValue(thread, out nint handle))
        {
            WithContext(handle, context =>
            {
                *(ulong*)((byte*)context + ThreadContext.Rip) = code;
                return true;
            });
        }
    }

    /// <summary>The thread stops again after one instruction.</summary>
    private void Trap(int thread)
    {
        if (threads.TryGetValue(thread, out nint handle))
        {
            WithContext(handle, context =>
            {
                *(uint*)((byte*)context + ThreadContext.EFlags) |= 0x100;
                return true;
            });
        }
    }

    public void Pause()
    {
        if (stopped)
            return;
        pausing = true;
        DebugBreakProcess(process);
    }

    /// <summary>Ends the program, running or not.</summary>
    public void Kill()
    {
        TerminateProcess(process, 1);
        resume = true;
    }

    [DllImport("kernel32")] private static extern bool WaitForDebugEvent(byte* data, uint milliseconds);
    [DllImport("kernel32")] private static extern bool ContinueDebugEvent(int process, int thread, uint answer);
    [DllImport("kernel32")] private static extern bool DebugBreakProcess(nint process);
    [DllImport("kernel32")] private static extern bool TerminateProcess(nint process, uint code);
    [DllImport("kernel32")] private static extern bool ReadProcessMemory(nint process, ulong address, void* into, nuint count, out nuint read);
    [DllImport("kernel32")] private static extern bool WriteProcessMemory(nint process, ulong address, void* from, nuint count, out nuint written);
    [DllImport("kernel32")] private static extern bool VirtualProtectEx(nint process, ulong address, nuint count, uint protection, uint* before);
    [DllImport("kernel32")] private static extern bool FlushInstructionCache(nint process, ulong address, nuint count);
    [DllImport("kernel32")] private static extern bool GetThreadContext(nint thread, byte* context);
    [DllImport("kernel32")] private static extern bool SetThreadContext(nint thread, byte* context);
    [DllImport("kernel32")] private static extern uint SuspendThread(nint thread);
    [DllImport("kernel32")] private static extern uint ResumeThread(nint thread);
    [DllImport("kernel32")] private static extern bool CloseHandle(nint handle);
}
