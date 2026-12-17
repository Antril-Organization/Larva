using System.Collections;
using System.Reflection;
using Larva.Hir;

namespace Larva.Polyglot.Tests;

/// <summary>
/// The shims of <see cref="Shapes"/> for C: what the library exports (each function's C signature and how its values
/// cross), the types C sees, the classes the shims make for callbacks and for interfaces implemented outside, and a
/// warning for each thing that does not cross yet.
/// </summary>
public sealed class ShimsTests
{
    private static readonly Lazy<(PolyglotModel Model, HirAssembly Shims, CLibrary Api)> Generated = new(() => Shapes.Build().Generate());

    private static PolyglotModel Model => Generated.Value.Model;
    private static HirAssembly Shims => Generated.Value.Shims;
    private static CLibrary Api => Generated.Value.Api;

    private static CExport Export(string name) => Api.Exports.Single(e => e.Name == name);

    /// <summary>An export as C declares it.</summary>
    private static string Signature(string name)
    {
        var e = Export(name);
        string parameters = e.Parameters.Count == 0 ? "void" : string.Join(", ", e.Parameters.Select(p => p.Type.EndsWith('*') ? p.Type + p.Name : p.Type + " " + p.Name));
        return $"{(e.Result.EndsWith('*') ? e.Result : e.Result + " ")}{name}({parameters})";
    }

    private static string[] Warnings(string about) =>
        [.. Model.Diagnostics.Where(d => d.Message.StartsWith("`" + about, StringComparison.Ordinal)).Select(d => d.ToString())];

    private static string LeftOut(string what, string why) => $"warning PG0202: `{what}`: {why}; it is left out of the C library";

    private static TypeDef ShimType(string name) => Shims.Types.Single(t => t.Name == name);

    /// <summary>The function that does the work of an export (<c>$name</c>, in the shims' class).</summary>
    private static MethodDef Work(string export) => Shims.Types[0].Methods.Single(m => m.Name == "$" + export);

    /// <summary>Every statement and expression of a body, outermost first.</summary>
    private static IEnumerable<object> Nodes(object? node)
    {
        switch (node)
        {
            case null or string or HirType or HirConstant or HirLocal:
                yield break;
            case IEnumerable items:
                foreach (object? item in items)
                    foreach (object inner in Nodes(item))
                        yield return inner;
                yield break;
            case Stmt or Expr or HirBody or CatchClause or MemberInit:
                yield return node;
                foreach (var property in node.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (property.GetIndexParameters().Length == 0 && property.Name != "EqualityContract")
                        foreach (object inner in Nodes(property.GetValue(node)))
                            yield return inner;
                }
                yield break;
        }
    }

    /// <summary>The messages of the argument errors a function's work throws.</summary>
    private static string[] Refusals(string export) =>
        [.. Nodes(Work(export).Body).OfType<ThrowStmt>().Select(t => ((StringConstant)((LiteralExpr)((NewExpr)t.Value!).Arguments[0]).Value).Value)];

    // ── The library ──

    [Fact]
    public void The_shims_are_an_assembly_of_exports_beside_the_library()
    {
        Assert.Equal("Acme.Polyglot", Shims.Name);
        Assert.Equal(["Acme", "System.Core"], Shims.References.Select(r => r.Name).Order());
        var holder = Shims.Types[0];
        Assert.Equal(("$Polyglot", "Exports", TypeFlags.Static | TypeFlags.Unsafe), (holder.Namespace, holder.Name, holder.Flags));
        Assert.Equal("acme", Api.Prefix);
        Assert.Equal("acme_error_t", Api.ErrorType);
        Assert.Equal("acme_release_t", Api.ReleaseType);
        // Every export of the API is a method exported under its name, and the other way round.
        var exported = holder.Methods.Where(m => (m.Flags & MethodFlags.Export) != 0).ToList();
        Assert.Equal(Api.Exports.Select(e => e.Name).Order(), exported.Select(m => m.ExternName!).Order());
        Assert.All(exported, m => Assert.Equal(m.Name, m.ExternName));
        Assert.Equal(Api.Exports.Count, Api.Exports.Select(e => e.Name).Distinct().Count());
    }

    [Fact]
    public void The_librarys_own_functions_come_first_and_last()
    {
        Assert.Equal(
        [
            ("acme_release", ExportRole.Release), ("acme_free", ExportRole.Free), ("acme_string_free", ExportRole.StringFree),
            ("acme_error_message", ExportRole.ErrorMessage), ("acme_string_new", ExportRole.StringNew), ("acme_callback_error", ExportRole.CallbackError),
            ("acme_thread_detach", ExportRole.ThreadDetach),
        ], Api.Exports.Take(7).Select(e => (e.Name, e.Role)));
        Assert.Equal([("acme_error_type", ExportRole.ErrorType), ("acme_type_of", ExportRole.TypeOf), ("acme_foreign_context", ExportRole.ForeignContext)],
            Api.Exports.TakeLast(3).Select(e => (e.Name, e.Role)));
        Assert.Equal("void acme_release(uint64_t handle)", Signature("acme_release"));
        Assert.Equal("void acme_free(void *block)", Signature("acme_free"));
        Assert.Equal("void acme_string_free(char *text)", Signature("acme_string_free"));
        Assert.Equal("char *acme_error_message(acme_error_t error)", Signature("acme_error_message"));
        Assert.Equal("uint64_t acme_string_new(const char *text, size_t length)", Signature("acme_string_new"));
        Assert.Equal("void acme_callback_error(acme_error_t *error, const char *message, size_t length)", Signature("acme_callback_error"));
        Assert.Equal("void acme_thread_detach(void)", Signature("acme_thread_detach"));
        Assert.Equal("char *acme_error_type(acme_error_t error)", Signature("acme_error_type"));
        Assert.Equal("int32_t acme_type_of(uint64_t handle)", Signature("acme_type_of"));
        Assert.Equal("void *acme_foreign_context(uint64_t handle)", Signature("acme_foreign_context"));
        Assert.All(Api.Exports.Take(7).Concat(Api.Exports.TakeLast(3)), e => Assert.Equal("", e.Source));
    }

