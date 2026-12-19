using System.Text;
using Larva.IR;
using Larva.IR.Linking;
using Larva.IR.Lowering;
using Larva.IR.Text;
using Larva.Llvm;
using Larva.Native;
using Larva.X64;

namespace Larva.Driver
{
    /// <summary>
    /// Programs that load code at run time, and that code. Both run on <see cref="Toolchain.RuntimeDll"/> (one heap, one
    /// collector) and are lowered for an open world (<c>LoweringOptions.OpenWorld</c>):
    /// <list type="bullet">
    /// <item>the program (<see cref="BuildProgram"/>) numbers its types and classes as always and publishes the ids at
    /// start (<c>ids.publish</c>, by portable name), and exports the slot of each static of its libraries' types
    /// (<c>GlobalDef.Shared</c>);</item>
    /// <item>a plugin (<see cref="BuildPlugin"/>, a DLL) reads every <c>typeid</c> and <c>classid</c> from a slot
    /// (<see cref="IdSlots"/>), which its start (<c>larva_plugin_start</c>) fills from the program's ids by name
    /// (<c>ids.resolve</c>: new ids for what only the plugin has); before it starts, the runtime sets the slots of the
    /// statics it shares to the program's cells; then it runs its own types' static constructors and hands the program its
    /// assembly (<c>$Plugin.Main</c>).</item>
    /// </list>
    /// Both carry the identity of the runtime and library they were built for (<see cref="Identity"/>): a plugin built
    /// for another is refused.
    /// </summary>
    public static class OpenWorldBuilder
    {
        public const string PluginStart = "larva_plugin_start";

        /// <summary>What a program and its plugins must have been built with alike: the library, the GC, this Larva's formats.</summary>
        public static string Identity(byte[] coreLibrary, int formatVersion, GcConfig gc)
        {
            var hash = System.Security.Cryptography.SHA256.HashData(coreLibrary);
            return $"larva {formatVersion} core {Convert.ToHexString(hash)[..16]} gc {gc.Mode}";
        }

        /// <summary>The program: <paramref name="linked"/> with an entry, built to load plugins.</summary>
        public static (bool Success, string Message) BuildProgram(LinkResult linked, string output, string identity, ExecutableOptions? options = null)
        {
            options ??= new ExecutableOptions();
            if (!OperatingSystem.IsWindows())
                return (false, "a program that loads plugins (Assembly.Load) is built for Windows only yet");
            var toolchain = Toolchain.Find();
            if (toolchain is null)
                return (false, Toolchain.Missing);
            var module = linked.Merged!;
            // Before the entry: every shared static made (so plugins find its cell) and the ids published. The table is
            // known once the program is monomorphized: its data is filled in then.
            int table = module.Data.Length;
            var data = module.Data.Append(new StaticData(IrType.U8, [])).ToArray();
            var publish = new FunctionBuilder("$ids.publish", IrType.Unit);
            int unit = publish.Local(IrType.Unit, "unit", mutable: true);
            int text = publish.Local(new StaticData(IrType.U8, []).ReferenceType, "table");
            for (int g = 0; g < module.Globals.Length; g++)
            {
                if (module.Globals[g].Shared is null)
                    continue;
                int value = publish.Local(module.Globals[g].Type, null, mutable: true);
                publish.Assign(new Place(value), Rvalue.ReadGlobal(g));
            }
            publish.Assign(new Place(text), Rvalue.Static(table))
                .Assign(new Place(unit), new IntrinsicRvalue("ids.publish", [Operand.Copy(new Place(text))]));
            publish.Return();
            int init = module.Functions.Length;
            module = module with { Functions = [.. module.Functions, publish.Build()], Data = data };
            LinkResult program;
            try
            {
                program = ExecutableEntry.AddWrappers(linked with { Merged = module, Roots = new HashSet<int>(linked.Roots) { init } }, init, options.Compilation.Gc);
            }
            catch (InvalidOperationException e)
            {
                return (false, e.Message);
            }
            var ids = new IdSlots { Publish = true };
            var concrete = Monomorphizer.Run(program.Merged!, GenericsMode.Specialize, program.Roots, ids);
            var lines = new StringBuilder("# ").Append(identity).Append('\n');
            foreach (var (kind, type, value) in ids.Published)
            {
                if (Portable(type, program.Merged!) is { } name)
                    lines.Append((int)kind).Append(' ').Append(value).Append(' ').Append(name).Append('\n');
            }
            AppendInitials(lines, concrete);
            var bytes = Encoding.UTF8.GetBytes(lines.ToString());
            var filled = concrete.Data.ToArray();
            filled[table] = new StaticData(IrType.U8, [.. bytes.Select(b => (System.Numerics.BigInteger)b)]);
            concrete = concrete with { Data = filled };
            var exports = SharedSymbols(concrete, all: true).ToList();
            return Build(toolchain, concrete, output, options, exports, library: false, linked.Entry);
        }

