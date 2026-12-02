using Larva.Hir.Lowering;
using static Larva.Hir.Tests.E;
using H = Larva.Hir;

namespace Larva.Hir.Tests;

/// <summary>
/// <c>checked</c> arithmetic and conversions on every width and sign, lowered and run on the LVM: a result that fits is
/// the result, one that does not calls <c>System.Fail.Overflow()</c> (here it throws, and the function gives -777).
/// The operands come from the arguments, so nothing is folded away.
/// </summary>
public sealed class CheckedArithmeticTests : CheckedTest
{
    private const long Overflow = -777;
    private static readonly HirType Long = HirType.I64;

    private static readonly (string Function, long A, long B, long Expected, string What)[] Cases =
    [
        ("AddU32", 4294967294, 1, 4294967295, "u32: the largest value is reached"),
        ("AddU32", 4294967295, 1, Overflow, "u32: one past the largest"),
        ("AddU32", 4294967295, 4294967295, Overflow, "u32: twice the largest"),
        ("SubU32", 2, 1, 1, "u32: a difference"),
        ("SubU32", 1, 1, 0, "u32: down to zero"),
        ("SubU32", 1, 2, Overflow, "u32: below zero"),
        ("AddU64", -2, 1, -1, "u64: the largest value is reached (all its bits)"),
        ("AddU64", -1, 1, Overflow, "u64: one past the largest"),
        ("SubU64", 0, 1, Overflow, "u64: below zero"),
        ("MulI32", 46340, 46340, 2147395600, "i32: the largest square that fits"),
        ("MulI32", 46341, 46341, Overflow, "i32: the square past it"),
        ("MulI32", -46341, 46341, Overflow, "i32: below the smallest"),
        ("MulI32", -65536, 32768, -2147483648, "i32: the smallest value is reached"),
        ("MulI32", -1, -2147483648, Overflow, "i32: the smallest value has no opposite"),
        ("MulI32", 0, 2147483647, 0, "i32: times zero"),
        ("MulU8", 15, 17, 255, "u8: the largest value is reached"),
        ("MulU8", 16, 16, Overflow, "u8: one past the largest"),
        ("MulI8", -8, 16, -128, "i8: the smallest value is reached"),
        ("MulI8", 8, 16, Overflow, "i8: one past the largest"),
        ("MulU32", 65535, 65537, 4294967295, "u32: the largest value is reached"),
        ("MulU32", 65536, 65536, Overflow, "u32: one past the largest"),
        ("MulI64", 3, 4, 12, "i64: a product"),
        ("MulI64", 0, long.MinValue, 0, "i64: zero times anything fits"),
        ("MulI64", -1, 5, -5, "i64: minus one times a value"),
        ("MulI64", -1, long.MinValue, Overflow, "i64: minus one times the smallest value"),
        ("MulI64", long.MinValue, -1, Overflow, "i64: the smallest value times minus one"),
        ("MulI64", 3037000499, 3037000499, 9223372030926249001, "i64: the largest square that fits"),
        ("MulI64", 3037000500, 3037000500, Overflow, "i64: the square past it"),
        ("MulI64", 4294967296, -2147483648, long.MinValue, "i64: the smallest value is reached"),
        ("MulI64", 4294967296, 4294967296, Overflow, "i64: two to the 64"),
        ("MulU64", 3, 4, 12, "u64: a product"),
        ("MulU64", 0, -1, 0, "u64: zero times the largest"),
        ("MulU64", -1, 1, -1, "u64: the largest value times one"),
        ("MulU64", -1, 2, Overflow, "u64: twice the largest"),
        ("MulU64", 4294967296, 4294967296, Overflow, "u64: two to the 64"),
        ("SameI32", 123, 0, 123, "a conversion to the type the value has"),
        ("I64ToI32", 2147483647, 0, 2147483647, "i64 to i32: the largest i32"),
        ("I64ToI32", 2147483648, 0, Overflow, "i64 to i32: one past it"),
        ("I64ToI32", -2147483648, 0, -2147483648, "i64 to i32: the smallest i32"),
        ("I64ToI32", -2147483649, 0, Overflow, "i64 to i32: one below it"),
        ("U64ToU8", 255, 0, 255, "u64 to u8: the largest u8"),
        ("U64ToU8", 256, 0, Overflow, "u64 to u8: one past it"),
        ("I64ToU32", -1, 0, Overflow, "i64 to u32: a negative value"),
        ("I64ToU32", 4294967295, 0, 4294967295, "i64 to u32: the largest u32"),
        ("U32ToI32", 2147483648, 0, Overflow, "u32 to i32: a value that would land negative"),
        ("U32ToI32", 2147483647, 0, 2147483647, "u32 to i32: the largest i32"),
        ("I32ToI64", -5, 0, -5, "i32 to i64: widening never fails"),
    ];

    [Fact]
    public void Checked_sums_products_and_conversions_fit_or_fail_at_the_types_limits()
    {
        var program = new VmProgram(Program().Assembly);
        Check("the program lowers and builds", program.Problems == "", program.Problems);
        Require();
        foreach (var (function, a, b, expected, what) in Cases)
        {
            var result = program.Run($"Ck.Program.{function}", a, b);
            Check($"{function}({a}, {b}) = {(expected == Overflow ? "overflow" : expected.ToString())}: {what}", Equals(result, expected), $"{result}");
        }
    }