    [Fact]
    public void Errors_and_classes_are_told_apart_most_derived_first()
    {
        Assert.Equal(["Acme.DeepError", "Acme.Oddity", "Acme.ParseError", "Acme.ShapeException", "System.ArgumentException", "System.FormatException", "System.Exception"], Api.ErrorTypes);
        Assert.Equal(["Acme.DeepError", "Acme.ParseError", "Acme.Oddity", "Acme.Circle", "Acme.ShapeException", "Acme.Shape", "Acme.Canvas"], Api.Classes.Select(c => c.SourceName));
    }

    // ── Types ──

    [Fact]
    public void An_enum_is_its_integer_type_and_its_members_values()
    {
        Assert.Equal(["acme_color_t", "acme_flags_t"], Api.Enums.Select(e => e.Name));
        var color = Api.Enums[0];
        Assert.Equal(("int32_t", "A colour."), (color.Underlying, color.Doc));
        Assert.Equal([("ACME_COLOR_RED", "0"), ("ACME_COLOR_GREEN", "1"), ("ACME_COLOR_DARK_BLUE", "2")], color.Members);
        // Values written as plain integers and as members of the enum alike.
        var flags = Api.Enums[1];
        Assert.Equal("uint8_t", flags.Underlying);
        Assert.Equal([("ACME_FLAGS_NONE", "0"), ("ACME_FLAGS_FILLED", "1"), ("ACME_FLAGS_DASHED", "2")], flags.Members);
        Assert.Null(flags.Doc);
        Assert.Equal([LeftOut("Acme.Wide", "its values are not a C integer type")], Warnings("Acme.Wide"));
    }

    [Fact]
    public void A_value_type_is_a_struct_with_the_same_fields_after_the_structs_it_holds()
    {
        Assert.Equal(["acme_point_t", "acme_pixel_t", "acme_number_t"], Api.Structs.Select(s => s.Name));
        var point = Api.Structs[0];
        Assert.Equal([("double", "x"), ("double", "y")], point.Fields);
        Assert.Equal((false, 0, 0, "A place.", "Acme.Point"), (point.Union, point.Pack, point.Size, point.Doc, point.Type!.FullName));
        // Its functions take it by pointer: no handle type.
        Assert.DoesNotContain(Api.Handles, h => h.Name is "acme_point_t" or "acme_pixel_t" or "acme_number_t");
    }

    [Fact]
    public void A_packed_struct_keeps_its_packing_its_size_and_every_instance_field()
    {
        var pixel = Api.Structs[1];
        Assert.Equal((false, 1, 64), (pixel.Union, pixel.Pack, pixel.Size));
        Assert.Equal(
        [
            ("uint8_t", "tag"), ("acme_color_t", "tint"),
            // Four bytes in a row.
            ("uint8_t", "name[4]"),
            // Pointers: to a struct C sees, to nothing, to bytes it must not write, and what C cannot name.
            ("acme_point_t *", "origin"), ("void *", "raw"), ("const uint8_t *", "bytes"), ("void *", "next"), ("void *", "draw"),
            // A field that is not public is still part of the layout; a static one is not.
            ("int32_t", "secret_key"),
        ], pixel.Fields);
    }

    [Fact]
    public void A_value_with_every_member_at_0_is_a_union()
    {
        var number = Api.Structs[2];
        Assert.Equal((true, 0, 16), (number.Union, number.Pack, number.Size));
        Assert.Equal([("int64_t", "whole"), ("double", "real"), ("acme_point_t", "at")], number.Fields);
    }

    [Fact]
    public void A_value_type_C_cannot_hold_is_left_out_with_a_warning()
    {
        const string Why = "a value type crosses to C only when its fields are numbers, bools, enums and such values";
        // Members that overlap elsewhere than at 0, text inside, no instance field at all.
        Assert.Equal([LeftOut("Acme.Overlap", Why)], Warnings("Acme.Overlap"));
        Assert.Equal([LeftOut("Acme.Named", Why)], Warnings("Acme.Named"));
        Assert.Equal([LeftOut("Acme.Nothing", Why)], Warnings("Acme.Nothing"));
        Assert.DoesNotContain(Api.Exports, e => e.Name.Contains("overlap") || e.Name.Contains("named") || e.Name.Contains("nothing"));
        // What uses one of them does not cross either.
        Assert.Equal([LeftOut("Acme.Shape.Overlap", "its type is a Overlap, which does not cross to C yet")], Warnings("Acme.Shape.Overlap"));
        Assert.Equal([LeftOut("Acme.Shape.Hide(Hidden)", "its parameter `secret` is a Hidden, which does not cross to C yet")], Warnings("Acme.Shape.Hide(Hidden)"));
    }

    [Fact]
    public void Layout_attributes_are_found_whether_their_class_is_referenced_or_defined_in_the_library()
    {
        var acme = new Library();
        // The library declares the attributes itself: one constructor named by definition, the other through a reference.
        acme.Class("ValueLayoutAttribute", (t, _) => t.Constructor(Declare.P("layout", Library.I32)));
        acme.Class("FieldOffsetAttribute", (t, _) => t.Constructor(Declare.P("offset", Library.I32)));
        var layoutKind = acme.Enum("Kind", Library.I32, ("Sequential", 0), ("Explicit", 1));
        var offset = acme.Assembly.Reference(new MemberRef(MemberKind.Method, TypeToken.Def(1), ".new", 0, [Library.I32], Library.Void));
        HirAttribute At(int at) => new(offset, [new IntegerConstant(at, Primitive.I32)]);
        HirAttribute Explicit() => new(MemberToken.Def(0, 0), [new EnumConstant(layoutKind, 1)]);
        acme.Struct("Either", (t, _) =>
        {
            t.Attributes.Add(new HirAttribute(MemberToken.Def(1, 0), []));
            t.Attributes.Add(Explicit());
            t.AddField(new FieldDef("Whole", Library.I32) { Attributes = [At(0)] });
            t.AddField(new FieldDef("Real", HirType.Of(Primitive.F32)) { Attributes = [At(0)] });
        });
        acme.Struct("Apart", (t, _) =>
        {
            t.Attributes.Add(Explicit());
            t.AddField(new FieldDef("Low", Library.I32) { Attributes = [At(0)] });
            t.AddField(new FieldDef("High", Library.I32) { Attributes = [At(4)] });
        });
        // Sequential with a pack, said with an enum member of value 0.
        acme.Struct("Tight", (t, _) =>
        {
            t.Attributes.Add(new HirAttribute(MemberToken.Def(0, 0), [new EnumConstant(layoutKind, 0)]) { Named = [("Pack", new IntegerConstant(2, Primitive.I32)), ("Other", new BoolConstant(true))] });
            t.AddField(new FieldDef("Tag", Library.U8));
            t.AddField(new FieldDef("Value", Library.I64));
        });
        var (model, _, api) = acme.Generate();
        Assert.Equal(["acme_either_t", "acme_tight_t"], api.Structs.Select(s => s.Name));
        Assert.Equal((true, 0, 0), (api.Structs[0].Union, api.Structs[0].Pack, api.Structs[0].Size));
        Assert.Equal([("int32_t", "whole"), ("float", "real")], api.Structs[0].Fields);
        Assert.Equal((false, 2, 0), (api.Structs[1].Union, api.Structs[1].Pack, api.Structs[1].Size));
        Assert.Contains(model.Diagnostics, d => d.Message.StartsWith("`Acme.Apart`: a value type crosses to C only when"));
    }