        /// <summary>A plugin: <paramref name="linked"/> (the plugin's code with what it uses), whose <c>$Plugin.Main</c> hands over its assembly.</summary>
        public static (bool Success, string Message) BuildPlugin(LinkResult linked, string output, string identity, ExecutableOptions? options = null)
        {
            options ??= new ExecutableOptions();
            if (!OperatingSystem.IsWindows())
                return (false, "plugins (Assembly.Load) are built for Windows only yet");
            var toolchain = Toolchain.Find();
            if (toolchain is null)
                return (false, Toolchain.Missing);
            var module = linked.Merged!;
            int main = Array.FindIndex(module.Functions, f => f.Name.EndsWith("$Plugin.Main", StringComparison.Ordinal));
            if (main < 0)
                return (false, "the plugin has no $Plugin.Main (it was not lowered as a plugin)");
            int staticInit = Array.FindIndex(module.Functions, f => f.Name.EndsWith("$StaticInit", StringComparison.Ordinal) && !f.IsDeclaration);
            var roots = new HashSet<int>(linked.Roots) { main };
            if (staticInit >= 0)
                roots.Add(staticInit);
            var slots = new IdSlots();
            var concrete = Monomorphizer.Run(module, GenericsMode.Specialize, roots, slots);
            string mainName = module.Functions[main].Name;
            string? initName = staticInit >= 0 ? module.Functions[staticInit].Name : null;

            // The manifest: a line per slot (`slot kind name`, a class's with `|base`), after the lines of the bases a
            // class of the plugin derives from (slot -1: only their ids are made), so each new class finds its base.
            var lines = new StringBuilder("# ").Append(identity).Append('\n');
            var described = new HashSet<string>(StringComparer.Ordinal);
            void Class(int structId)
            {
                var def = module.Structs[structId];
                if (def.Base is { } baseType)
                    Class(baseType.Id);
                string? name = Portable(new StructType(structId), module);
                if (name is not null && described.Add(name))
                {
                    lines.Append("-1 1 ").Append(name);
                    if (def.Base is { } b && Portable(new StructType(b.Id), module) is { } baseName)
                        lines.Append('|').Append(baseName);
                    lines.Append('\n');
                }
            }
            for (int k = 0; k < slots.Entries.Count; k++)
            {
                var (kind, type, _) = slots.Entries[k];
                string name = Portable(type, module) ?? $"$unnamed.{k}";
                if (kind != IdKind.Type && type is StructType st)
                {
                    Class(st.Id);
                    if (module.Structs[st.Id].Base is { } b && Portable(new StructType(b.Id), module) is { } baseName)
                        name += "|" + baseName;
                }
                lines.Append(k).Append(' ').Append((int)kind).Append(' ').Append(name).Append('\n');
            }
            AppendInitials(lines, concrete);
            int manifest = concrete.Data.Length;
            var bytes = Encoding.UTF8.GetBytes(lines.ToString());
            concrete = concrete with { Data = [.. concrete.Data, new StaticData(IrType.U8, [.. bytes.Select(b => (System.Numerics.BigInteger)b)])] };

            // larva_plugin_start(): the ids, then the plugin's static constructors, then its assembly to the program.
            var f = new FunctionBuilder(PluginStart, IrType.I64) { Linkage = Linkage.Export };
            int unit = f.Local(IrType.Unit, "unit", mutable: true);
            int text = f.Local(new StaticData(IrType.U8, []).ReferenceType, "manifest");
            int array = f.Local(IrType.Box(IrType.ArrayOf(IrType.I32)), "ids", mutable: true);
            int view = f.Local(IrType.RefMut(IrType.ArrayOf(IrType.I32)), "view");
            int code = f.Local(IrType.I64, "code", mutable: true);
            int failed = f.Local(IrType.Bool, "failed", mutable: true);
            int index = f.Local(IrType.U64, "index", mutable: true);
            f.Assign(new Place(text), Rvalue.Static(manifest))
                .Assign(new Place(array), Rvalue.NewArray(AllocKind.Box, IrType.I32, Operand.Int(slots.Entries.Count, IrType.U64)))
                .Assign(new Place(view), Rvalue.RefMut(new Place(array).Deref()))
                .Assign(new Place(code), new IntrinsicRvalue("ids.resolve", [Operand.Copy(new Place(text)), Operand.Move(new Place(view))]))
                .Assign(new Place(failed), Rvalue.Binary(BinaryOp.Ne, Operand.Copy(new Place(code)), Operand.Int(0, IrType.I64)));
            int bad = f.NewBlock(), good = f.NewBlock();
            f.If(Operand.Copy(new Place(failed)), bad, good);
            f.At(bad).Assign(FunctionBuilder.ReturnPlace, Rvalue.Use(Operand.Copy(new Place(code))));
            f.Return();
            f.At(good);
            for (int k = 0; k < slots.Entries.Count; k++)
            {
                f.Assign(new Place(index), Rvalue.Use(Operand.Int(k, IrType.U64)));
                f.StoreGlobal(slots.Entries[k].Global, Operand.Copy(new Place(array).Deref().Index(index)));
            }
            foreach (string name in new[] { initName, mainName }.OfType<string>())
            {
                int called = Array.FindIndex(concrete.Functions, x => x.Name == name);
                if (called < 0)
                    continue;
                int next = f.NewBlock();
                f.Call(called, [], new Place(unit), next);
                f.At(next);
            }
            f.Assign(FunctionBuilder.ReturnPlace, Rvalue.Use(Operand.Int(0, IrType.I64)));
            f.Return();
            concrete = concrete with { Functions = [.. concrete.Functions, f.Build()] };
            var exports = SharedSymbols(concrete, all: false).Append(PluginStart).ToList();
            return Build(toolchain, concrete, output, options, exports, library: true, null);
        }

