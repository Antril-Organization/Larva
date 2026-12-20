using LLVMSharp.Interop;
using Larva.IR;
using Larva.IR.Lowering;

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
        private const uint StructureTag = 0x13; // DW_TAG_structure_type

        private readonly LLVMModuleRef module;
        private readonly LLVMContextRef context;
        private readonly LLVMOpaqueDIBuilder* builder;
        private readonly LLVMOpaqueMetadata* signature;
        private readonly LLVMOpaqueMetadata* expression;
        private readonly Dictionary<string, nint> files = [];
        private readonly DebugTypes described;
        private readonly Dictionary<int, nint> types = [];
        private LLVMOpaqueMetadata* subprogram;
        private LLVMOpaqueMetadata* file;

        public DebugInfo(LLVMModuleRef module, IrModule program, bool codeView)
        {
            described = new DebugTypes(program);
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

        /// <summary>What is built from here on is of no line, until <see cref="Show"/> takes what this gives.</summary>
        public nint Hide(LLVMBuilderRef b)
        {
            nint before = (nint)LLVM.GetCurrentDebugLocation2(b);
            At(null, b);
            return before;
        }

        public void Show(nint before, LLVMBuilderRef b)
        {
            if (subprogram is not null)
                LLVM.SetCurrentDebugLocation2(b, (LLVMOpaqueMetadata*)before);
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

        private LLVMOpaqueMetadata* Type(IrType type) => described.Of(type) is >= 0 and var index ? Type(index) : null;

        private LLVMOpaqueMetadata* Type(int index)
        {
            if (types.TryGetValue(index, out nint found))
                return (LLVMOpaqueMetadata*)found;
            LLVMOpaqueMetadata* made;
            switch (described.All[index])
            {
                case DebugPrimitive { Type: var primitive }:
                    uint encoding = primitive.Kind == Primitive.Bool ? Boolean : !primitive.IsInteger ? Float : primitive.IsSigned ? Signed : Unsigned;
                    made = LLVM.DIBuilderCreateBasicType(builder, Text(primitive.ToString(), out nuint n), n,
                        (ulong)(primitive.Kind == Primitive.Bool ? 8 : primitive.BitWidth ?? 64), encoding, LLVMDIFlags.LLVMDIFlagZero);
                    break;
                case DebugPointer pointer:
                    made = LLVM.DIBuilderCreatePointerType(builder, pointer.Target < 0 ? null : Type(pointer.Target), 64, 0, 0, null, 0);
                    // Made meanwhile by a struct that holds one.
                    if (types.TryGetValue(index, out found))
                        return (LLVMOpaqueMetadata*)found;
                    break;
                case DebugArray array:
                    var range = LLVM.DIBuilderGetOrCreateSubrange(builder, 0, array.Count);
                    made = LLVM.DIBuilderCreateArrayType(builder, (ulong)array.Size * 8, 0, Type(array.Element), &range, 1);
                    break;
                case DebugStruct named:
                    // Declared first: what it holds may hold it.
                    made = LLVM.DIBuilderCreateReplaceableCompositeType(builder, StructureTag, Text(named.Name, out nuint t), t, File(""), File(""), 0, 0, 0, 0,
                        LLVMDIFlags.LLVMDIFlagZero, null, 0);
                    types[index] = (nint)made;
                    var members = new LLVMOpaqueMetadata*[named.Members.Count];
                    for (int m = 0; m < members.Length; m++)
                    {
                        var (name, offset, type) = named.Members[m];
                        members[m] = LLVM.DIBuilderCreateMemberType(builder, File(""), Text(name, out nuint length), length, File(""), 0, SizeOf(type) * 8, 0, (ulong)offset * 8,
                            LLVMDIFlags.LLVMDIFlagZero, Type(type));
                    }
                    LLVMOpaqueMetadata* whole;
                    fixed (LLVMOpaqueMetadata** first = members)
                    {
                        whole = LLVM.DIBuilderCreateStructType(builder, File(""), Text(named.Name, out t), t, File(""), 0, (ulong)named.Size * 8, 0,
                            LLVMDIFlags.LLVMDIFlagZero, null, first, (uint)members.Length, 0, null, null, 0);
                    }
                    LLVM.MetadataReplaceAllUsesWith(made, whole);
                    made = whole;
                    break;
                default:
                    return null;
            }
            types[index] = (nint)made;
            return made;
        }

        private ulong SizeOf(int type) => described.All[type] switch
        {
            DebugPrimitive { Type: var primitive } => (ulong)(primitive.Kind == Primitive.Bool ? 1 : (primitive.BitWidth ?? 64) / 8),
            DebugArray array => (ulong)array.Size,
            DebugStruct named => (ulong)named.Size,
            _ => 8,
        };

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