    [Fact]
    public void Classes_and_interfaces_are_handles_with_their_documentation()
    {
        Assert.Equal(
        [
            "acme_shape_t", "acme_i_root_t", "acme_i_left_t", "acme_i_right_t", "acme_i_visitor_t", "acme_i_sized_t", "acme_i_child_t", "acme_i_summer_t",
            "acme_circle_t", "acme_canvas_t", "acme_parse_error_t", "acme_deep_error_t", "acme_shape_exception_t", "acme_oddity_t",
            "acme_list_str_t", "acme_list_shape_t", "acme_list_color_t", "acme_list_point_t", "acme_list_i64_t",
        ], Api.Handles.Select(h => h.Name));
        Assert.Equal("A shape.\nIt has an origin & a <colour>.", Api.Handles[0].Doc);
        Assert.Equal("A list of acme_point_t (the library's own, not a copy): give it back with acme_release.", Api.Handles.Single(h => h.Name == "acme_list_point_t").Doc);
        Assert.Equal("A list of const char (the library's own, not a copy): give it back with acme_release.", Api.Handles.Single(h => h.Name == "acme_list_str_t").Doc);
        // A static class and a generic one are no handles; the generic one is said.
        Assert.DoesNotContain(Api.Handles, h => h.Name is "acme_tools_t" or "acme_box_t");
        Assert.Equal([LeftOut("Acme.Box", "generic types are not offered to C yet")], Warnings("Acme.Box"));
    }

    // ── Constants ──

    [Fact]
    public void Integer_and_bool_constants_are_defined_and_the_others_said()
    {
        Assert.Equal(
        [
            new CConstant("ACME_SHAPE_SIDES", "4", "How many sides."), new CConstant("ACME_SHAPE_CLOSED", "1", null),
            new CConstant("ACME_SHAPE_HUGE", "1", null), new CConstant("ACME_MAX_SHAPES", "64", null),
        ], Api.Constants);
        const string Why = "only integer and bool constants are defined in C";
        Assert.Equal([LeftOut("Acme.Shape.Label", Why)], Warnings("Acme.Shape.Label"));
        Assert.Equal([LeftOut("Acme.Shape.Ratio", Why)], Warnings("Acme.Shape.Ratio"));
        Assert.Equal([LeftOut("Acme.Shape.Initial", Why)], Warnings("Acme.Shape.Initial"));
        // A constant of a value type that C does not see is not said twice (its type already was).
        Assert.Empty(Warnings("Acme.Nothing.Size"));
    }

    // ── How values cross ──

    [Fact]
    public void A_value_goes_in_by_pointer_and_comes_out_through_one()
    {
        Assert.Equal("acme_shape_t acme_shape_new(const acme_point_t *origin, acme_error_t *error)", Signature("acme_shape_new"));
        Assert.Equal("void acme_shape_move(acme_shape_t self, const acme_point_t *by, acme_point_t *result, acme_error_t *error)", Signature("acme_shape_move"));
        Assert.Equal("void acme_shape_paint(acme_shape_t self, const acme_pixel_t *pixel, const acme_number_t *number, acme_pixel_t *result, acme_error_t *error)", Signature("acme_shape_paint"));
        Assert.Equal("void acme_origin(acme_point_t *result, acme_error_t *error)", Signature("acme_origin"));
        var move = Export("acme_shape_move");
        Assert.Equal((ExportRole.Method, "Moves it.", "Acme.Shape.Move(Point)"), (move.Role, move.Doc, move.Source));
        Assert.Equal("Acme.Shape.Move", move.Member!.SourceName);
        Assert.Equal([("self", CrossKind.Handle), ("by", CrossKind.Value)], move.Arguments.Select(a => (a.Name, a.Cross.Kind)));
        Assert.Equal((CrossKind.Value, "acme_point_t", "Acme.Point"), (move.Returns!.Kind, move.Returns.C, move.Returns.Target!.SourceName));
        // NULL for the value is an error of the library's, not a crash.
        Assert.Equal(["`self` of Acme.Shape.Move(Point) is null", "`by` of Acme.Shape.Move(Point) is null"], Refusals("acme_shape_move"));
        var constructor = Export("acme_shape_new");
        Assert.Equal((ExportRole.Constructor, "A shape at a place.", "Acme.Shape.new(Point)"), (constructor.Role, constructor.Doc, constructor.Source));
        Assert.Equal(CrossKind.Handle, constructor.Returns!.Kind);
    }