        /// <summary>
        /// A type's portable name: as the IR prints it, without the module of its structs (each image is its own module),
        /// so the program and its plugins name the same type alike. Null for what has none (functions, inline buffers).
        /// </summary>
        internal static string? Portable(IrType type, IrModule module)
        {
            try
            {
                string text = TypeNames.Format(type, module);
                return System.Text.RegularExpressions.Regex.Replace(text, @"[^\s<>,&*?\[\]]+::", "");
            }
            catch (NotSupportedException)
            {
                return null;
            }
        }

        /// <summary>
        /// A line <c>= SYMBOL BYTES</c> for each shared static with an initial constant: its cell lives on the heap (its
        /// slot only holds the address), so the runtime sets it from the table: the program's when it publishes its ids,
        /// a plugin's when the program has no such static. Bytes in hexadecimal, little end first.
        /// </summary>
        private static void AppendInitials(StringBuilder lines, IrModule concrete)
        {
            foreach (var global in concrete.Globals)
            {
                if (global.Shared is not { } shared || global.Initial is not { } initial || Layouts.Of(global.Type, concrete) is not { } layout)
                    continue;
                var bytes = new byte[layout.Size];
                var value = initial.Sign < 0 ? initial + (System.Numerics.BigInteger.One << (bytes.Length * 8)) : initial;
                var raw = value.ToByteArray(isUnsigned: true, isBigEndian: false);
                raw.AsSpan(0, Math.Min(raw.Length, bytes.Length)).CopyTo(bytes);
                lines.Append("= ").Append(GlobalDef.SharedSymbol(shared, layout.Size)).Append(' ').Append(Convert.ToHexString(bytes)).Append('\n');
            }
        }

