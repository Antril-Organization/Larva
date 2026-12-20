using Larva.IR;
using LLVMSharp.Interop;

namespace Larva.Llvm
{
    /// <summary>
    /// Code for a program of some size on several threads. The program's functions are shared out in partitions by their
    /// names, so a function stays in its partition whatever happens to the others; each thread generates LLVM IR in its own
    /// context for the whole program but with the bodies of its partition only (the other functions are declared: another
    /// object defines them), then optimizes it and writes an object file. The linker puts the objects together.
    /// <para>
    /// The pieces fit because every Larva function is already a symbol other objects can call; Larva globals become
    /// link-once (each object defines the ones it uses, the linker keeps one); constant data and the helpers code
    /// generation writes (exception filters, the throw function) stay private to each object. Each object has its own
    /// stack map table, and the runtime reads every table in the image.
    /// </para>
    /// <para>
    /// Inlining crosses partitions through copies: a small function another partition defines, called from this one's code
    /// (directly or through other such copies), also gets its body here as <c>available_externally</c>. LLVM may inline it
    /// and drops the copy after optimization; the one real definition stays in its owner's object (see <see cref="Copies"/>).
    /// </para>
    /// <para>
    /// The object of a partition comes from its LLVM IR and nothing else, so one whose IR is the same as before is taken from
    /// an <see cref="IObjectCache"/> instead of being optimized and written again: a change in a function costs its partition
    /// and those that have a copy of it. What the IR says is kept from depending on the rest of the program: symbols are named
    /// after what they are and never numbered, and the functions go in the order of their names.
    /// </para>
    /// </summary>
    public static class ParallelCodegen
    {
        /// <summary>
        /// Functions a partition has at least, on average. Small partitions keep every processor busy to the end and leave
        /// little to do again after a change; smaller ones than this repeat more declarations and copies than they save.
        /// </summary>
        private const int MinimumFunctions = 35;

        /// <summary>The most partitions of a program: past it, what each repeats (declarations, copies) costs more than it saves.</summary>
        private const int MostPartitions = 256;

        /// <summary>How many are made at once: <c>LARVA_LLVM_THREADS</c>, else as many as processors (16 at most).</summary>
        private static int Threads => int.TryParse(Environment.GetEnvironmentVariable("LARVA_LLVM_THREADS"), out int asked) && asked > 0
            ? asked : Math.Min(Environment.ProcessorCount, 16);

        /// <summary>
        /// How many partitions a program of <paramref name="definedFunctions"/> functions is made in, on any machine. A power
        /// of two: a program that gains a function seldom gets another number of them, which would move every function.
        /// </summary>
        public static int Partitions(int definedFunctions)
        {
            int partitions = 1;
            while (partitions < MostPartitions && partitions * 2 * MinimumFunctions <= definedFunctions)
                partitions *= 2;
            return partitions;
        }

        /// <summary>The partition of each function (-1 for declarations), from its name.</summary>
        public static int[] Assign(IrModule module, int partitions)
        {
            var owner = new int[module.Functions.Length];
            for (int f = 0; f < owner.Length; f++)
            {
                uint hash = 2166136261;
                foreach (char c in module.Functions[f].Name)
                    hash = (hash ^ c) * 16777619;
                owner[f] = module.Functions[f].IsDeclaration ? -1 : (int)((hash ^ hash >> 15) % (uint)partitions);
            }
            return owner;
        }

        /// <summary>IR size (statements and terminators) up to which a function is copied into the partitions that call it.</summary>
        public const int CopySize = 40;