    [Fact]
    public void Checked_code_in_a_program_without_System_Fail_is_an_error()
    {
        var p = new HirProgram("Ck");
        var (prog, def) = p.Type("Program", TypeKind.Class, flags: TypeFlags.Static | TypeFlags.Abstract);
        HirProgram.Method(prog, def, "M", I, MethodFlags.Static, MethodKind.Normal, HirProgram.P("n", I));
        new MethodBuilder(def.Methods[^1]).Do(Ret(new CheckedExpr(Add(Arg(0), Int(1)), true, I))).Done();
        var errors = VmProgram.Errors(p.Assembly);
        Check("the error names what is missing", errors.SequenceEqual(["Ck.Program.M: `checked` needs System.Fail.Overflow (System.Core)"]), string.Join(" | ", errors));
        // Unchecked, the same code needs nothing.
        var q = new HirProgram("Ck");
        (prog, def) = q.Type("Program", TypeKind.Class, flags: TypeFlags.Static | TypeFlags.Abstract);
        HirProgram.Method(prog, def, "M", I, MethodFlags.Static, MethodKind.Normal, HirProgram.P("n", I));
        new MethodBuilder(def.Methods[^1]).Do(Ret(new CheckedExpr(Add(Arg(0), Int(1)), false, I))).Done();
        var program = new VmProgram(q.Assembly);
        Check("unchecked, it lowers and wraps", program.Problems == "" && Equals(program.Run("Ck.Program.M", int.MaxValue), (long)int.MinValue), program.Problems);
    }

    private static HirProgram Program()
    {
        var p = new HirProgram("Ck");
        // class Error { new() { } }   static class System.Fail { static Overflow() { throw new Error(); } }
        var (error, errorDef) = p.Type("Error", TypeKind.Class);
        var Er = HirProgram.T(error);
        var errorNew = HirProgram.Method(error, errorDef, ".new", HirType.Void, MethodFlags.None, MethodKind.Constructor);
        new MethodBuilder(errorDef.Methods[^1]).Do().Done();
        var failDef = new TypeDef { Namespace = "System", Name = "Fail", Kind = TypeKind.Class, Flags = TypeFlags.Static | TypeFlags.Abstract };
        var fail = p.Assembly.Add(failDef);
        HirProgram.Method(fail, failDef, "Overflow", HirType.Void, MethodFlags.Static);
        new MethodBuilder(failDef.Methods[^1]).Do(Throw(New(Er, errorNew))).Done();

        var (prog, progDef) = p.Type("Program", TypeKind.Class, flags: TypeFlags.Static | TypeFlags.Abstract);
        // name(i64 a, i64 b) : i64 { try { return unchecked((i64)value); } catch (Error) { return -777; } return 0; }
        void Function(string name, Func<Func<int, HirType, Expr>, Expr> value)
        {
            HirProgram.Method(prog, progDef, name, Long, MethodFlags.Static, MethodKind.Normal, HirProgram.P("a", Long), HirProgram.P("b", Long));
            var m = new MethodBuilder(progDef.Methods[^1]);
            // An argument as a value of the type, converted without a check (the check under test is the operation's).
            Expr Raw(int parameter, HirType type) => new CheckedExpr(new ConvertExpr(Arg(parameter, Long), ConversionKind.Numeric, type), false, type);
            var result = new CheckedExpr(new ConvertExpr(value(Raw), ConversionKind.Numeric, Long), false, Long);
            m.Do(Try(Blk(Ret(result)), [new H.CatchClause(Er, -1, null, Blk(Ret(Int(Overflow, Long))))]), Ret(Int(0, Long))).Done();
        }
        void Operation(string name, Primitive primitive, BinaryOp op)
        {
            var type = HirType.Of(primitive);
            Function(name, raw => new CheckedExpr(new BinaryExpr(op, raw(0, type), raw(1, type), type), true, type));
        }
        void Conversion(string name, Primitive from, Primitive to) =>
            Function(name, raw => new CheckedExpr(new ConvertExpr(raw(0, HirType.Of(from)), ConversionKind.Numeric, HirType.Of(to)), true, HirType.Of(to)));

        Operation("AddU32", Primitive.U32, BinaryOp.Add);
        Operation("SubU32", Primitive.U32, BinaryOp.Subtract);
        Operation("AddU64", Primitive.U64, BinaryOp.Add);
        Operation("SubU64", Primitive.U64, BinaryOp.Subtract);
        Operation("MulI32", Primitive.I32, BinaryOp.Multiply);
        Operation("MulU8", Primitive.U8, BinaryOp.Multiply);
        Operation("MulI8", Primitive.I8, BinaryOp.Multiply);
        Operation("MulU32", Primitive.U32, BinaryOp.Multiply);
        Operation("MulI64", Primitive.I64, BinaryOp.Multiply);
        Operation("MulU64", Primitive.U64, BinaryOp.Multiply);
        Conversion("SameI32", Primitive.I32, Primitive.I32);
        Conversion("I64ToI32", Primitive.I64, Primitive.I32);
        Conversion("U64ToU8", Primitive.U64, Primitive.U8);
        Conversion("I64ToU32", Primitive.I64, Primitive.U32);
        Conversion("U32ToI32", Primitive.U32, Primitive.I32);
        Conversion("I32ToI64", Primitive.I32, Primitive.I64);
        return p;
    }
}