    [Fact]
    public void Text_and_objects_that_may_be_null_are_NULL_and_0()
    {
        Assert.Equal("char *acme_shape_describe(acme_shape_t self, const char *prefix, size_t prefix_length, acme_error_t *error)", Signature("acme_shape_describe"));
        Assert.Equal("acme_shape_t acme_shape_nearest(acme_shape_t self, acme_shape_t other, acme_error_t *error)", Signature("acme_shape_nearest"));
        var describe = Export("acme_shape_describe");
        var prefix = describe.Arguments[1].Cross;
        Assert.Equal((CrossKind.Text, true, "const char *"), (prefix.Kind, prefix.Nullable, prefix.C));
        Assert.IsType<NullableType>(prefix.Library);
        Assert.Equal((CrossKind.Text, true), (describe.Returns!.Kind, describe.Returns.Nullable));
        // Nothing to refuse but a null `self`: NULL text is null, and null comes back as NULL.
        Assert.Equal(["`self` of Acme.Shape.Describe(str?) is null"], Refusals("acme_shape_describe"));
        var conditionals = Nodes(Work("acme_shape_describe").Body).OfType<ConditionalExpr>().ToList();
        Assert.Contains(conditionals, c => c.Then is ConvertExpr { Kind: ConversionKind.Wrap, Value: CallExpr } && c.Else is LiteralExpr { Value: NullConstant });
        Assert.Contains(conditionals, c => c.Then is ConvertExpr { Kind: ConversionKind.Pointer } && c.Else is CallExpr);

        var other = Export("acme_shape_nearest").Arguments[1].Cross;
        Assert.Equal((CrossKind.Handle, true, "Acme.Shape"), (other.Kind, other.Nullable, other.Target!.SourceName));
        Assert.Equal(["`self` of Acme.Shape.Nearest(Shape?) is null"], Refusals("acme_shape_nearest"));
        // Text that must be there takes no check (the library reads what the pointer and the length say).
        Assert.Equal("void acme_shape_set_name(acme_shape_t self, const char *value, size_t value_length, acme_error_t *error)", Signature("acme_shape_set_name"));
        Assert.False(Export("acme_shape_set_name").Arguments[1].Cross.Nullable);
    }

    [Fact]
    public void An_optional_goes_in_as_a_pointer_or_NULL_and_comes_out_as_whether_there_is_one()
    {
        Assert.Equal("bool acme_shape_scale(acme_shape_t self, const double *factor, const acme_color_t *tint, const acme_point_t *around, int32_t *result, acme_error_t *error)",
            Signature("acme_shape_scale"));
        Assert.Equal("bool acme_shape_centre(acme_shape_t self, acme_point_t *result, acme_error_t *error)", Signature("acme_shape_centre"));
        var scale = Export("acme_shape_scale");
        Assert.Equal([CrossKind.Handle, CrossKind.Optional, CrossKind.Optional, CrossKind.Optional], scale.Arguments.Select(a => a.Cross.Kind));
        Assert.Equal([CrossKind.Number, CrossKind.Enum, CrossKind.Value], scale.Arguments.Skip(1).Select(a => a.Cross.Element!.Kind));
        Assert.Equal((CrossKind.Optional, CrossKind.Number, "int32_t"), (scale.Returns!.Kind, scale.Returns.Element!.Kind, scale.Returns.C));
        Assert.Equal(["`self` of Acme.Shape.Scale(f64?, Color?, Point?) is null"], Refusals("acme_shape_scale"));
        // Each optional argument: the value behind the pointer when it is not NULL, else null.
        var optionals = Nodes(Work("acme_shape_scale").Body).OfType<ConditionalExpr>()
            .Where(c => c.Then is ConvertExpr { Kind: ConversionKind.Wrap, Value: DerefExpr { Pointer: ParamExpr } } && c.Else is LiteralExpr { Value: NullConstant }).ToList();
        Assert.Equal([1, 2, 3], optionals.Select(c => ((ParamExpr)((DerefExpr)((ConvertExpr)c.Then).Value).Pointer).Parameter));
        Assert.Equal(CrossKind.Value, Export("acme_shape_centre").Returns!.Element!.Kind);
    }

    [Fact]
    public void An_array_goes_in_as_a_pointer_and_a_count_and_comes_out_as_a_block_and_its_count()
    {
        Assert.Equal("acme_point_t *acme_shape_outline(acme_shape_t self, const acme_point_t *corners, size_t corners_count, const double *weights, size_t weights_count, " +
            "const acme_color_t *tints, size_t tints_count, size_t *result_count, acme_error_t *error)", Signature("acme_shape_outline"));
        Assert.Equal("int32_t acme_i_summer_sum(acme_i_summer_t self, const int32_t *values, size_t values_count, acme_error_t *error)", Signature("acme_i_summer_sum"));
        Assert.Equal(["`self` of Acme.Shape.Outline(Point[], f64[], Color[]) is null", "`corners` of Acme.Shape.Outline(Point[], f64[], Color[]) is null",
            "`weights` of Acme.Shape.Outline(Point[], f64[], Color[]) is null", "`tints` of Acme.Shape.Outline(Point[], f64[], Color[]) is null"], Refusals("acme_shape_outline"));
        // An array of arrays, or of more than one dimension, does not cross.
        Assert.Equal([LeftOut("Acme.Shape.Matrix(f64[])", "its parameter `cells` is a f64[], which does not cross to C yet")], Warnings("Acme.Shape.Matrix"));
    }

    [Fact]
    public void A_pointer_crosses_as_it_is_typed_where_C_can_name_what_it_points_to()
    {
        Assert.Equal("acme_point_t *acme_shape_poke(acme_shape_t self, acme_point_t *at, const acme_point_t *from, void *deep, void *call, void *raw, const uint8_t *bytes, acme_error_t *error)",
            Signature("acme_shape_poke"));
        var poke = Export("acme_shape_poke");
        Assert.All(poke.Arguments.Skip(1), a => Assert.Equal(CrossKind.Pointer, a.Cross.Kind));
        Assert.Equal(CrossKind.Pointer, poke.Returns!.Kind);
        // To a value C sees: the struct it is.
        Assert.Equal("Acme.Point", poke.Arguments[1].Cross.Target!.SourceName);
        Assert.Equal("Acme.Point", poke.Arguments[2].Cross.Target!.SourceName);
        Assert.Null(poke.Arguments[3].Cross.Target);
        // A C function is an untyped pointer for C; the library still takes its own type.
        var call = poke.Arguments[4].Cross;
        Assert.Equal(new NativeFuncType([Library.I32], Library.I32), call.Library);
        Assert.Equal(new PointerType(Library.Void), call.Abi);
        Assert.Contains(Nodes(Work("acme_shape_poke").Body).OfType<ConvertExpr>(), c => c.Kind == ConversionKind.Pointer && c.Type is NativeFuncType && c.Value is ParamExpr { Parameter: 4 });
        // A pointer to a pointer is void* for C and converted to the library's.
        Assert.Contains(Nodes(Work("acme_shape_poke").Body).OfType<ConvertExpr>(), c => c.Kind == ConversionKind.Pointer && c.Type is PointerType { Target: PointerType } && c.Value is ParamExpr { Parameter: 3 });
        // No check: a pointer may be NULL.
        Assert.Equal(["`self` of " + poke.Source + " is null"], Refusals("acme_shape_poke"));

        // A pointer to a value C does not see, and a pointer to const pointers.
        Assert.Equal("const void *acme_shape_peek(acme_shape_t self, void *hidden, acme_error_t *error)", Signature("acme_shape_peek"));
        Assert.Equal("void *acme_shape_entry(acme_shape_t self, acme_error_t *error)", Signature("acme_shape_entry"));
        // A pointer to values in a row: void* for C; in the shims the values are named by reference to the library.
        Assert.Equal("void acme_shape_blocks(acme_shape_t self, void *pairs, acme_error_t *error)", Signature("acme_shape_blocks"));
        var pairs = Assert.IsType<InlineArrayType>(Assert.IsType<PointerType>(Export("acme_shape_blocks").Arguments[1].Cross.Library).Target);
        Assert.Equal(2, pairs.Count);
        Assert.False(Assert.IsType<NamedType>(pairs.Element).Type.IsDefinition);
        Assert.Equal(new TypeRef(Shims.References.FindIndex(r => r.Name == "Acme"), "Acme", "Point", 0), Shims.TypeRefs[((NamedType)pairs.Element).Type.Index]);
    }