        /// <summary>
        /// Whether a copy of <paramref name="function"/> can stand in other objects: small, with a body, not generic, and no
        /// exception handlers (their filters reach the frame through <c>llvm.localescape</c>, which a copy dropped after
        /// optimization would leave dangling). Functions never inlined (cold, noinline) are copied too: LLVM still learns
        /// from the body what the callers may assume (a failure path that never returns, a call that does not unwind or
        /// write memory), which is what lets their loops be simplified and vectorized.
        /// </summary>
        internal static bool Copyable(IrFunction function)
        {
            if (function.IsDeclaration || function.IsGeneric)
                return false;
            long size = 0;
            foreach (var block in function.Blocks)
            {
                if (block.Terminator is IUnwinding { Handlers.Length: > 0 })
                    return false;
                size += block.Statements.Length + 1;
                if (size > CopySize)
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Per partition, the functions it copies (see the class remarks): the copyable functions another partition owns
        /// that its own functions call directly, and, from those, the copyable ones they call in turn.
        /// </summary>
        public static HashSet<int>[] Copies(IrModule module, int[] owner, int partitions)
        {
            var copyable = new bool[module.Functions.Length];
            var callees = new int[module.Functions.Length][];
            for (int f = 0; f < module.Functions.Length; f++)
            {
                copyable[f] = Copyable(module.Functions[f]);
                callees[f] = [.. module.Functions[f].Blocks.Select(b => b.Terminator).OfType<CallTerminator>()
                    .Where(c => c.Callee is null).Select(c => c.Function).Distinct()];
            }
            var copies = new HashSet<int>[partitions];
            Parallel.For(0, partitions, p =>
            {
                var set = new HashSet<int>();
                var pending = new Stack<int>();
                for (int f = 0; f < owner.Length; f++)
                {
                    if (owner[f] == p)
                        pending.Push(f);
                }
                while (pending.Count > 0)
                {
                    foreach (int callee in callees[pending.Pop()])
                    {
                        if (owner[callee] != p && owner[callee] >= 0 && copyable[callee] && set.Add(callee))
                            pending.Push(callee);
                    }
                }
                copies[p] = set;
            });
            return copies;
        }

        /// <summary>
        /// Generates, optimizes and emits <paramref name="module"/> as one object per partition in <paramref name="directory"/>:
        /// their paths, in partition order. <paramref name="generate"/> makes a code generator for a context and a filter of
        /// the functions to define.
        /// </summary>
        internal static List<string> Emit(IrModule module, int partitions, Func<LLVMContextRef, Func<int, bool>, Func<int, bool>?, LlvmCodegen> generate,
            string triple, int optimization, string directory, string name, string? cpu = null, IObjectCache? cache = null)
        {
            var owner = Assign(module, partitions);
            // LARVA_LLVM_COPIES=0: no copies (each partition inlines only its own functions, to measure the difference).
            var copies = optimization == 0 || Environment.GetEnvironmentVariable("LARVA_LLVM_COPIES") == "0" ? null : Copies(module, owner, partitions);
            var objects = Enumerable.Range(0, partitions).Select(p => Path.Combine(directory, $"{name}.{p}.obj")).ToList();
            var failures = new Exception?[partitions];
            // The largest first: the last to end are small.
            var load = new long[partitions];
            for (int f = 0; f < owner.Length; f++)
            {
                if (owner[f] >= 0)
                    load[owner[f]] += module.Functions[f].Blocks.Sum(b => b.Statements.Length + 1L);
            }
            var largest = System.Collections.Concurrent.Partitioner.Create(Enumerable.Range(0, partitions).OrderByDescending(p => load[p]).ToList(), loadBalance: true);
            Parallel.ForEach(largest, new ParallelOptions { MaxDegreeOfParallelism = Threads }, p =>
            {
                var context = LLVMContextRef.Create();
                try
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    var copied = copies?[p];
                    var codegen = generate(context, f => owner[f] == p, copied is null ? null : copied.Contains);
                    codegen.Generate();
                    long generated = watch.ElapsedMilliseconds;
                    string? key = cache is null ? null : Key(codegen.Module, triple, optimization, cpu);
                    if (key is not null && cache!.Take(key, objects[p]))
                    {
                        codegen.Module.Dispose();
                        return;
                    }
                    using var program = new LlvmProgram(codegen.Module, triple, optimization, cpu: cpu);
                    long optimized = watch.ElapsedMilliseconds;
                    // LARVA_PARTITION_DUMP=folder: each partition's optimized LLVM IR (what crossed partitions and what was inlined).
                    if (Environment.GetEnvironmentVariable("LARVA_PARTITION_DUMP") is { Length: > 0 } dump)
                        File.WriteAllText(Path.Combine(dump, $"{name}.{p}.ll"), program.IrText);
                    program.EmitObject(objects[p]);
                    if (key is not null)
                        cache!.Keep(key, objects[p]);
                    if (PhaseTimer.Enabled)
                        Console.Error.WriteLine($"[timing]   partition {p} ({copied?.Count ?? 0} copies): generate {generated} ms, optimize {optimized - generated} ms, emit {watch.ElapsedMilliseconds - optimized} ms");
                }
                catch (Exception e) when (e is LlvmBackendException or InvalidOperationException)
                {
                    failures[p] = e;
                }
                finally
                {
                    context.Dispose();
                }
            });
            if (failures.FirstOrDefault(f => f is not null) is { } failure)
                throw failure is LlvmBackendException backend ? backend : new LlvmBackendException(failure.Message);
            return objects;
        }

        /// <summary>What an object is made from: the module before LLVM works on it, and what LLVM is asked for.</summary>
        private static unsafe string Key(LLVMModuleRef module, string triple, int optimization, string? cpu)
        {
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes($"{triple}|{optimization}|{cpu}|{(cpu == "native" ? LlvmProgram.HostProcessor() : "")}\0"));
            // What LLVM and LlvmProgram ask the environment for.
            foreach (string variable in (string[])["LARVA_LLVM_ARGS", .. LlvmBackend.IsWasm(triple) ? ["LARVA_WASM_FEATURES", "LARVA_WASM_HEAP", "LARVA_ROOT_TBAA"] : Array.Empty<string>()])
                hash.AppendData(System.Text.Encoding.UTF8.GetBytes($"{variable}={Environment.GetEnvironmentVariable(variable) ?? "(none)"}\0"));
            var bitcode = LLVM.WriteBitcodeToMemoryBuffer(module);
            hash.AppendData(new ReadOnlySpan<byte>(LLVM.GetBufferStart(bitcode), checked((int)LLVM.GetBufferSize(bitcode))));
            LLVM.DisposeMemoryBuffer(bitcode);
            return Convert.ToHexString(hash.GetHashAndReset());
        }
    }
}
