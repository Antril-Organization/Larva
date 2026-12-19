namespace Larva.IR.Lowering
{
    /// <summary>
    /// The last step of monomorphization: each enum (<see cref="PrimitiveType.Enum"/>) becomes its plain integer. Its name
    /// told instantiations apart (<c>List&lt;Color&gt;</c> is not <c>List&lt;u8&gt;</c>, nor its <c>typeof</c>); what is left
    /// to compile only needs the integer.
    /// </summary>
    internal static class EnumErasure
    {
        public static IrModule Run(IrModule module) => new(
            [.. module.Structs.Select(Struct)], [.. module.Functions.Select(Function)])
        {
            Name = module.Name,
            Domains = module.Domains,
            Data = module.Data,
            Globals = [.. module.Globals.Select(g => g with { Type = g.Type.WithoutEnums() })],
        };

        /// <summary>Its fields (its name and what it instantiates still say which enum: two instances are two structs).</summary>
        private static StructDef Struct(StructDef def) =>
            def.Fields.WithoutEnums() is var fields && ReferenceEquals(fields, def.Fields) ? def : def with { Fields = fields };

        private static IrFunction Function(IrFunction function)
        {
            if (!function.Locals.Any(l => Names(l.Type)) && !function.Blocks.Any(Names))
                return function;
            return function with
            {
                Locals = [.. function.Locals.Select(l => l with { Type = l.Type.WithoutEnums() })],
                Blocks = [.. function.Blocks.Select(Block)],
            };
        }

        private static bool Names(IrType type) => type is PrimitiveType { Enum: not null } || type is not PrimitiveType && !ReferenceEquals(type.WithoutEnums(), type);

        private static bool Names(Operand operand) => operand is ConstOperand { Type: PrimitiveType { Enum: not null } };

        /// <summary>Whether a block may name an enum that no local's type does: a constant, or a type argument.</summary>
        private static bool Names(BasicBlock block) => !block.Statements.All(s => ReferenceEquals(Statement(s), s)) || !ReferenceEquals(Terminator(block.Terminator), block.Terminator);

        private static BasicBlock Block(BasicBlock block) => block with { Statements = [.. block.Statements.Select(Statement)], Terminator = Terminator(block.Terminator) };

        private static Statement Statement(Statement statement) => statement switch
        {
            AssignStatement assign => Value(assign.Value) is var value && ReferenceEquals(value, assign.Value) ? assign : assign with { Value = value },
            StoreGlobalStatement store when Names(store.Value) => store with { Value = Read(store.Value) },
            _ => statement,
        };

        private static Operand Read(Operand operand) =>
            operand is ConstOperand { Type: PrimitiveType { Enum: not null } } constant ? new ConstOperand(constant.Bits, constant.Type.WithoutEnums()) : operand;

        private static Operand[] Read(Operand[] operands) => operands.Any(Names) ? [.. operands.Select(Read)] : operands;

        private static Terminator Terminator(Terminator terminator) => terminator switch
        {
            IfTerminator branch when Names(branch.Condition) => branch with { Condition = Read(branch.Condition) },
            SwitchTerminator choice when Names(choice.Value) => choice with { Value = Read(choice.Value) },
            CallTerminator call => Call(call),
            ThrowTerminator raise when Names(raise.Value) || raise.Handlers.Any(Catches) => raise with { Value = Read(raise.Value), Handlers = Handlers(raise.Handlers) },
            ResumeTerminator resume when resume.Handlers.Any(Catches) => resume with { Handlers = Handlers(resume.Handlers) },
            _ => terminator,
        };

        private static CallTerminator Call(CallTerminator call)
        {
            var arguments = Read(call.Arguments);
            var types = call.TypeArguments.WithoutEnums();
            return ReferenceEquals(arguments, call.Arguments) && ReferenceEquals(types, call.TypeArguments) && !call.Handlers.Any(Catches)
                ? call : call with { Arguments = arguments, TypeArguments = types, Handlers = Handlers(call.Handlers) };
        }

        private static bool Catches(CatchClause handler) => handler.Type is { } type && Names(type);

        private static CatchClause[] Handlers(CatchClause[] handlers) =>
            handlers.Any(Catches) ? [.. handlers.Select(h => h with { Type = h.Type?.WithoutEnums() })] : handlers;

        private static Rvalue Value(Rvalue value)
        {
            switch (value)
            {
                case UseRvalue use:
                    return Names(use.Operand) ? new UseRvalue(Read(use.Operand)) : use;
                case BinaryRvalue binary:
                    return Names(binary.Left) || Names(binary.Right) ? binary with { Left = Read(binary.Left), Right = Read(binary.Right) } : binary;
                case UnaryRvalue unary:
                    return Names(unary.Operand) ? unary with { Operand = Read(unary.Operand) } : unary;
                case CastRvalue cast:
                    return Names(cast.Operand) || Names(cast.Type) ? new CastRvalue(Read(cast.Operand), cast.Type.WithoutEnums()) : cast;
                case AllocRvalue alloc:
                    return Names(alloc.Value) ? alloc with { Value = Read(alloc.Value) } : alloc;
                case ArrayRvalue array:
                    return Names(array.Element) || Names(array.Length) ? array with { Element = array.Element.WithoutEnums(), Length = Read(array.Length) } : array;
                case SizeOfRvalue size:
                    return Names(size.Type) ? new SizeOfRvalue(size.Type.WithoutEnums()) : size;
                case ZeroRvalue zero:
                    return Names(zero.Type) ? zero with { Type = zero.Type.WithoutEnums() } : zero;
                case IntrinsicRvalue intrinsic:
                    return intrinsic.Arguments.Any(Names) ? intrinsic with { Arguments = Read(intrinsic.Arguments) } : intrinsic;
                case HandleCastRvalue cast:
                    return Names(cast.Target) ? cast with { Target = cast.Target.WithoutEnums() } : cast;
                default:
                    // The others name no type by now (a typeid is a number, an `impl` an address) or read places only.
                    return value;
            }
        }
    }
}
