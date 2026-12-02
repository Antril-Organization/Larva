using Larva.IL;
using Larva.IL.Encoding;
using Larva.IL.Optimization;
using Larva.IL.Text;

namespace Larva.Tests;

/// <summary>
/// IL operations on their own: what a well-formed one is, how a block of them is written in nibbles and read back
/// (labels relative, a switch's table), and what a damaged block is refused for.
/// </summary>
public sealed class IlOperationTests
{
    [Fact]
    public void An_operation_has_the_operands_its_opcode_or_sub_operation_takes()
    {
        Assert.Equal("'alu' needs a AluOp sub-operation. (Parameter 'opCode')", Assert.Throws<ArgumentException>(() => new Operation(OpCode.Alu)).Message);
        Assert.Equal("'add' expects no sub-operation, got AluOp. (Parameter 'subOp')", Assert.Throws<ArgumentException>(() => new Operation(OpCode.Add, AluOp.Div)).Message);
        Assert.Equal("'alu' expects AluOp, got FloatOp. (Parameter 'subOp')", Assert.Throws<ArgumentException>(() => new Operation(OpCode.Alu, FloatOp.Add)).Message);
        Assert.Equal("'ldc' expects 1 operand(s), got 0. (Parameter 'operands')", Assert.Throws<ArgumentException>(() => new Operation(OpCode.Const)).Message);
        Assert.Equal("'add' expects 0 operand(s), got 2. (Parameter 'operands')", Assert.Throws<ArgumentException>(() => new Operation(OpCode.Add, 1, 2)).Message);
        Assert.Equal("'stk.mov' expects 2 operand(s), got 1. (Parameter 'operands')", Assert.Throws<ArgumentException>(() => new Operation(OpCode.Stack, StackOp.Move, 1)).Message);
        Assert.Equal("Operand 0 of 'ldloc' must be non-negative. (Parameter 'operands')", Assert.Throws<ArgumentOutOfRangeException>(() => new Operation(OpCode.LoadLocal, -1)).Message);
        Assert.Equal("Operand 1 of 'stk.mov' must be non-negative. (Parameter 'operands')", Assert.Throws<ArgumentOutOfRangeException>(() => new Operation(OpCode.Stack, StackOp.Move, 1, -2)).Message);
        Assert.Equal("'alu' has no sub-operation 15. (Parameter 'code')", Assert.Throws<ArgumentOutOfRangeException>(() => Operation.FromCode(OpCode.Alu, 15)).Message);

        // Immediates and labels may be negative; a switch takes any number of labels.
        Assert.Equal([-5L], new Operation(OpCode.Const, -5).Operands);
        Assert.Equal([-1L], new Operation(OpCode.Jump, -1).Operands);
        Assert.Empty(new Operation(OpCode.Switch).Operands);
        var table = new Operation(OpCode.Switch, 3, 0, 7);
        Assert.True(table.HasLabelTable);
        Assert.Equal([OperandKind.Label, OperandKind.Label, OperandKind.Label], new[] { 0, 1, 2 }.Select(table.OperandKindAt));
        Assert.Equal([OperandKind.LabelTable], table.Shape);

        var move = new Operation(OpCode.Stack, StackOp.Move, 1, 2);
        Assert.Equal(("stk.mov", (byte)StackOp.Move, false), (move.Mnemonic, move.SubOp, move.HasLabelTable));
        Assert.Equal("mov", move.SubOpInfo!.Name);
        Assert.Null(new Operation(OpCode.Add).SubOpInfo);
        Assert.Equal(move, Operation.FromCode(OpCode.Stack, (byte)StackOp.Move, 1, 2));
        Assert.Equal(new Operation(OpCode.Add), Operation.FromCode(OpCode.Add, 9)); // the sub-operation of a plain opcode is ignored
    }

    [Fact]
    public void Operations_are_equal_when_their_opcode_sub_operation_and_operands_are()
    {
        var a = new Operation(OpCode.Stack, StackOp.Move, 1, 2);
        Assert.True(a.Equals(new Operation(OpCode.Stack, StackOp.Move, 1, 2)));
        Assert.Equal(a.GetHashCode(), new Operation(OpCode.Stack, StackOp.Move, 1, 2).GetHashCode());
        Assert.False(a.Equals(new Operation(OpCode.Stack, StackOp.Move, 1, 3)));
        Assert.False(new Operation(OpCode.Alu, AluOp.Div).Equals(new Operation(OpCode.Alu, AluOp.Rem)));
        Assert.False(new Operation(OpCode.Add).Equals(new Operation(OpCode.Sub)));
        Assert.NotEqual(new Operation(OpCode.Const, 1).GetHashCode(), new Operation(OpCode.Const, 2).GetHashCode());
        Assert.Single(new HashSet<Operation> { new(OpCode.Switch, 1, 2), new(OpCode.Switch, 1, 2) });
        Assert.Equal(2, new HashSet<Operation> { new(OpCode.Switch, 1, 2), new(OpCode.Switch, 1) }.Count);
    }

