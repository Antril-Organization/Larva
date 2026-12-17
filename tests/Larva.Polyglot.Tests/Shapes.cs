using Larva.Hir;
using static Larva.Polyglot.Tests.Declare;

namespace Larva.Polyglot.Tests;

/// <summary>
/// <c>Acme</c>, a library of shapes that uses every way a value crosses to C: numbers, enums, text, objects, values
/// (plain, packed, unions), optionals, arrays, lists, pointers, callbacks and interfaces another language implements;
/// and, beside each, what does not cross yet.
/// </summary>
internal static class Shapes
{
    public static Library Build()
    {
        var acme = new Library();
        var str = acme.Str;

        var color = acme.Enum("Color", Library.I32, ("Red", 0), ("Green", 1), ("DarkBlue", 2));
        acme.Assembly.Types[^1].Doc = "A colour.";
        // A bitflag enum over a byte, its members' values written as plain integers.
        var flags = acme.Add("Flags", TypeKind.Bitflags, (t, self) =>
        {
            t.Underlying = Library.U8;
            t.AddField(new FieldDef("None", self) { Flags = FieldFlags.Const | FieldFlags.Static, Value = new IntegerConstant(0, Primitive.U8) });
            t.AddField(new FieldDef("Filled", self) { Flags = FieldFlags.Const | FieldFlags.Static, Value = new IntegerConstant(1, Primitive.U8), Doc = "Painted inside." });
            t.AddField(new FieldDef("Dashed", self) { Flags = FieldFlags.Const | FieldFlags.Static, Value = new EnumConstant(self, 2) });
        });
        // An enum C has no integer type for.
        acme.Add("Wide", TypeKind.Enum, (t, self) =>
        {
            t.Underlying = HirType.Of(Primitive.I128);
            t.AddField(new FieldDef("One", self) { Flags = FieldFlags.Const | FieldFlags.Static, Value = new EnumConstant(self, 1) });
        });

        var point = acme.Struct("Point", (t, _) =>
        {
            t.Doc = "A place.";
            t.AddField(new FieldDef("X", Library.F64) { Doc = "Across." });
            t.AddField(new FieldDef("Y", Library.F64));
        });
        // Packed to 1, as large as 64 bytes (its fields need 53): a byte, a number, four bytes in a row, pointers, and a field no one sees.
        var pixel = acme.Struct("Pixel", (t, self) =>
        {
            t.Attributes.Add(acme.ValueLayout(isExplicit: false, pack: 1, size: 64));
            t.AddField(new FieldDef("Tag", Library.U8));
            t.AddField(new FieldDef("Tint", color));
            t.AddField(new FieldDef("Name", new InlineArrayType(Library.U8, 4)));
            t.AddField(new FieldDef("Origin", new PointerType(point)));
            t.AddField(new FieldDef("Raw", new PointerType(Library.Void)));
            t.AddField(new FieldDef("Bytes", new PointerType(Library.U8, Mutable: false)));
            t.AddField(new FieldDef("Next", new PointerType(new PointerType(Library.I32))));
            t.AddField(new FieldDef("Draw", new NativeFuncType([Library.I32], Library.Void)));
            t.AddField(new FieldDef("secretKey", Library.I32) { Access = Access.Private });
            t.AddField(new FieldDef("Count", Library.I32) { Flags = FieldFlags.Static });
        });
        // A union: every member at 0, sixteen bytes.
        var number = acme.Struct("Number", (t, _) =>
        {
            t.Attributes.Add(acme.ValueLayout(isExplicit: true, size: 16));
            t.AddField(new FieldDef("Whole", Library.I64) { Attributes = [acme.FieldOffset(0)] });
            t.AddField(new FieldDef("Real", Library.F64) { Attributes = [acme.FieldOffset(0)] });
            t.AddField(new FieldDef("At", point) { Attributes = [acme.FieldOffset(0)] });
        });
        // Values C cannot hold: members that overlap elsewhere than at 0, text inside, nothing inside, not public.
        var overlap = acme.Struct("Overlap", (t, _) =>
        {
            t.Attributes.Add(acme.ValueLayout(isExplicit: true));
            t.AddField(new FieldDef("Low", Library.I32) { Attributes = [acme.FieldOffset(0)] });
            t.AddField(new FieldDef("High", Library.I32) { Attributes = [acme.FieldOffset(4)] });
        });
        acme.Struct("Named", (t, _) => t.AddField(new FieldDef("Name", str)));
        acme.Struct("Nothing", (t, _) => t.Constant("Size", Library.I32, new IntegerConstant(0, Primitive.I32)));
        var hidden = acme.Struct("Hidden", (t, _) =>
        {
            t.Access = Access.Internal;
            t.AddField(new FieldDef("Value", Library.I32));
        });

        NamedType shape = null!;
        shape = acme.Class("Shape", (t, self) =>
        {
            t.Doc = "A shape.\nIt has an origin & a <colour>.";
            t.Constructor(P("origin", point)).Doc = "A shape at a place.";
            // Constants: C defines integers and bools; C# has text too.
            t.Constant("Sides", Library.I32, new IntegerConstant(4, Primitive.I32), "How many sides.");
            t.Constant("Closed", Library.Bool, new BoolConstant(true));
            t.Constant("Label", str, new StringConstant("a \"shape\"\\\n"));
            t.Constant("Ratio", Library.F64, FloatConstant.Of(1.5));
            t.Constant("Huge", HirType.Of(Primitive.I128), new IntegerConstant(1, Primitive.I128));
            t.Constant("Initial", HirType.Char, new CharConstant('s'));
            // Values in and out.
            t.Method("Move", point, P("by", point)).Doc = "Moves it.";
            t.Method("Paint", pixel, P("pixel", pixel), P("number", number));
            // Text and objects that may be null.
            t.Method("Describe", new NullableType(str), P("prefix", new NullableType(str)));
            t.Method("Nearest", new NullableType(self), P("other", new NullableType(self)));
            // Optionals: a number, an enum, a value.
            t.Method("Scale", new NullableType(Library.I32), P("factor", new NullableType(Library.F64)), P("tint", new NullableType(color)), P("around", new NullableType(point)));
            t.Method("Centre", new NullableType(point));
            // Arrays.
            t.Method("Outline", new ArrayType(point), P("corners", new ArrayType(point)), P("weights", new ArrayType(Library.F64)), P("tints", new ArrayType(color)));
            // Pointers: to a number, to a value C sees (const or not), to a pointer, a C function, nothing.
            t.Method("Poke", new PointerType(point), P("at", new PointerType(point)), P("from", new PointerType(point, Mutable: false)),
                P("deep", new PointerType(new PointerType(Library.I32))), P("call", new NativeFuncType([Library.I32], Library.I32)),
                P("raw", new PointerType(Library.Void)), P("bytes", new PointerType(Library.U8, Mutable: false)));
            t.Method("Peek", new PointerType(new PointerType(Library.I32), Mutable: false), P("hidden", new PointerType(hidden)));
            t.Method("Entry", new NativeFuncType([Library.I32], Library.I32));
            t.Method("Blocks", Library.Void, P("pairs", new PointerType(new InlineArrayType(point, 2))));
            // Callbacks.
            t.Method("OnMove", Library.Void, P("handler", Func(Library.Void, point, color, str, self, new NullableType(self), Library.Bool)));
            t.Method("Choose", Library.Void, P("chooser", Func(color, Library.I32)));
            t.Method("Find", Library.Void, P("finder", Func(new NullableType(self), str)));
            t.Method("Count", Library.Void, P("counter", Func(Library.I32)), P("namer", Func(str)), P("test", Func(Library.Bool, Library.Bool)), P("maker", Func(self)));
            t.Method("Later", Library.Void, P("handler", new NullableType(Func(Library.Void, Library.I32))));
            // Lists.
            t.Method("Corners", acme.ListOf(point), P("names", acme.ListOf(str)), P("shapes", acme.ListOf(self)), P("tints", acme.ListOf(color)));
            // Members.
            t.Property("Area", Library.F64, doc: "How much it covers.");
            t.Property("Name", str, writable: true);
            t.Property("Tint", color, writable: true);
            t.Property("Default", new NullableType(self), writable: true, isStatic: true);
            t.AddField(new FieldDef("Weight", Library.F64));
            t.AddField(new FieldDef("Id", Library.I32) { Flags = FieldFlags.Readonly });

            // What does not cross yet.
            t.Method("Each", Library.Void, P("visitor", Func(Library.Void, new ArrayType(Library.I32))));
            t.Method("Grid", new InlineArrayType(Library.I32, 4));
            t.Method("Hide", Library.Void, P("secret", hidden));
            t.Method("Sparse", Library.Void, P("items", acme.ListOf(new NullableType(Library.I32))));
            t.Method("Bare", Library.Void, P("items", new NamedType(acme.Assembly.Reference("System.Core", "System.Collections", "List", 1), [])));
            t.Method("Matrix", Library.Void, P("cells", new ArrayType(Library.F64, 2)));
            t.Method("Convert", Library.Void).Generics.Add(new GenericParam("T"));
            t.Property("Overlap", overlap);
            t.Indexer(Library.I32);
            t.Event("Changed", Func(Library.Void));
            t.Operator(self, "<=>");
            t.Operator(self, "+");
        });

        // An interface another language implements, with the interfaces it extends (one of them twice).
        var root = acme.Interface("IRoot", (t, _) => t.Method("Id", Library.I32));
        var left = acme.Interface("ILeft", (t, _) =>
        {
            t.Interfaces.Add(root);
            t.Method("Left", str, P("of", shape), P("tint", color), P("at", point));
        });
        var right = acme.Interface("IRight", (t, _) =>
        {
            t.Interfaces.Add(root);
            t.Method("Right", color, P("name", str));
        });
        var visitor = acme.Interface("IVisitor", (t, self) =>
        {
            t.Doc = "Visits shapes.";
            t.Interfaces.Add(left);
            t.Interfaces.Add(right);
            t.Method("Visit", new NullableType(shape), P("shape", new NullableType(shape)), P("visible", Library.Bool)).Doc = "Visits one.";
            t.Method("Done", Library.Void);
            t.Method("Make", self).Flags |= MethodFlags.Static;
        });
        // Interfaces only the library implements: a property, a base no one sees, a method that takes an array.
        var sized = acme.Interface("ISized", (t, _) =>
        {
            t.Property("Size", Library.I32, writable: true, doc: "How big.");
            t.Property("Label", str);
            t.Method("Grow", Library.I32, P("by", Library.I32));
        });
        var secret = acme.Interface("ISecret", (t, _) =>
        {
            t.Access = Access.Internal;
            t.Method("Reveal", Library.I32);
        });
        acme.Interface("IChild", (t, _) =>
        {
            t.Interfaces.Add(secret);
            t.Method("Play", Library.Void);
        });
        acme.Interface("ISummer", (t, _) => t.Method("Sum", Library.I32, P("values", new ArrayType(Library.I32))));

        // Classes: one that derives and implements, one with no constructor of its own, a static one, a generic one.
        acme.Class("Circle", (t, self) =>
        {
            t.Base = shape;
            t.Interfaces.Add(visitor);
            t.Interfaces.Add(sized);
            t.Constructor(P("radius", Library.F64));
            t.Method("Walk", Library.Void, P("visitor", visitor), P("other", new NullableType(visitor)), P("sized", sized));
            t.Method("Guide", visitor);
            t.Method("ToString", str);
            t.Method("GetHashCode", Library.I32);
            t.Method("Dispose", Library.Void);
            t.Method("Move", point, P("by", point)).Flags |= MethodFlags.Override;
            t.Method("Describe", Library.I32, P("prefix", new NullableType(str)));
        });
        acme.Class("Canvas", (t, _) => t.Method("Clear", Library.Void));
        acme.Class("Tools", (t, _) =>
        {
            t.Flags = TypeFlags.Static;
            t.Method("Version", Library.I32);
        });
        acme.Class("Box", (t, _) => t.Generics.Add(new GenericParam("T")));

        // The library's own errors, over System.Core's and over each other.
        var parseError = acme.Class("ParseError", (t, _) =>
        {
            t.Base = acme.CoreType("System", "FormatException");
            t.Doc = "The text is not a shape.";
        });
        acme.Class("DeepError", (t, _) => t.Base = parseError);
        acme.Class("ShapeException", (t, _) => t.Base = acme.CoreType("System", "Exception"));
        acme.Class("Oddity", (t, _) => t.Base = acme.CoreType("System", "ArgumentException"));

        // The namespace's functions and constants; a namespace that offers nothing C can call.
        var module = acme.Module();
        module.Doc = "Acme's functions.";
        module.Method("Origin", point);
        module.Method("Sum", Library.I64, P("values", acme.ListOf(Library.I64)));
        module.Constant("MaxShapes", Library.I32, new IntegerConstant(64, Primitive.I32));
        var inner = acme.Module("Acme.Inner");
        inner.Method("Each", Library.Void, P("visitor", Func(Library.Void, new ArrayType(Library.I32))));
        return acme;
    }
}