    [Fact]
    public void A_result_that_does_not_cross_leaves_the_method_out()
    {
        var warning = Assert.Single(Warnings("Acme.Shape.Grid()"));
        Assert.StartsWith("warning PG0202: `Acme.Shape.Grid()`: its result is a ", warning);
        Assert.EndsWith(", which does not cross to C yet; it is left out of the C library", warning);
        Assert.DoesNotContain(Api.Exports, e => e.Name == "acme_shape_grid");
        // The reference to the method was made, with its result as the shims write it.
        Assert.Contains(Shims.MemberRefs, r => r.Name == "Grid" && r.Result.Equals(new InlineArrayType(Library.I32, 4)));
        Assert.Equal([LeftOut("Acme.Shape.Convert()", "generic methods are not offered to C yet")], Warnings("Acme.Shape.Convert"));
    }

    // ── Callbacks ──

    [Fact]
    public void A_function_the_library_takes_is_a_C_function_its_context_and_its_release()
    {
        Assert.Equal("void acme_shape_on_move(acme_shape_t self, acme_fn_point_color_str_shape_opt_shape_bool_void_t handler, void *handler_context, acme_release_t handler_release, acme_error_t *error)",
            Signature("acme_shape_on_move"));
        Assert.Equal("void acme_shape_count(acme_shape_t self, acme_fn_i32_t counter, void *counter_context, acme_release_t counter_release, acme_fn_str_t namer, void *namer_context, " +
            "acme_release_t namer_release, acme_fn_bool_bool_t test, void *test_context, acme_release_t test_release, acme_fn_shape_t maker, void *maker_context, acme_release_t maker_release, acme_error_t *error)",
            Signature("acme_shape_count"));
        Assert.Equal(
        [
            "acme_fn_point_color_str_shape_opt_shape_bool_void_t", "acme_fn_i32_color_t", "acme_fn_str_opt_shape_t", "acme_fn_i32_t", "acme_fn_str_t", "acme_fn_bool_bool_t",
            "acme_fn_shape_t", "acme_fn_i32_void_t",
        ], Api.Callbacks.Select(c => c.Name));
        Assert.Equal(Enumerable.Range(0, 8), Api.Callbacks.Select(c => c.Index));
        var onMove = Api.Callbacks[0];
        Assert.Equal([CrossKind.Value, CrossKind.Enum, CrossKind.Text, CrossKind.Handle, CrossKind.Handle, CrossKind.Number], onMove.Arguments.Select(a => a.Kind));
        Assert.Equal([false, false, false, false, true, false], onMove.Arguments.Select(a => a.Nullable));
        Assert.Equal(CrossKind.Void, onMove.Result.Kind);
        var handler = Export("acme_shape_on_move").Arguments[1].Cross;
        Assert.Equal((CrossKind.Function, false), (handler.Kind, handler.Nullable));
        Assert.Same(onMove, handler.Callback);
        // A function that must be there is checked; one that may be null is not.
        Assert.Equal(["`self` of Acme.Shape.OnMove(func<Point, Color, str, Shape, Shape?, bool> : void) is null", "`handler` of Acme.Shape.OnMove(func<Point, Color, str, Shape, Shape?, bool> : void) is null"],
            Refusals("acme_shape_on_move"));
    }

    [Fact]
    public void A_function_that_may_be_null_is_null_when_C_gives_no_function()
    {
        Assert.Equal("void acme_shape_later(acme_shape_t self, acme_fn_i32_void_t handler, void *handler_context, acme_release_t handler_release, acme_error_t *error)", Signature("acme_shape_later"));
        var handler = Export("acme_shape_later").Arguments[1].Cross;
        Assert.Equal((CrossKind.Function, true, "acme_fn_i32_void_t"), (handler.Kind, handler.Nullable, handler.C));
        Assert.IsType<FuncType>(Assert.IsType<NullableType>(handler.Library).Inner);
        Assert.Same(Api.Callbacks[7], handler.Callback);
        Assert.Equal(["`self` of Acme.Shape.Later(func<i32> : void?) is null"], Refusals("acme_shape_later"));
        Assert.Contains(Nodes(Work("acme_shape_later").Body).OfType<ConditionalExpr>(),
            c => c.Then is ConvertExpr { Kind: ConversionKind.Wrap, Value: LambdaExpr } && c.Else is LiteralExpr { Value: NullConstant } && c.Type is NullableType);
    }

