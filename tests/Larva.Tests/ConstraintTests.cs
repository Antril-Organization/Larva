using Larva.IR;

namespace Larva.Tests;

/// <summary>
/// Constraints on type parameters asked directly: which types are in each group, how big a value is for
/// <c>size &lt;= N</c>, how constraints combine, and when one constraint implies another (what lets a function pass its
/// own type parameter on).
/// </summary>
public sealed class ConstraintTests
{
    private static readonly IrType I32 = IrType.I32, I64 = IrType.I64, U8 = IrType.U8, F64 = IrType.F64;
    private const int PointId = 0, MixedId = 1, NodeId = 2, ListId = 3, OpenId = 4, GenId = 5;
    private static readonly IrModule Module = new(
    [
        new StructDef("Point", I32, I32),
        new StructDef("Mixed", U8, I64),
        new StructDef("Node", I32, IrType.Box(IrType.Struct(NodeId))),                                    // holds itself, behind a box
        new StructDef("List", IrType.Gc(IrType.Struct(PointId)), IrType.Box(IrType.Struct(ListId))),      // the same, with an object
        new StructDef("Open", I32, IrType.ArrayOf(U8)),
        new StructDef("Gen", IrType.Param(0), I32) { Generics = [new GenericParam("T")] },
    ], []);
    private static readonly TypeContext Context = new(Module, []);
    private static readonly TypeConstraint Value = new GroupConstraint(TypeGroup.Value);

    private static bool Is(IrType type, TypeConstraint constraint) => Constraints.Satisfies(type, constraint, Context);
    private static bool Implies(TypeConstraint a, TypeConstraint b) => Constraints.Implies(a, b, Context);

    [Fact]
    public void Constraints_combine_into_one_flat_list_and_a_double_negation_is_the_constraint()
    {
        var all = (TypeConstraint.Int & TypeConstraint.Copy) & (TypeConstraint.FixedSize & TypeConstraint.Unmanaged);
        Assert.Equal([TypeConstraint.Int, TypeConstraint.Copy, TypeConstraint.FixedSize, TypeConstraint.Unmanaged], Assert.IsType<AndConstraint>(all).Parts);
        var any = (TypeConstraint.OneOf(I32, I64) | TypeConstraint.Float) | TypeConstraint.Exact(U8);
        Assert.Equal([TypeConstraint.Exact(I32), TypeConstraint.Exact(I64), TypeConstraint.Float, TypeConstraint.Exact(U8)], Assert.IsType<OrConstraint>(any).Parts);
        // An `&` inside an `|` stays one part.
        Assert.Equal(2, Assert.IsType<OrConstraint>(all | TypeConstraint.Float).Parts.Length);
        Assert.Same(TypeConstraint.Int, !!TypeConstraint.Int);
        Assert.Equal(new NotConstraint(TypeConstraint.Int), !TypeConstraint.Int);

        Assert.True(Is(I32, all));
        Assert.False(Is(U8, all));
        Assert.True(Is(U8, any) && Is(F64, any) && Is(I64, any));
        Assert.False(Is(IrType.I16, any));
        Assert.True(Is(U8, !TypeConstraint.Int));
        Assert.False(Is(I32, !TypeConstraint.Int));
        // Nothing is known of a type parameter that would rule a group out.
        Assert.False(Constraints.Satisfies(IrType.Param(0), !TypeConstraint.Int, new TypeContext(Module, [new GenericParam("T")])));
    }

