using LLVMSharp.Interop;
using Larva.IR;

namespace Larva.Llvm
{
    /// <summary>
    /// What a debugger reads, in LLVM's form (DWARF in the objects of Linux and macOS, CodeView in those of Windows): the
    /// source line of each instruction and the named locals of each function the frontend gave places for.
    /// </summary>
    internal sealed unsafe class DebugInfo
    {
        private const uint LanguageC = 11; // LLVMDWARFSourceLanguageC99: its expressions are read by every debugger
        private const uint Address = 1, Boolean = 2, Float = 4, Signed = 5, Unsigned = 7; // DW_ATE_*

        private readonly LLVMModuleRef module;
        private readonly LLVMContextRef context;
        private readonly LLVMOpaqueDIBuilder* builder;
        private readonly LLVMOpaqueMetadata* signature;
        private readonly LLVMOpaqueMetadata* expression;
        private readonly Dictionary<string, nint> files = [];
        private readonly Dictionary<Primitive, nint> types = [];
        private nint pointer;
        private LLVMOpaqueMetadata* subprogram;
        private LLVMOpaqueMetadata* file;

        public DebugInfo(LLVMModuleRef module, bool codeView)
        {
            this.module = module;
            context = module.Context;
            builder = LLVM.CreateDIBuilder(module);
            LLVM.DIBuilderCreateCompileUnit(builder, (LLVMDWARFSourceLanguage)LanguageC, File(""), Text("Larva", out nuint length), length, 0, null, 0, 0, null, 0,
                LLVMDWARFEmissionKind.LLVMDWARFEmissionFull, 0, 0, 0, null, 0, null, 0);
            signature = LLVM.DIBuilderCreateSubroutineType(builder, File(""), null, 0, LLVMDIFlags.LLVMDIFlagZero);
            expression = LLVM.DIBuilderCreateExpression(builder, null, 0);
            Flag("Debug Info Version", LLVM.DebugMetadataVersion());
            if (codeView)
                Flag("CodeView", 1);
            else
                Flag("Dwarf Version", 4);
        }

        private void Flag(string name, uint value) =>
            LLVM.AddModuleFlag(module, LLVMModuleFlagBehavior.LLVMModuleFlagBehaviorWarning, Text(name, out nuint length), length,
                LLVM.ValueAsMetadata(LLVM.ConstInt(context.Int32Type, value, 0)));

        // The texts live as long as the module is being made: LLVM copies each one.
        private readonly List<MarshaledString> texts = [];

        private sbyte* Text(string text, out nuint length)
        {
            var marshaled = new MarshaledString(text.AsSpan());
            texts.Add(marshaled);
            length = (nuint)marshaled.Length;
            return marshaled.Value;
        }

        private LLVMOpaqueMetadata* File(string path)
        {
            if (!files.TryGetValue(path, out nint found))
            {
                string name = path.Length == 0 ? "larva" : Path.GetFileName(path);
                // Apple's linker leaves out the debug information of an object that does not say its folder.
                string folder = path.Length == 0 ? Directory.GetCurrentDirectory() : Path.GetDirectoryName(Path.GetFullPath(path)) ?? "";
                files[path] = found = (nint)LLVM.DIBuilderCreateFile(builder, Text(name, out nuint n), n, Text(folder, out nuint d), d);
            }
            return (LLVMOpaqueMetadata*)found;
        }

        /// <summary>Starts a function: until <see cref="End"/> what is built belongs to it, to no line at first. False when none of its places is known.</summary>
        public bool Begin(IrFunction function, LLVMValueRef fn, LLVMBuilderRef b)
        {
            subprogram = null;
            if (function.Positions is not { Count: > 0 } positions)
                return false;
            var first = positions.OrderBy(p => p.Key).First().Value;
            file = File(first.File);
            string symbol = fn.Name;
            subprogram = LLVM.DIBuilderCreateFunction(builder, file, Text(function.Name, out nuint n), n, Text(symbol, out nuint s), s, file, (uint)first.Line,
                signature, 0, 1, (uint)first.Line, LLVMDIFlags.LLVMDIFlagZero, 0);
            LLVM.SetSubprogram(fn, subprogram);
            At(null, b);
            return true;
        }