    [Fact]
    public void Each_callback_type_is_a_class_of_the_shims_that_calls_out()
    {
        for (int i = 0; i < 8; i++)
        {
            var callback = ShimType("Callback" + i);
            Assert.Equal(("$Polyglot", TypeFlags.Final | TypeFlags.Unsafe), (callback.Namespace, callback.Flags));
            Assert.Equal(["fn", "context", "release"], callback.Fields.Select(f => f.Name));
            Assert.Equal(["Invoke", "destroy"], callback.Methods.Select(m => m.Name));
            Assert.IsType<NativeFuncType>(callback.Fields[0].Type);
        }
        // OnMove's: a value by pointer, an enum as its number, text as a pointer and a length, objects as handles, a bool.
        var native = (NativeFuncType)ShimType("Callback0").Fields[0].Type;
        Assert.Equal(9, native.Parameters.Length);
        Assert.Equal(new PointerType(Library.Void), native.Parameters[0]);
        Assert.True(native.Parameters[1] is PointerType { Mutable: false, Target: NamedType });
        Assert.Equal(Library.I32, native.Parameters[2]);
        Assert.Equal([Library.U64, Library.U64, Library.U64, Library.Bool, new PointerType(Library.U64)], native.Parameters[4..]);
        Assert.Equal(Library.Void, native.Result);
        var invoke = ShimType("Callback0").Methods[0];
        Assert.Equal(["a0", "a1", "a2", "a3", "a4", "a5"], invoke.Parameters.Select(p => p.Name));
        // The value is copied to a local whose address is given; the text to native memory, freed after the call.
        Assert.Equal(["$error", "$value0", "$text2", "$failure"], invoke.Body!.Locals.Select(l => l.Name));
        Assert.Contains(Nodes(invoke.Body).OfType<InvokeExpr>(), call => call.Arguments.Length == 9 && call.Arguments[1] is AddressOfExpr { Place: LocalExpr { Local: 1 } }
            && call.Arguments[2] is ConvertExpr { Kind: ConversionKind.Enum } && call.Arguments[^1] is AddressOfExpr { Place: LocalExpr { Local: 0 } });
        Assert.IsType<ReturnStmt>(invoke.Body.Block.Statements[^1]);
        Assert.Null(((ReturnStmt)invoke.Body.Block.Statements[^1]).Value);
    }

    [Fact]
    public void What_a_callback_gives_comes_back_as_the_librarys_own()
    {
        Expr Returned(int callback) => ((ReturnStmt)ShimType("Callback" + callback).Methods[0].Body!.Block.Statements[^1]).Value!;
        // An enum: from its number.
        var chosen = Assert.IsType<ConvertExpr>(Returned(1));
        Assert.Equal(ConversionKind.Enum, chosen.Kind);
        Assert.IsType<NamedType>(chosen.Type);
        Assert.Equal(Library.I32, ((NativeFuncType)ShimType("Callback1").Fields[0].Type).Result);
        // An object that may be null: the handle 0 is null.
        var found = Assert.IsType<ConditionalExpr>(Returned(2));
        Assert.True(found.Then is LiteralExpr { Value: NullConstant });
        Assert.True(found.Else is ConvertExpr { Kind: ConversionKind.Wrap, Value: ConvertExpr { Kind: ConversionKind.Downcast } });
        Assert.IsType<NullableType>(found.Type);
        Assert.Equal(Library.U64, ((NativeFuncType)ShimType("Callback2").Fields[0].Type).Result);
        // A number as it is; text as a string the other language made (a handle); an object from its handle.
        Assert.IsType<LocalExpr>(Returned(3));
        Assert.Equal(["$error", "$result", "$failure", "$string"], ShimType("Callback4").Methods[0].Body!.Locals.Select(l => l.Name));
        Assert.Equal(Library.U64, ((NativeFuncType)ShimType("Callback4").Fields[0].Type).Result);
        Assert.Equal(Library.Bool, ((NativeFuncType)ShimType("Callback5").Fields[0].Type).Result);
        Assert.True(Returned(6) is ConvertExpr { Kind: ConversionKind.Downcast, Value: CallExpr });
    }

    [Fact]
    public void A_function_over_what_does_not_call_out_is_no_callback()
    {
        const string Why = "its parameter `visitor` is a func<i32[]> : void, which does not cross to C yet";
        Assert.Equal([LeftOut("Acme.Shape.Each(func<i32[]> : void)", Why)], Warnings("Acme.Shape.Each"));
        Assert.Equal([LeftOut("Acme.Inner.Each(func<i32[]> : void)", Why)], Warnings("Acme.Inner.Each"));
        Assert.DoesNotContain(Api.Callbacks, c => c.Name.Contains("array"));
    }

    // ── Lists ──

    [Fact]
    public void A_list_is_a_handle_with_functions_of_its_own()
    {
        Assert.Equal("acme_list_point_t acme_shape_corners(acme_shape_t self, acme_list_str_t names, acme_list_shape_t shapes, acme_list_color_t tints, acme_error_t *error)", Signature("acme_shape_corners"));
        Assert.Equal("int64_t acme_sum(acme_list_i64_t values, acme_error_t *error)", Signature("acme_sum"));
        var corners = Export("acme_shape_corners");
        Assert.Equal([CrossKind.Text, CrossKind.Handle, CrossKind.Enum], corners.Arguments.Skip(1).Select(a => a.Cross.List!.Element.Kind));
        Assert.Equal(("acme_list_point_t", "point", CrossKind.Value), (corners.Returns!.List!.Name, corners.Returns.List.Word, corners.Returns.List.Element.Kind));
        Assert.Equal(
        [
            ("acme_list_point_t acme_list_point_new(acme_error_t *error)", ExportRole.ListNew),
            ("int32_t acme_list_point_count(acme_list_point_t list, acme_error_t *error)", ExportRole.ListCount),
            ("void acme_list_point_get(acme_list_point_t list, int32_t index, acme_point_t *result, acme_error_t *error)", ExportRole.ListGet),
            ("void acme_list_point_set(acme_list_point_t list, int32_t index, const acme_point_t *value, acme_error_t *error)", ExportRole.ListSet),
            ("void acme_list_point_add(acme_list_point_t list, const acme_point_t *value, acme_error_t *error)", ExportRole.ListAdd),
            ("void acme_list_point_remove_at(acme_list_point_t list, int32_t index, acme_error_t *error)", ExportRole.ListRemoveAt),
            ("void acme_list_point_clear(acme_list_point_t list, acme_error_t *error)", ExportRole.ListClear),
        ], Api.Exports.Where(e => e.List?.Name == "acme_list_point_t").Select(e => (Signature(e.Name), e.Role)));
        Assert.Equal("char *acme_list_str_get(acme_list_str_t list, int32_t index, acme_error_t *error)", Signature("acme_list_str_get"));
        Assert.Equal("void acme_list_str_add(acme_list_str_t list, const char *value, size_t value_length, acme_error_t *error)", Signature("acme_list_str_add"));
        Assert.Equal("acme_shape_t acme_list_shape_get(acme_list_shape_t list, int32_t index, acme_error_t *error)", Signature("acme_list_shape_get"));
        Assert.Equal("void acme_list_color_set(acme_list_color_t list, int32_t index, acme_color_t value, acme_error_t *error)", Signature("acme_list_color_set"));
        Assert.Equal(("List<point>.At(i32)", "The item at `index` (an error past the end)."), (Export("acme_list_point_get").Source, Export("acme_list_point_get").Doc));
        Assert.Equal(["`list` of List<point> is null", "`value` of List<point> is null"], Refusals("acme_list_point_add"));
    }