    [Fact]
    public void The_opcode_table_describes_every_opcode()
    {
        Assert.Equal(Enum.GetValues<OpCode>().Length, OpCodes.Table.Count);
        foreach (var opCode in Enum.GetValues<OpCode>())
        {
            var info = OpCodes.Get(opCode);
            Assert.Equal((opCode, (byte)opCode < 0xF, (byte)opCode < 0xF ? 4 : 8), (info.OpCode, info.IsShort, info.OpCodeBits));
            Assert.Same(info, opCode.Info());
            Assert.Equal(info.Mnemonic, opCode.Mnemonic());
            Assert.True(OpCodes.TryGet(opCode, out var found) && ReferenceEquals(found, info));
        }
        Assert.Equal(OpCodes.Table.Count, OpCodes.Table.Select(i => i.Mnemonic).Distinct().Count());
        Assert.Equal(("ldloc", "ldc", "alu", "switch"), (OpCode.LoadLocal.Mnemonic(), OpCode.Const.Mnemonic(), OpCode.Alu.Mnemonic(), OpCode.Switch.Mnemonic()));
        Assert.Equal("Unknown opcode 0xF. (Parameter 'opCode')", Assert.Throws<ArgumentOutOfRangeException>(() => OpCodes.Get((OpCode)0x0F)).Message);
        Assert.Equal("Unknown opcode 0x10. (Parameter 'opCode')", Assert.Throws<ArgumentOutOfRangeException>(() => ((OpCode)0x10).Mnemonic()).Message);
        Assert.False(OpCodes.TryGet((OpCode)0x42, out _));
        var alu = OpCodes.Get(OpCode.Alu);
        Assert.True(alu.IsFamily && alu.SubOpType == typeof(AluOp));
        Assert.True(alu.TryGetSubOp((byte)AluOp.Div, out var div) && div.Name == "div");
        Assert.False(alu.TryGetSubOp(200, out _));
        Assert.Equal("'alu' has no sub-operation 200. (Parameter 'code')", Assert.Throws<ArgumentOutOfRangeException>(() => alu.GetSubOp(200)).Message);
        Assert.Equal(("loc.", "arg.", "fld.", "fn.", "type.", "const.", "", ""),
            (OperandKind.Local.Prefix(), OperandKind.Argument.Prefix(), OperandKind.Field.Prefix(), OperandKind.Function.Prefix(), OperandKind.Type.Prefix(), OperandKind.Constant.Prefix(), OperandKind.Immediate.Prefix(), OperandKind.Label.Prefix()));
        Assert.True(OperandKind.Immediate.IsSigned() && OperandKind.Label.IsSigned() && !OperandKind.Local.IsSigned() && !OperandKind.LabelTable.IsSigned());
    }

    /// <summary>
    /// <code>
    ///     ldarg 0; switch [L1, L2, L0]
    /// L0: ldc -1; ret
    /// L1: ldc 300; stloc 1; ldloc 1; brtrue L0 (back); jmp L2
    /// L2: stk.mov 0, 1; alu.neg; ret
    /// </code>
    /// </summary>
    private static OperationBlock Block() => new("f",
        new Operation(OpCode.LoadArgument, 0),
        new Operation(OpCode.Switch, 4, 9, 2),
        new Operation(OpCode.Const, -1),
        new Operation(OpCode.Return),
        new Operation(OpCode.Const, 300),
        new Operation(OpCode.StoreLocal, 1),
        new Operation(OpCode.LoadLocal, 1),
        new Operation(OpCode.BranchTrue, 2),
        new Operation(OpCode.Jump, 9),
        new Operation(OpCode.Stack, StackOp.Move, 0, 1),
        new Operation(OpCode.Alu, AluOp.Neg),
        new Operation(OpCode.Return));