    [Fact]
    public void Each_group_has_its_types()
    {
        Assert.True(Is(U8, TypeConstraint.UInt) && Is(IrType.U256, TypeConstraint.UInt));
        Assert.False(Is(IrType.I8, TypeConstraint.UInt) || Is(F64, TypeConstraint.UInt) || Is(IrType.Bool, TypeConstraint.UInt));
        Assert.True(Is(IrType.I8, TypeConstraint.Integer) && Is(U8, TypeConstraint.Integer));
        Assert.False(Is(F64, TypeConstraint.Integer) || Is(IrType.Bool, TypeConstraint.Integer) || Is(IrType.Struct(PointId), TypeConstraint.Integer));
        Assert.True(Is(IrType.F16, TypeConstraint.Float) && Is(IrType.F256, TypeConstraint.Float));
        Assert.False(Is(I32, TypeConstraint.Float));
        // A value: a number, a bool or a struct; not nothing, not a pointer.
        Assert.True(Is(I32, Value) && Is(IrType.Bool, Value) && Is(IrType.Struct(PointId), Value));
        Assert.False(Is(IrType.Unit, Value) || Is(IrType.Ref(I32), Value) || Is(IrType.Gc(IrType.Struct(PointId)), Value));

        // Managed: owns an object somewhere, through boxes and arrays it owns; a struct that holds itself adds nothing.
        Assert.True(Is(IrType.Gc(IrType.Struct(PointId)), TypeConstraint.Managed));
        Assert.True(Is(IrType.Box(IrType.ArrayOf(IrType.Gc(IrType.Struct(PointId)))), TypeConstraint.Managed));
        Assert.True(Is(new OptionalType(IrType.Gc(IrType.Struct(PointId))), TypeConstraint.Managed));
        Assert.True(Is(IrType.Struct(ListId), TypeConstraint.Managed));
        Assert.False(Is(IrType.Struct(ListId), TypeConstraint.Unmanaged));
        Assert.False(Is(IrType.Struct(NodeId), TypeConstraint.Managed));
        Assert.True(Is(IrType.Struct(NodeId), TypeConstraint.Unmanaged));
        Assert.False(Is(IrType.Ref(IrType.Gc(IrType.Struct(PointId))), TypeConstraint.Managed));   // borrowed, not owned
        Assert.True(Is(new FixedArrayType(I32, 4), TypeConstraint.Unmanaged));
        Assert.False(Is(new FixedArrayType(IrType.Gc(IrType.Struct(PointId)), 4), TypeConstraint.Unmanaged));

        // Fixed size: everything but an array on its own, or an inline array of them.
        Assert.True(Is(IrType.Struct(PointId), TypeConstraint.FixedSize) && Is(IrType.Box(IrType.ArrayOf(U8)), TypeConstraint.FixedSize));
        Assert.False(Is(IrType.ArrayOf(U8), TypeConstraint.FixedSize) || Is(new FixedArrayType(IrType.ArrayOf(U8), 2), TypeConstraint.FixedSize));
    }

    [Fact]
    public void A_value_has_the_size_of_its_parts_for_a_size_constraint()
    {
        int? Bits(IrType type) => Constraints.SizeInBits(type, Context);
        Assert.Equal(8, Bits(IrType.Bool));
        Assert.Equal(128, Bits(IrType.I128));
        Assert.Equal(64, Bits(F64));
        Assert.Equal([64, 64, 64, 64, 64, 64], new[]
        {
            Bits(IrType.Ref(I32)), Bits(IrType.Gc(IrType.Struct(PointId))), Bits(IrType.Box(I32)), Bits(IrType.PtrMut(U8)), Bits(new FunctionType([I32], I32)),
            Bits(new OptionalType(IrType.Gc(IrType.Struct(PointId)))),
        });
        // A struct is the sum of its fields (padding is not counted), an inline array its element times its length.
        Assert.Equal(64, Bits(IrType.Struct(PointId)));
        Assert.Equal(72, Bits(IrType.Struct(MixedId)));
        Assert.Equal(96, Bits(IrType.Struct(GenId, I64)));
        Assert.Equal(48, Bits(new FixedArrayType(IrType.U16, 3)));
        Assert.Equal(128, Bits(new FixedArrayType(IrType.Struct(PointId), 2)));
        // Unsized, or not known yet.
        Assert.Null(Bits(IrType.ArrayOf(U8)));
        Assert.Null(Bits(IrType.Struct(OpenId)));
        Assert.Null(Bits(new FixedArrayType(IrType.ArrayOf(U8), 2)));
        Assert.Null(Bits(IrType.Param(0)));
        Assert.Null(Bits(IrType.Struct(GenId, IrType.Param(0))));

        Assert.True(Is(I32, TypeConstraint.SizeAtMost(32)) && Is(IrType.Struct(PointId), TypeConstraint.SizeAtMost(64)));
        Assert.False(Is(I64, TypeConstraint.SizeAtMost(32)) || Is(IrType.Struct(MixedId), TypeConstraint.SizeAtMost(64)));
        Assert.False(Is(IrType.ArrayOf(U8), TypeConstraint.SizeAtMost(1024)));
        Assert.True(Is(I32, TypeConstraint.Unmanaged & TypeConstraint.SizeAtMost(64)));
    }