    [Fact]
    public void A_list_of_what_is_no_element_does_not_cross()
    {
        Assert.Equal([LeftOut("Acme.Shape.Sparse(List<i32?>)", "its parameter `items` is a List<i32?>, which does not cross to C yet")], Warnings("Acme.Shape.Sparse"));
        // A list that names no item type.
        Assert.Equal([LeftOut("Acme.Shape.Bare(List)", "its parameter `items` is a List, which does not cross to C yet")], Warnings("Acme.Shape.Bare"));
        Assert.DoesNotContain(Api.Handles, h => h.Name.Contains("opt"));
    }

    // ── Members ──

    [Fact]
    public void Properties_and_fields_are_getters_and_setters_where_they_can_be_written()
    {
        Assert.Equal("double acme_shape_get_area(acme_shape_t self, acme_error_t *error)", Signature("acme_shape_get_area"));
        Assert.DoesNotContain(Api.Exports, e => e.Name == "acme_shape_set_area");
        Assert.Equal("char *acme_shape_get_name(acme_shape_t self, acme_error_t *error)", Signature("acme_shape_get_name"));
        Assert.Equal("acme_color_t acme_shape_get_tint(acme_shape_t self, acme_error_t *error)", Signature("acme_shape_get_tint"));
        Assert.Equal("void acme_shape_set_tint(acme_shape_t self, acme_color_t value, acme_error_t *error)", Signature("acme_shape_set_tint"));
        // A static property takes no `self`.
        Assert.Equal("acme_shape_t acme_shape_get_default(acme_error_t *error)", Signature("acme_shape_get_default"));
        Assert.Equal("void acme_shape_set_default(acme_shape_t value, acme_error_t *error)", Signature("acme_shape_set_default"));
        // Fields of a class: one that can be written, one that cannot.
        Assert.Equal("double acme_shape_get_weight(acme_shape_t self, acme_error_t *error)", Signature("acme_shape_get_weight"));
        Assert.Equal("void acme_shape_set_weight(acme_shape_t self, double value, acme_error_t *error)", Signature("acme_shape_set_weight"));
        Assert.Equal("int32_t acme_shape_get_id(acme_shape_t self, acme_error_t *error)", Signature("acme_shape_get_id"));
        Assert.DoesNotContain(Api.Exports, e => e.Name == "acme_shape_set_id");
        var area = Export("acme_shape_get_area");
        Assert.Equal((ExportRole.Getter, "How much it covers.", "Acme.Shape.Area"), (area.Role, area.Doc, area.Source));
        Assert.Equal(ExportRole.Setter, Export("acme_shape_set_tint").Role);
        Assert.Null(Export("acme_shape_set_tint").Returns);
        Assert.Equal([("self", CrossKind.Handle), ("value", CrossKind.Enum)], Export("acme_shape_set_tint").Arguments.Select(a => (a.Name, a.Cross.Kind)));
    }

    [Fact]
    public void A_structs_instance_fields_are_the_struct_itself_and_its_static_ones_functions()
    {
        Assert.Equal("int32_t acme_pixel_get_count(acme_error_t *error)", Signature("acme_pixel_get_count"));
        Assert.Equal(["acme_pixel_get_count"], Api.Exports.Where(e => e.Name.StartsWith("acme_pixel_") || e.Name.StartsWith("acme_point_") || e.Name.StartsWith("acme_number_")).Select(e => e.Name));
    }

    [Fact]
    public void What_C_has_no_form_for_yet_is_said_member_by_member()
    {
        Assert.Equal([LeftOut("Acme.Shape.this[](i32)", "indexers are not offered to C yet")], Warnings("Acme.Shape.this[]"));
        Assert.Equal([LeftOut("Acme.Shape.Changed", "events are not offered to C yet")], Warnings("Acme.Shape.Changed"));
        Assert.Equal([LeftOut("Acme.Shape.operator +(Shape, Shape)", "operators are not offered to C yet")], Warnings("Acme.Shape.operator +"));
        // An operator with no name in C is left out by the model, and not said again here.
        Assert.Equal(["warning PG0104: `Acme.Shape.operator <=>(Shape, Shape)` has no form in c, csharp, python, java, typescript: it is left out there"], Warnings("Acme.Shape.operator <=>"));
        Assert.Equal(21, Model.Diagnostics.Count);
        Assert.False(Model.HasErrors);
    }

    [Fact]
    public void A_class_without_a_constructor_gets_one_and_a_static_class_none()
    {
        Assert.Equal("acme_canvas_t acme_canvas_new(acme_error_t *error)", Signature("acme_canvas_new"));
        var made = Export("acme_canvas_new");
        Assert.Equal((ExportRole.Constructor, "A new Canvas.", "Acme.Canvas.new()"), (made.Role, made.Doc, made.Source));
        Assert.Null(made.Member);
        Assert.Equal("Acme.Canvas", made.Owner!.SourceName);
        Assert.Equal("int32_t acme_tools_version(acme_error_t *error)", Signature("acme_tools_version"));
        Assert.DoesNotContain(Api.Exports, e => e.Name is "acme_tools_new" or "acme_shape_new_0" or "acme_i_root_new");
        // A class that declares its constructor has only that one.
        Assert.Equal("acme_circle_t acme_circle_new(double radius, acme_error_t *error)", Signature("acme_circle_new"));
    }

    // ── Interfaces implemented outside ──