        /// <summary>The exported slots of the shared statics: every one (the program), or those the code uses (a plugin).</summary>
        private static IEnumerable<string> SharedSymbols(IrModule concrete, bool all)
        {
            var used = all ? null : UsedGlobals(concrete);
            for (int g = 0; g < concrete.Globals.Length; g++)
            {
                var global = concrete.Globals[g];
                if (global.Shared is { } shared && (used is null || used.Contains(g)) && Layouts.Of(global.Type, concrete) is { } layout)
                    yield return GlobalDef.SharedSymbol(shared, layout.Size);
            }
        }

        private static HashSet<int> UsedGlobals(IrModule module)
        {
            var used = new HashSet<int>();
            foreach (var function in module.Functions)
            {
                foreach (var block in function.Blocks)
                {
                    foreach (var statement in block.Statements)
                    {
                        if (statement is AssignStatement { Value: GlobalRvalue read })
                            used.Add(read.Global);
                        else if (statement is StoreGlobalStatement store)
                            used.Add(store.Global);
                    }
                }
            }
            return used;
        }

        private static (bool Success, string Message) Build(Toolchain toolchain, IrModule concrete, string output, ExecutableOptions options,
            IReadOnlyList<string> exports, bool library, string? entry)
        {
            string work = Path.Combine(Path.GetTempPath(), $"larva-open-{Guid.NewGuid():N}");
            Directory.CreateDirectory(work);
            try
            {
                var (runtimeOk, runtimeLog) = toolchain.BuildRuntime(work);
                if (!runtimeOk)
                    return (false, $"building the runtime failed\n{runtimeLog}");
                string obj = Path.Combine(work, library ? "plugin.obj" : "program.obj");
                if (options.Backend == Backend.X64)
                {
                    var direct = X64Backend.CompileConcrete(concrete, new X64Options
                    {
                        Compilation = options.Compilation,
                        BoundsCheckElimination = options.BoundsCheckElimination,
                        SymbolPrefix = ExecutableBuilder.SymbolPrefix,
                        Debug = options.Debug && !library,
                    });
                    if (!direct.Success)
                        return (false, direct.ToString());
                    direct.Program!.EmitObject(obj);
                }
                else
                {
                    var compiled = LlvmBackend.CompileConcrete(concrete, new LlvmOptions
                    {
                        Compilation = options.Compilation,
                        OptimizationLevel = options.OptimizationLevel,
                        BoundsCheckElimination = options.BoundsCheckElimination,
                        Polly = options.Polly,
                        Cpu = options.Cpu,
                        SymbolPrefix = ExecutableBuilder.SymbolPrefix,
                        PreciseStackRoots = false,
                        Debug = options.Debug && !library,
                    }, library ? "plugin" : "program");
                    if (!compiled.Success)
                        return (false, compiled.ToString());
                    using var llvm = compiled.Program!;
                    // LARVA_DUMP=folder: the optimized LLVM IR, as an executable's build writes it.
                    if (Environment.GetEnvironmentVariable("LARVA_DUMP") is { Length: > 0 } dump)
                    {
                        Directory.CreateDirectory(dump);
                        File.WriteAllText(Path.Combine(dump, Path.GetFileNameWithoutExtension(output) + ".ll"), llvm.IrText);
                    }
                    llvm.EmitObject(obj);
                }
                string runtimeLibrary = Path.Combine(work, "larva_rt.lib");
                var (ok, log) = library
                    ? toolchain.LinkLibrary([obj], output, exports, runtimeLibrary, [])
                    : toolchain.LinkProgram([obj], output, runtimeLibrary, [], exports, options.Debug);
                if (!ok)
                    return (false, $"linking failed\n{log}");
                string folder = Path.GetDirectoryName(Path.GetFullPath(output))!;
                File.Copy(Path.Combine(work, Toolchain.RuntimeDll), Path.Combine(folder, Toolchain.RuntimeDll), overwrite: true);
                string backend = options.Backend == Backend.X64 ? "x64 back end" : $"llvm back end, O{options.OptimizationLevel}";
                return (true, library ? $"{output} ({backend}, a plugin; runs on {Toolchain.RuntimeDll})" : $"{output} ({backend}, entry {entry}; loads plugins, runs on {Toolchain.RuntimeDll})");
            }
            finally
            {
                try { Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }
}