    [Fact]
    public void One_constraint_implies_another_when_every_type_of_the_first_meets_the_second()
    {
        // A closed set of types: each is checked.
        Assert.True(Implies(TypeConstraint.Int, TypeConstraint.Integer) && Implies(TypeConstraint.Int, TypeConstraint.Numeric & TypeConstraint.Copy));
        Assert.False(Implies(TypeConstraint.Integer, TypeConstraint.Int) || Implies(TypeConstraint.Numeric, TypeConstraint.SizeAtMost(64)));
        Assert.True(Implies(TypeConstraint.OneOf(I32, U8), TypeConstraint.SizeAtMost(32)));
        Assert.True(Implies(TypeConstraint.Integer & TypeConstraint.SizeAtMost(16), TypeConstraint.SizeAtMost(16)));

        // Open groups: by what the groups say of each other.
        Assert.True(Implies(TypeConstraint.Plain, TypeConstraint.Copy) && Implies(TypeConstraint.Plain, TypeConstraint.Unborrowed) && Implies(TypeConstraint.Plain, TypeConstraint.Unmanaged));
        Assert.False(Implies(TypeConstraint.Plain, TypeConstraint.Managed) || Implies(TypeConstraint.Copy, TypeConstraint.Plain));
        Assert.True(Implies(TypeConstraint.Object, TypeConstraint.Copy) && Implies(Value, TypeConstraint.FixedSize) && Implies(TypeConstraint.Copy, TypeConstraint.FixedSize));
        Assert.False(Implies(Value, TypeConstraint.Copy));
        Assert.True(Implies(TypeConstraint.Managed, !TypeConstraint.Unmanaged));
        Assert.False(Implies(TypeConstraint.Copy, !TypeConstraint.Unmanaged));
        // One alternative of the target is enough; every alternative of the source must do.
        Assert.True(Implies(TypeConstraint.Copy, TypeConstraint.Managed | TypeConstraint.FixedSize));
        Assert.False(Implies(TypeConstraint.Copy, TypeConstraint.Managed | TypeConstraint.Plain));
        Assert.True(Implies(TypeConstraint.Copy | TypeConstraint.Object, TypeConstraint.FixedSize));
        Assert.False(Implies(TypeConstraint.Copy | TypeConstraint.Managed, TypeConstraint.FixedSize));
        Assert.True(Implies(TypeConstraint.Copy & TypeConstraint.Managed, TypeConstraint.FixedSize));
        // Sizes: a tighter limit implies a looser one, and any limit a fixed size.
        Assert.True(Implies(TypeConstraint.SizeAtMost(32), TypeConstraint.SizeAtMost(64)) && Implies(TypeConstraint.SizeAtMost(32), TypeConstraint.FixedSize));
        Assert.False(Implies(TypeConstraint.SizeAtMost(64), TypeConstraint.SizeAtMost(32)) || Implies(TypeConstraint.SizeAtMost(32), TypeConstraint.Copy));
        Assert.True(Implies(TypeConstraint.Managed, TypeConstraint.Any));

        // A type parameter meets a constraint when its own implies it.
        var plain = new TypeContext(Module, [new GenericParam("T", TypeConstraint.Plain), new GenericParam("U")]);
        Assert.True(Constraints.Satisfies(IrType.Param(0), TypeConstraint.Copy, plain));
        Assert.False(Constraints.Satisfies(IrType.Param(1), TypeConstraint.Copy, plain));
        Assert.False(Constraints.Satisfies(IrType.Param(0), TypeConstraint.Numeric, plain));
        Assert.True(Constraints.Satisfies(IrType.Param(1), TypeConstraint.Any, plain));
    }
}