    [Fact]
    public void An_interface_of_methods_that_call_out_can_be_implemented_in_another_language()
    {
        Assert.Equal(["Acme.IRoot", "Acme.ILeft", "Acme.IRight", "Acme.IVisitor"], Api.Foreigns.Select(f => f.Interface.SourceName));
        Assert.Equal(Enumerable.Range(0, 4), Api.Foreigns.Select(f => f.Index));
        Assert.Equal("acme_i_root_t acme_i_root_new_foreign(acme_i_root_id_fn_t id, void *context, acme_release_t release, acme_error_t *error)", Signature("acme_i_root_new_foreign"));
        // Its own methods, then those of the interfaces it extends: one reached twice (IRoot) is there once; a static method is not the object's.
        var visitor = Api.Foreigns[3];
        Assert.Equal("acme_i_visitor_new_foreign", visitor.Function);
        Assert.Equal(["Acme.IVisitor.Visit", "Acme.IVisitor.Done", "Acme.ILeft.Left", "Acme.IRoot.Id", "Acme.IRight.Right"], visitor.Methods.Select(m => m.Member.SourceName));
        Assert.Equal(["acme_i_visitor_visit_fn_t", "acme_i_visitor_done_fn_t", "acme_i_left_left_fn_t", "acme_i_root_id_fn_t", "acme_i_right_right_fn_t"], visitor.Methods.Select(m => m.Fn.Name));
        Assert.Equal("acme_i_visitor_t acme_i_visitor_new_foreign(acme_i_visitor_visit_fn_t visit, acme_i_visitor_done_fn_t done, acme_i_left_left_fn_t left, acme_i_root_id_fn_t id, " +
            "acme_i_right_right_fn_t right, void *context, acme_release_t release, acme_error_t *error)", Signature("acme_i_visitor_new_foreign"));
        var made = Export("acme_i_visitor_new_foreign");
        Assert.Equal((ExportRole.ForeignNew, "Acme.IVisitor implemented outside"), (made.Role, made.Source));
        Assert.Equal("A IVisitor made of functions of another language: one for each method (with `context` first), and the release the library calls with the context when it lets the object go.", made.Doc);
        Assert.Same(visitor.Interface, made.Owner);
        Assert.Equal([CrossKind.Handle, CrossKind.Number], visitor.Methods[0].Fn.Arguments.Select(a => a.Kind));
        Assert.Equal((CrossKind.Handle, true), (visitor.Methods[0].Fn.Result.Kind, visitor.Methods[0].Fn.Result.Nullable));
        Assert.Equal(CrossKind.Text, visitor.Methods[2].Fn.Result.Kind);
        Assert.Equal(CrossKind.Enum, visitor.Methods[4].Fn.Result.Kind);
        // The interface's own functions are there too: what C calls on an object of the library.
        Assert.Equal("acme_shape_t acme_i_visitor_visit(acme_i_visitor_t self, acme_shape_t shape, bool visible, acme_error_t *error)", Signature("acme_i_visitor_visit"));
        Assert.Equal("acme_i_visitor_t acme_i_visitor_make(acme_error_t *error)", Signature("acme_i_visitor_make"));
    }

    [Fact]
    public void The_object_made_for_an_interface_is_a_class_of_the_shims_with_a_function_for_each_method()
    {
        var foreign = ShimType("Foreign3");
        Assert.Equal(("$Polyglot", TypeFlags.Final | TypeFlags.Unsafe), (foreign.Namespace, foreign.Flags));
        var implemented = Assert.IsType<NamedType>(Assert.Single(foreign.Interfaces));
        Assert.Equal("IVisitor", Shims.TypeRefs[implemented.Type.Index].Name);
        Assert.Equal(["fn0", "fn1", "fn2", "fn3", "fn4", "context", "release"], foreign.Fields.Select(f => f.Name));
        Assert.Equal(["Visit", "Done", "Left", "Id", "Right", "destroy"], foreign.Methods.Select(m => m.Name));
        Assert.All(foreign.Methods.Take(5), m => Assert.Equal(MethodFlags.Unsafe | MethodFlags.Virtual, m.Flags));
        Assert.Equal(["shape", "visible"], foreign.Methods[0].Parameters.Select(p => p.Name));
        // `Left` takes a value: copied, its address given; and gives text: a string the other language made.
        Assert.Equal(["$error", "$value2", "$result", "$failure", "$string"], foreign.Methods[2].Body!.Locals.Select(l => l.Name));
        Assert.Equal(["Foreign0", "Foreign1", "Foreign2", "Foreign3"], Shims.Types.Where(t => t.Name.StartsWith("Foreign")).Select(t => t.Name));
        // foreign_context tells each of them from the library's own objects.
        Assert.Equal(4, Nodes(Work("acme_foreign_context").Body).OfType<IsExpr>().Count());
    }

    [Fact]
    public void An_interface_with_a_property_a_base_C_does_not_see_or_a_method_that_does_not_call_out_is_the_librarys_alone()
    {
        Assert.DoesNotContain(Api.Exports, e => e.Name is "acme_i_sized_new_foreign" or "acme_i_child_new_foreign" or "acme_i_summer_new_foreign");
        // They are still handles with their functions.
        Assert.Equal("int32_t acme_i_sized_get_size(acme_i_sized_t self, acme_error_t *error)", Signature("acme_i_sized_get_size"));
        Assert.Equal("void acme_i_sized_set_size(acme_i_sized_t self, int32_t value, acme_error_t *error)", Signature("acme_i_sized_set_size"));
        Assert.Equal("void acme_i_child_play(acme_i_child_t self, acme_error_t *error)", Signature("acme_i_child_play"));
        // An interface that is not public is not offered at all.
        Assert.DoesNotContain(Api.Handles, h => h.Name == "acme_i_secret_t");
    }

    [Fact]
    public void An_object_of_an_interface_crosses_as_its_handle()
    {
        Assert.Equal("void acme_circle_walk(acme_circle_t self, acme_i_visitor_t visitor, acme_i_visitor_t other, acme_i_sized_t sized, acme_error_t *error)", Signature("acme_circle_walk"));
        var walk = Export("acme_circle_walk");
        Assert.Equal([false, false, true, false], walk.Arguments.Select(a => a.Cross.Nullable));
        Assert.Equal(["Acme.Circle", "Acme.IVisitor", "Acme.IVisitor", "Acme.ISized"], walk.Arguments.Select(a => a.Cross.Target!.SourceName));
        Assert.Equal(["`self` of Acme.Circle.Walk(IVisitor, IVisitor?, ISized) is null", "`visitor` of Acme.Circle.Walk(IVisitor, IVisitor?, ISized) is null",
            "`sized` of Acme.Circle.Walk(IVisitor, IVisitor?, ISized) is null"], Refusals("acme_circle_walk"));
    }
}