    [Fact]
    public void A_block_is_written_in_nibbles_and_read_back()
    {
        var block = Block();
        byte[] bytes = block.Encode();
        var decoded = OperationBlock.Decode("f", bytes);
        Assert.Equal(block.Operations, decoded.Operations);
        Assert.Equal("f", decoded.BlockId);
        Assert.Equal(bytes, IlEncoder.Encode(decoded));

        // Sizes: the count, then each operation (labels are relative to the next operation, so short both ways).
        int total = IlEncoder.SizeInNibbles(block);
        Assert.InRange(total, bytes.Length * 2 - 1, bytes.Length * 2);
        Assert.Equal(total, NibbleWriter.UnsignedLength((ulong)block.Operations.Length) + block.Operations.Select((op, i) => IlEncoder.SizeInNibbles(op, i)).Sum());
        Assert.Equal(1, IlEncoder.SizeInNibbles(new Operation(OpCode.Return), 0));
        Assert.Equal(2, IlEncoder.SizeInNibbles(new Operation(OpCode.Jump, 6), 5));       // to the next one: offset 0
        Assert.Equal(2, IlEncoder.SizeInNibbles(new Operation(OpCode.Jump, 5), 5));       // to itself: offset -1
        Assert.Equal(4, IlEncoder.SizeInNibbles(new Operation(OpCode.Jump, 105), 5));     // 99 forward: zig-zag 198, three nibbles
        Assert.Equal(3, IlEncoder.SizeInNibbles(new Operation(OpCode.Alu, AluOp.Neg), 0)); // the prefix, the opcode, the sub-operation
        Assert.Equal(5, IlEncoder.SizeInNibbles(new Operation(OpCode.Switch, 1, 1), 0));   // … then the table's count and its labels

        // A varint is 3 bits to a nibble; signed ones zig-zag.
        Assert.Equal([1, 1, 2, 2, 3, 22], new[] { 0UL, 7UL, 8UL, 63UL, 64UL, ulong.MaxValue }.Select(NibbleWriter.UnsignedLength));
        Assert.Equal([1, 1, 1, 2, 2, 22], new[] { 0L, -1L, 3L, 4L, -5L, long.MinValue }.Select(NibbleWriter.SignedLength));
        NibbleWriter writer = new();
        writer.WriteNibble(0xA);
        writer.WriteByte(0x5C);
        writer.WriteUnsigned(9);    // 1001: low three bits 001 with the continuation bit, then 001
        writer.WriteSigned(-1);     // zig-zag 1
        Assert.Equal("A5C911", writer.ToHex());
        Assert.Equal(6, writer.Length);
        Assert.Equal([0xA5, 0xC9, 0x11], writer.ToArray());
        writer.WriteNibble(0xF);
        Assert.Equal("A5C911F", writer.ToHex());
        Assert.Equal([0xA5, 0xC9, 0x11, 0xF0], writer.ToArray());
    }

    [Fact]
    public void A_switch_without_labels_is_written_with_its_empty_table()
    {
        var block = new OperationBlock("b", new Operation(OpCode.LoadArgument, 0), new Operation(OpCode.Switch), new Operation(OpCode.Const, 5), new Operation(OpCode.Return));
        Assert.Equal(3, IlEncoder.SizeInNibbles(new Operation(OpCode.Switch), 0)); // the prefix, the opcode, a count of 0
        Assert.Equal(block.Operations, OperationBlock.Decode("b", block.Encode()).Operations);

        // The same from IR, through a module file: fn pick(x: i32) -> i32 { switch x { _ => 9 } }
        var f = new Larva.IR.FunctionBuilder("pick", Larva.IR.IrType.I32);
        int x = f.Argument(Larva.IR.IrType.I32, "x");
        int otherwise = f.NewBlock();
        f.Switch(Larva.IR.Operand.Copy(x), [], otherwise);
        f.At(otherwise).Assign(Larva.IR.FunctionBuilder.ReturnPlace, Larva.IR.Operand.Int(9)).Return();
        var il = Larva.IR.Compiler.Compile(new Larva.IR.IrModule([], [f.Build()]), new Larva.IR.CompilationOptions { Entry = "" }).Il!;
        Assert.Equal(9L, new Larva.Runtime.Vm.Interpreter(il).Run("pick", 3));
        var read = Larva.IR.Lowering.ModuleFile.Read(Larva.IR.Lowering.ModuleFile.Write(il));
        Assert.Equal(il.Functions[0].Body.Operations, read.Functions[0].Body.Operations);
        Assert.Equal(9L, new Larva.Runtime.Vm.Interpreter(read).Run("pick", 3));
    }