        /// <summary>What is built from here on comes from <paramref name="position"/> (null: from no line).</summary>
        public void At(SourcePosition? position, LLVMBuilderRef b)
        {
            if (subprogram is null)
                return;
            var scope = subprogram;
            // Code of another file than its function's (a part of a type written elsewhere).
            if (position is { } other && File(other.File) is var its && its != file)
                scope = LLVM.DIBuilderCreateLexicalBlockFile(builder, subprogram, its, 0);
            LLVM.SetCurrentDebugLocation2(b, LLVM.DIBuilderCreateDebugLocation(context, (uint)(position?.Line ?? 0), (uint)(position?.Column ?? 0), scope, null));
        }

        /// <summary>Says where the named locals are.</summary>
        public void Locals(IrFunction function, LLVMValueRef[] slots, LLVMBasicBlockRef entry)
        {
            if (subprogram is null)
                return;
            var location = LLVM.DIBuilderCreateDebugLocation(context, 0, 0, subprogram, null);
            for (int l = 1; l < function.Locals.Length; l++)
            {
                var local = function.Locals[l];
                if (!local.IsNamed || Type(local.Type) is var type && type is null)
                    continue;
                var name = Text(local.Name!, out nuint length);
                var variable = function.IsArgument(l)
                    ? LLVM.DIBuilderCreateParameterVariable(builder, subprogram, name, length, (uint)l, file, 0, type, 1, LLVMDIFlags.LLVMDIFlagZero)
                    : LLVM.DIBuilderCreateAutoVariable(builder, subprogram, name, length, file, 0, type, 1, LLVMDIFlags.LLVMDIFlagZero, 0);
                LLVM.DIBuilderInsertDeclareRecordAtEnd(builder, slots[l], variable, expression, location, entry);
            }
        }

        private LLVMOpaqueMetadata* Type(IrType type)
        {
            if (type is ReferenceType or GcType or BoxType or PointerType or FunctionType or OptionalType)
            {
                if (pointer == 0)
                    pointer = (nint)LLVM.DIBuilderCreatePointerType(builder, null, 64, 0, 0, null, 0);
                return (LLVMOpaqueMetadata*)pointer;
            }
            if (type is not PrimitiveType { Kind: not Primitive.Unit } primitive)
                return null;
            if (!types.TryGetValue(primitive.Kind, out nint found))
            {
                uint encoding = primitive.Kind == Primitive.Bool ? Boolean : !primitive.IsInteger ? Float : primitive.IsSigned ? Signed : Unsigned;
                types[primitive.Kind] = found = (nint)LLVM.DIBuilderCreateBasicType(builder, Text(primitive.ToString(), out nuint n), n,
                    (ulong)(primitive.Kind == Primitive.Bool ? 8 : primitive.BitWidth ?? 64), encoding, LLVMDIFlags.LLVMDIFlagZero);
            }
            return (LLVMOpaqueMetadata*)found;
        }

        /// <summary>The function is done.</summary>
        public void End(LLVMBuilderRef b)
        {
            LLVM.SetCurrentDebugLocation2(b, null);
            subprogram = null;
        }

        /// <summary>
        /// The module is done. A helper made while a function was being written has no source: its instructions say none (they
        /// would name the function's), and a call without a place in one that has them gets its function's, as LLVM asks.
        /// </summary>
        public void Finish()
        {
            for (var fn = LLVM.GetFirstFunction(module); fn != null; fn = LLVM.GetNextFunction(fn))
            {
                var owner = LLVM.GetSubprogram(fn);
                for (var block = LLVM.GetFirstBasicBlock(fn); block != null; block = LLVM.GetNextBasicBlock(block))
                {
                    for (var instruction = LLVM.GetFirstInstruction(block); instruction != null; instruction = LLVM.GetNextInstruction(instruction))
                    {
                        if (owner is null)
                            LLVM.InstructionSetDebugLoc(instruction, null);
                        else if (LLVM.InstructionGetDebugLoc(instruction) is null && (LLVM.IsACallInst(instruction) != null || LLVM.IsAInvokeInst(instruction) != null))
                            LLVM.InstructionSetDebugLoc(instruction, LLVM.DIBuilderCreateDebugLocation(context, 0, 0, owner, null));
                    }
                }
            }
            LLVM.DIBuilderFinalize(builder);
            LLVM.DisposeDIBuilder(builder);
            foreach (var text in texts)
                text.Dispose();
            texts.Clear();
        }
    }
}