    [Fact]
    public void A_block_is_listed_with_its_labels_offsets_and_encoding()
    {
        var block = Block();
        string plain = Disassembler.Disassemble(block, new DisassemblyOptions { ShowOffsets = false, ShowEncoding = false, ShowSummary = false });
        Assert.Equal(
            """
            f:
                ldarg         arg.0
                switch        [L1, L2, L0]
              L0:
                ldc           -1
                ret
              L1:
                ldc           300
                stloc         loc.1
                ldloc         loc.1
                brtrue        L0
                jmp           L2
              L2:
                stk.mov       loc.0, loc.1
                alu.neg
                ret

            """.ReplaceLineEndings(), plain.ReplaceLineEndings());
        string full = block.ToString();
        Assert.StartsWith($"f:{new string(' ', 30)}; 12 ops · {IlEncoder.SizeInNibbles(block)} nibbles · {block.Encode().Length} bytes", full);
        // Each operation with its offset in nibbles and its own nibbles (the block starts with its count, C1 = 12).
        var lines = full.ReplaceLineEndings("\n").Split('\n').Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries)).ToArray();
        Assert.Contains(lines, l => l is ["0002", "20", "ldarg", "arg.0"]);
        Assert.Contains(lines, l => l is [_, "8", "ret"]);
        Assert.Contains(lines, l => l is [_, "F02", "alu.neg"]);
        // One operation on its own: labels as positions.
        Assert.Equal("switch        [@4, @9, @2]", new Operation(OpCode.Switch, 4, 9, 2).ToString());
        Assert.Equal("switch        []", new Operation(OpCode.Switch).ToString());
        Assert.Equal("jmp           @-3", new Operation(OpCode.Jump, -3).ToString());
        Assert.Equal("ret", new Operation(OpCode.Return).ToString());
        Assert.Equal("gc.new        type.5", new Operation(OpCode.Gc, GcOp.New, 5).ToString());
    }

    [Fact]
    public void A_damaged_block_is_refused()
    {
        static string Refuse(params int[] nibbles)
        {
            NibbleWriter writer = new();
            foreach (int nibble in nibbles)
                writer.WriteNibble(nibble);
            byte[] bytes = writer.ToArray();
            return Assert.Throws<InvalidDataException>(() => IlDecoder.Decode("b", bytes)).Message;
        }
        Assert.Equal("Unexpected end of the stream at nibble 0 (the file is cut short).", Assert.Throws<InvalidDataException>(() => IlDecoder.Decode("b", [])).Message);
        Assert.Equal("Operation count 5 exceeds stream size.", Refuse(5, 8));
        Assert.Equal("Unexpected end of the stream at nibble 2 (the file is cut short).", Refuse(2, 8));           // two operations announced, one there
        Assert.Equal("'alu' has no sub-operation 15 (nibble 4).", Refuse(1, 0xF, 0x0, 0xF));
        Assert.Equal("Unexpected end of the stream at nibble 4 (the file is cut short).", Refuse(1, 0xF, 0xA, 0x3)); // a switch of three labels, none there
        // Every opcode there is exists (4 bits, or 0xF and 4 more): what follows it can still be cut.
        Assert.Equal("Unexpected end of the stream at nibble 2 (the file is cut short).", Refuse(1, 0x3));           // ldc without its immediate
        // A valid block cut anywhere is refused; nothing else is thrown.
        byte[] valid = Block().Encode();
        for (int length = 0; length < valid.Length; length++)
            Assert.Throws<InvalidDataException>(() => IlDecoder.Decode("b", valid[..length]));
    }

    [Fact]
    public void A_store_followed_by_the_only_load_of_the_same_local_is_removed()
    {
        // stloc 1; ldloc 1 with no other read of 1: the value stays on the stack. Labels move with the operations.
        var block = new OperationBlock("f",
            new Operation(OpCode.Const, 7),
            new Operation(OpCode.StoreLocal, 1),
            new Operation(OpCode.LoadLocal, 1),
            new Operation(OpCode.BranchTrue, 5),
            new Operation(OpCode.Const, 0),
            new Operation(OpCode.Return));
        var cleaned = Peephole.RemoveStoreLoadPairs(block, out long[] newIndex);
        Assert.Equal([new Operation(OpCode.Const, 7), new Operation(OpCode.BranchTrue, 3), new Operation(OpCode.Const, 0), new Operation(OpCode.Return)], cleaned.Operations);
        Assert.Equal([0L, 1, 1, 1, 2, 3, 4], newIndex);
        Assert.Equal(cleaned.Operations, Peephole.RemoveStoreLoadPairs(block).Operations);

        // Kept when the local is read again, or when something outside jumps to the load.
        var readTwice = new OperationBlock("f", [.. block.Operations[..5], new Operation(OpCode.LoadLocal, 1), new Operation(OpCode.Return)]);
        Assert.Equal(readTwice.Operations, Peephole.RemoveStoreLoadPairs(readTwice).Operations);
        Assert.Equal(block.Operations, Peephole.RemoveStoreLoadPairs(block, out _, [2L]).Operations);
        var jumpedTo = new OperationBlock("f", [.. block.Operations[..3], new Operation(OpCode.BranchTrue, 2), .. block.Operations[4..]]);
        Assert.Equal(jumpedTo.Operations, Peephole.RemoveStoreLoadPairs(jumpedTo).Operations);
    }
}
