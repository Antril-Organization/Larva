using Larva.IR;
using Larva.IR.Analysis;
using static Larva.IR.Operand;

namespace Larva.Tests;

/// <summary>
/// The type checker's refusals of invalid IR, one small function per rule: which error, where, and its exact text.
/// </summary>
public sealed class TypeCheckerTests
{
    private static readonly IrType Unit = IrType.Unit, I32 = IrType.I32, I64 = IrType.I64, Bool = IrType.Bool;

    private static readonly StructDef PointDef = new("Point", IrType.I32, IrType.I32);
    private static readonly IrType Point = IrType.Struct(0);

    /// <summary>A function named <c>f</c> returning unit (the body ends its own blocks).</summary>
    private static IrFunction Fn(Action<FunctionBuilder> body, bool @unsafe = false, string name = "f")
    {
        var f = new FunctionBuilder(name, IrType.Unit) { Unsafe = @unsafe };
        body(f);
        return f.Build();
    }

    /// <summary>The errors as <c>Kind in item [bbN[i]]: message</c>.</summary>
    private static string[] Errors(IrModule module, GcConfig? gc = null) =>
        [.. TypeChecker.Check(module, gc ?? GcConfig.Default).Select(e => $"{e.Kind} in {e.Item}{(e.At is { } at ? $" {at}" : "")}: {e.Message}")];

    /// <summary>The errors of one function over <c>Point</c> (struct#0).</summary>
    private static string[] Errors(Action<FunctionBuilder> body, bool @unsafe = false) => Errors(new IrModule([PointDef], [Fn(body, @unsafe)]));

    private static IrFunction WithTerminator(IrFunction function, int block, Terminator terminator) =>
        function with { Blocks = [.. function.Blocks.Select((b, i) => i == block ? b with { Terminator = terminator } : b)] };

    // ── Structs, globals and linkage ───────────────────────────────

    [Fact]
    public void A_struct_that_extends_another_must_start_with_its_fields()
    {
        var module = new IrModule(
        [
            new StructDef("Base", I32, I64),
            new StructDef("Good", I32, I64, Bool) { Base = new StructType(0) },
            new StructDef("Reordered", I64, I32) { Base = new StructType(0) },
            new StructDef("Short", I32) { Base = new StructType(0) },
            new StructDef("Deep", I32, I64, Bool, Bool) { Base = new StructType(1) },
        ], []);
        Assert.Equal(
        [
            "TypeMismatch in Reordered: `Reordered` extends `Base`, so it must start with its fields",
            "TypeMismatch in Short: `Short` extends `Base`, so it must start with its fields",
        ], Errors(module));

        Assert.True(TypeChecker.DerivesFrom(new StructType(1), new StructType(0), module));
        Assert.True(TypeChecker.DerivesFrom(new StructType(4), new StructType(0), module)); // through Good
        Assert.True(TypeChecker.DerivesFrom(new StructType(0), new StructType(0), module));
        Assert.False(TypeChecker.DerivesFrom(new StructType(0), new StructType(1), module));
        Assert.False(TypeChecker.DerivesFrom(new StructType(3), new StructType(1), module));
    }

    [Fact]
    public void Globals_hold_plain_data_or_copyable_handles()
    {
        var module = new IrModule([PointDef, new StructDef("Held", I32, IrType.Gc(Point)), new StructDef("Owner", I32, IrType.Box(I32))], [])
        {
            Globals =
            [
                new GlobalDef("count", I32, 7),
                new GlobalDef("origin", Point),
                new GlobalDef("shared", IrType.Gc(Point)),
                new GlobalDef("held", IrType.Struct(1)), // a struct of handles, as a handle
                new GlobalDef("owner", IrType.Struct(2)),
                new GlobalDef("slot", IrType.Param(0)) { GenericCount = 1 },
                new GlobalDef("undeclared", IrType.Box(IrType.Param(0))),
                new GlobalDef("owned", IrType.Box(I32)),
                new GlobalDef("borrowed", IrType.RefMut(I32)),
                new GlobalDef("start", Point, 5),
            ],
        };
        Assert.Equal(
        [
            "TypeMismatch in owner: global `owner` is `Owner`: globals hold plain data, or a copyable handle or reference (no owned values)",
            "TypeMismatch in undeclared: global `undeclared` uses type parameters it does not declare",
            "TypeMismatch in owned: global `owned` is `box i32`: globals hold plain data, or a copyable handle or reference (no owned values)",
            "TypeMismatch in borrowed: global `borrowed` is `&mut i32`: globals hold plain data, or a copyable handle or reference (no owned values)",
            "TypeMismatch in start: global `start`: only primitives have an initial constant",
        ], Errors(module));
    }

    [Fact]
    public void Imports_are_named_declarations_and_exports_expose_only_exported_structs()
    {
        var declared = new FunctionBuilder("declared", I32).ImportFrom("lib::declared").Build();
        var unnamed = new FunctionBuilder("unnamed", I32).ImportFrom("declared").Build();
        var nowhere = new FunctionBuilder("nowhere", I32) { Linkage = Linkage.Import }.Build();
        var bodiless = new IrFunction("bodiless", 0, [new LocalDecl(Unit)], []);
        var withBody = Fn(f => f.Return(), name: "with_body") with { Linkage = Linkage.Import, Symbol = "lib::with_body" };
        var exported = new FunctionBuilder("exported", Unit) { Linkage = Linkage.Export };
        exported.Argument(IrType.Ref(Point), "p");
        exported.Return();
        var module = new IrModule(
        [
            PointDef,
            new StructDef("Shape") { Linkage = Linkage.Import },
            new StructDef("Line", Point, Point) { Linkage = Linkage.Export },
        ], [declared, unnamed, nowhere, bodiless, withBody, exported.Build()])
        {
            Globals = [new GlobalDef("far", I32) { Linkage = Linkage.Import, Symbol = "far" }, new GlobalDef("seen", Point) { Linkage = Linkage.LinkOnce }],
        };
        Assert.Equal(
        [
            "LinkageViolation in Shape: import `Shape` needs a `module::name` symbol",
            "LinkageViolation in Line: exported `Line` exposes internal struct `Point`; export it too",
            "LinkageViolation in far: import `far` needs a `module::name` symbol",
            "LinkageViolation in seen: exported `seen` exposes internal struct `Point`; export it too",
            "LinkageViolation in unnamed: import `unnamed` needs a `module::name` symbol",
            "LinkageViolation in nowhere: import `nowhere` needs a `module::name` symbol",
            "LinkageViolation in bodiless: a function without a body must be an import",
            "LinkageViolation in with_body: an import is a declaration and cannot have a body",
            "LinkageViolation in exported: exported `exported` exposes internal struct `Point`; export it too",
        ], Errors(module));
        Assert.Equal("error[LinkageViolation]: import `Shape` needs a `module::name` symbol\n   --> Shape", TypeChecker.Check(module, GcConfig.Default)[0].ToString());
    }

    [Fact]
    public void Type_arguments_are_counted_and_checked_against_their_constraints()
    {
        var module = new IrModule(
        [
            new StructDef("Pair", IrType.Param(0), IrType.Param(1)) { Generics = [new GenericParam("A"), new GenericParam("B")] },
            new StructDef("Number", IrType.Param(0)) { Generics = [new GenericParam("N", TypeConstraint.Numeric)] },
        ],
        [
            Fn(f =>
            {
                f.Local(IrType.Struct(0, I32));
                f.Local(IrType.Struct(1, Bool));
                f.Local(IrType.Param(2));
                f.Return();
            }),
        ]);
        Assert.Equal(
        [
            "TypeArgumentCount in f: `Pair` takes 2 type argument(s), got 1",
            "UnsatisfiedConstraint in f: `bool` does not satisfy `N: numeric` required by `Number`",
            "UnknownGenericParameter in f: generic parameter T2 is not in scope",
        ], Errors(module));
    }

    /// <summary>
    /// A type argument that is a type parameter the function does not have (what `x is str` made of an open `String<T>`):
    /// the error says so; the constraint check never asks for that parameter's constraint (it threw "T0 is not in scope").
    /// </summary>
    [Fact]
    public void A_type_argument_out_of_scope_is_an_error_not_an_exception()
    {
        var module = new IrModule(
        [
            new StructDef("Number", IrType.Param(0)) { Generics = [new GenericParam("N", TypeConstraint.Numeric)] },
        ],
        [
            Fn(f =>
            {
                f.Local(IrType.Struct(0, IrType.Param(0)));
                f.Return();
            }),
        ]);
        Assert.Equal(["UnknownGenericParameter in f: generic parameter T0 is not in scope"], Errors(module));
    }

    /// <summary>What a failure inside a phase says: the exception that started it, through the parallel loop's wrapper.</summary>
    [Fact]
    public void An_internal_error_says_the_exception_inside_the_parallel_wrapper()
    {
        var wrapped = new AggregateException(new InvalidOperationException("T0 is not in scope."));
        string said = InternalError.Describe(wrapped);
        Assert.Contains("InvalidOperationException: T0 is not in scope.", said, StringComparison.Ordinal);
        Assert.Contains("bug in Larva", said, StringComparison.Ordinal);
        Assert.DoesNotContain("One or more errors", said, StringComparison.Ordinal);
    }

    // ── Exception handlers ─────────────────────────────────────────

    [Fact]
    public void Caught_is_the_first_statement_of_a_handler_into_a_whole_local_of_the_clause_type()
    {
        Assert.Equal(
        [
            "InvalidHandler in f bb1[0]: `caught` must be stored into a whole local",
        ], Errors(f =>
        {
            int p = f.Local(Point, "p", mutable: true);
            int handler = f.NewBlock();
            f.Throw(Int(1), new CatchClause(I32, handler));
            f.At(handler).Assign(new Place(p).Field(0), Rvalue.Caught).Return();
        }));

        Assert.Equal(
        [
            "InvalidHandler in f bb2[0]: bb2 is entered by catch i64, catch _; `caught` into `i32` needs every clause to catch exactly that type",
        ], Errors(f =>
        {
            int e = f.Local(I32, "e", mutable: true);
            int other = f.NewBlock(), handler = f.NewBlock();
            f.If(Bool(true), other, other);
            f.At(other).Throw(Int(1), new CatchClause(I64, handler), new CatchClause(null, handler));
            f.At(handler).Assign(e, Rvalue.Caught).Return();
        }));

        Assert.Equal(
        [
            "InvalidHandler in f bb1[0]: bb1 is an exception handler and cannot also be reached normally",
            "InvalidHandler in f bb0[0]: `caught` must be the first statement of a handler block",
            "InvalidHandler in f bb1[1]: `caught` must be the first statement of a handler block",
        ], Errors(f =>
        {
            int e = f.Local(I32, "e", mutable: true);
            int handler = f.NewBlock(), thrower = f.NewBlock();
            f.Assign(e, Rvalue.Caught).If(Bool(true), handler, thrower);
            f.At(thrower).Throw(Int(1), new CatchClause(I32, handler));
            f.At(handler).Assign(e, Int(0)).Assign(e, Rvalue.Caught).Return();
        }));
    }

    // ── Statements ─────────────────────────────────────────────────

    [Fact]
    public void Globals_are_read_and_written_with_their_type_and_type_arguments()
    {
        var function = Fn(f =>
        {
            int flag = f.Local(Bool, "flag", mutable: true);
            f.StoreGlobal(5, Int(1))
             .StoreGlobal(0, [I32], Int(1))
             .StoreGlobal(0, Bool(true))
             .StoreGlobal(0, Int(1))
             .StoreGlobal(1, [I64], Int(1, I64))
             .StoreGlobal(1, [I64], Int(1))
             .Assign(flag, Rvalue.ReadGlobal(7))
             .Assign(flag, Rvalue.ReadGlobal(0, [I32]))
             .Assign(flag, Rvalue.ReadGlobal(0))
             .Assign(flag, Rvalue.ReadGlobal(1, [Bool]))
             .Return();
        });
        var module = new IrModule([], [function]) { Globals = [new GlobalDef("count", I32), new GlobalDef("slot", IrType.Param(0)) { GenericCount = 1 }] };
        Assert.Equal(
        [
            "TypeMismatch in f bb0[0]: `global#5` does not exist",
            "TypeMismatch in f bb0[1]: `count` takes 0 type argument(s)",
            "TypeMismatch in f bb0[2]: `count` is `i32`, not `bool`",
            "TypeMismatch in f bb0[5]: `slot` is `i64`, not `i32`",
            "TypeMismatch in f bb0[6]: `global#7` does not exist",
            "TypeMismatch in f bb0[7]: `count` takes 0 type argument(s)",
            "TypeMismatch in f bb0[8]: `count` is `i32`, but `_1` is `bool`",
        ], Errors(module));
    }

    [Fact]
    public void Free_takes_a_mutable_raw_pointer_in_an_unsafe_function()
    {
        Assert.Equal(
        [
            "UnsafeRequired in f bb0[0]: `free(_1)` requires an `unsafe fn`",
            "TypeMismatch in f bb0[0]: `free` expects a `*mut T` from `alloc`, got `box i32`",
        ], Errors(f =>
        {
            int b = f.Local(IrType.Box(I32), "b");
            f.Free(b).Return();
        }));
        Assert.Equal(
        [
            "TypeMismatch in f bb0[0]: `free` expects a `*mut T` from `alloc`, got `*i32`",
        ], Errors(f =>
        {
            int p = f.Local(IrType.Ptr(I32), "p");
            int q = f.Local(IrType.PtrMut(I32), "q");
            f.Free(p).Free(q).Return();
        }, @unsafe: true));
    }

    [Fact]
    public void Allocations_produce_their_handle_and_finalizers_take_it()
    {
        Assert.Equal(
        [
            "TypeMismatch in f bb0[0]: a finalizer is a `fn(gc i32)` on a `gc` allocation, not `fn(i32) -> ()`",
            "TypeMismatch in f bb0[1]: a finalizer is a `fn(box i32)` on a `gc` allocation, not `fn(box i32) -> ()`",
            "TypeMismatch in f bb0[2]: a finalizer is a `fn(gc i32)` on a `gc` allocation, not `fn(gc i32) -> i32`",
            "TypeMismatch in f bb0[4]: `box const 1_i32` produces `box i32`, but `_1` is `gc i32`",
        ], Errors(f =>
        {
            int g = f.Local(IrType.Gc(I32), "g", mutable: true);
            int b = f.Local(IrType.Box(I32), "b", mutable: true);
            int byValue = f.Local(new FunctionType([I32], Unit), "by_value");
            int ofBox = f.Local(new FunctionType([IrType.Box(I32)], Unit), "of_box");
            int returning = f.Local(new FunctionType([IrType.Gc(I32)], I32), "returning");
            int right = f.Local(new FunctionType([IrType.Gc(I32)], Unit), "right");
            f.Assign(g, Rvalue.Gc(Int(1), Copy(byValue)))
             .Assign(b, new AllocRvalue(AllocKind.Box, Int(1), Copy(ofBox)))
             .Assign(g, Rvalue.Gc(Int(1), Copy(returning)))
             .Assign(g, Rvalue.Gc(Int(1), Copy(right)))
             .Assign(g, Rvalue.Box(Int(1)))
             .Return();
        }));

        Assert.Equal(
        [
            "GcNotAvailable in f bb0[0]: `gc` allocation is not available in GC mode Manual; use `box v` or `alloc v`",
        ], Errors(new IrModule([], [Fn(f =>
        {
            int g = f.Local(IrType.Gc(I32), "g");
            f.Assign(g, Rvalue.Gc(Int(1))).Return();
        })]), GcConfig.Manual));
    }

    [Fact]
    public void Arrays_have_an_integer_length_zeroable_elements_and_their_owner_ends_with_them()
    {
        var module = new IrModule(
        [
            PointDef,
            new StructDef("Text", I64, IrType.ArrayOf(IrType.U16)),
            new StructDef("Empty"),
            new StructDef("Nested", I64, IrType.ArrayOf(IrType.ArrayOf(I32))),
        ],
        [
            Fn(f =>
            {
                int boxed = f.Local(IrType.Box(IrType.ArrayOf(I32)), "boxed", mutable: true);
                int number = f.Local(I32, "number", mutable: true);
                int point = f.Local(IrType.Gc(Point), "point", mutable: true);
                int text = f.Local(IrType.Gc(IrType.Struct(1)), "text", mutable: true);
                int empty = f.Local(IrType.Box(IrType.Struct(2)), "empty", mutable: true);
                int boxes = f.Local(IrType.Box(IrType.ArrayOf(IrType.Box(I32))), "boxes", mutable: true);
                int raw = f.Local(IrType.PtrMut(IrType.Struct(1)), "raw", mutable: true);
                int nested = f.Local(IrType.Gc(IrType.Struct(3)), "nested", mutable: true);
                f.Assign(boxed, Rvalue.NewArray(AllocKind.Box, I32, Bool(true)))
                 .Assign(number, Rvalue.NewArray(AllocKind.Box, I32, Int(3)))
                 .Assign(number, Rvalue.NewArray(AllocKind.Raw, I32, Int(3)))
                 .Assign(point, new ArrayRvalue(AllocKind.Gc, I32, Int(3)) { Owner = new StructType(0) })
                 .Assign(text, new ArrayRvalue(AllocKind.Gc, I32, Int(3)) { Owner = new StructType(1) })
                 .Assign(empty, new ArrayRvalue(AllocKind.Box, I32, Int(3)) { Owner = new StructType(2) })
                 .Assign(text, new ArrayRvalue(AllocKind.Gc, IrType.U16, Int(3)) { Owner = new StructType(1) })
                 .Assign(raw, new ArrayRvalue(AllocKind.Raw, IrType.U16, Int(3)) { Owner = new StructType(1) })
                 .Assign(boxes, Rvalue.NewArray(AllocKind.Box, IrType.Box(I32), Int(2)))
                 .Assign(boxes, Rvalue.NewFilledArray(AllocKind.Box, IrType.Box(I32), Int(2)))
                 .Assign(number, Rvalue.Len(number))
                 .Assign(nested, new ArrayRvalue(AllocKind.Gc, IrType.ArrayOf(I32), Int(2)) { Owner = new StructType(3), Filled = true })
                 .Assign(number, Rvalue.Len(new Place(boxed).Deref()))
                 .Return();
            }),
        ]);
        Assert.Equal(
        [
            "TypeMismatch in f bb0[0]: array length must be an integer",
            "TypeMismatch in f bb0[1]: `box [i32; const 3_i32]` produces `box [i32]`, but `_2` is `i32`",
            "TypeMismatch in f bb0[2]: `alloc [i32; const 3_i32]` produces `*mut [i32]`, but `_2` is `i32`",
            "TypeMismatch in f bb0[3]: `Point` does not end with a `[i32]` field",
            "TypeMismatch in f bb0[4]: `Text` does not end with a `[i32]` field",
            "TypeMismatch in f bb0[5]: `Empty` does not end with a `[i32]` field",
            "TypeMismatch in f bb0[8]: array elements start zeroed, so `box i32` must be `copy` or valid as all-zero bytes",
            "TypeMismatch in f bb0[10]: `Len` needs an array place, `_2` is not one",
            "TypeMismatch in f bb0[11]: `Nested`'s last array must hold no references and align to at most 8 bytes",
        ], Errors(module));
    }

    [Fact]
    public void Zeroed_values_are_of_types_whose_zero_bytes_are_a_value()
    {
        Assert.Equal(
        [
            "OperationNotAllowed in f bb0[0]: `zeroed box i32`: all-zero bytes are not a valid value of this type",
            "TypeMismatch in f bb0[1]: `zeroed i64` assigned to `_2`, a `i32`",
            "TypeMismatch in f bb0[4]: `zeroed Point` assigned to `_2`, a `i32`",
        ], Errors(f =>
        {
            int b = f.Local(IrType.Box(I32), "b", mutable: true);
            int n = f.Local(I32, "n", mutable: true);
            int p = f.Local(Point, "p", mutable: true);
            f.Assign(b, Rvalue.Zero(IrType.Box(I32)))
             .Assign(n, Rvalue.Zero(I64))
             .Assign(p, Rvalue.Zero(Point))
             .Assign(b, Rvalue.ZeroFiller(IrType.Box(I32)))
             .Assign(n, Rvalue.ZeroFiller(Point))
             .Return();
        }));
    }

    [Fact]
    public void Function_values_have_the_signature_of_the_function_they_name()
    {
        var plain = new FunctionBuilder("plain", I32);
        plain.Argument(I32, "x");
        plain.Assign(FunctionBuilder.ReturnPlace, Int(0)).Return();
        var handler = new FunctionBuilder("handler", Unit);
        handler.Generic("T");
        handler.Argument(I32, "x");
        handler.Return();
        var identity = new FunctionBuilder("identity", IrType.Param(0));
        identity.Generic("T", TypeConstraint.Copy);
        int value = identity.Argument(IrType.Param(0), "x");
        identity.Assign(FunctionBuilder.ReturnPlace, Copy(value)).Return();

        var function = Fn(f =>
        {
            int number = f.Local(I32, "number", mutable: true);
            int code = f.Local(new FunctionType([I32], I32), "code", mutable: true);
            int handlers = f.Local(IrType.Box(IrType.ArrayOf(new FunctionType([I32], Unit))), "handlers", mutable: true);
            f.Assign(code, Rvalue.FunctionRef(9))
             .Assign(number, Rvalue.FunctionRef(0))
             .Assign(code, Rvalue.FunctionRef(0))
             .Assign(code, Rvalue.FunctionRef(2, I64))
             .Assign(code, Rvalue.FunctionRef(2, I32))
             .Assign(code, Rvalue.FunctionRef(2))
             .Assign(handlers, Rvalue.Instances(9))
             .Assign(handlers, Rvalue.Instances(-1))
             .Assign(handlers, Rvalue.Instances(0))
             .Assign(handlers, Rvalue.Instances(2))
             .Assign(number, Rvalue.Instances(1))
             .Assign(handlers, Rvalue.Instances(1))
             .Return();
        });
        Assert.Equal(
        [
            "TypeMismatch in f bb0[0]: `fn#9` does not exist",
            "TypeMismatch in f bb0[1]: `fn plain` is `fn(i32) -> i32`, but `_1` is `i32`",
            "TypeMismatch in f bb0[3]: `fn identity` is `fn(i64) -> i64`, but `_2` is `fn(i32) -> i32`",
            "TypeArgumentCount in f bb0[5]: `identity` takes 1 type argument(s), got 0",
            "TypeMismatch in f bb0[6]: `fn#9` does not exist",
            "TypeMismatch in f bb0[7]: `fn#-1` does not exist",
            "TypeMismatch in f bb0[8]: `instances plain` takes a generic function whose signature mentions none of its type parameters",
            "TypeMismatch in f bb0[9]: `instances identity` takes a generic function whose signature mentions none of its type parameters",
            "TypeMismatch in f bb0[10]: `instances handler` is a `box [fn(i32) -> ()]`",
        ], Errors(new IrModule([], [plain.Build(), handler.Build(), identity.Build(), function])));
    }

    [Fact]
    public void Handle_casts_go_to_a_base_unless_the_function_is_unsafe()
    {
        var structs = new[]
        {
            new StructDef("Shape", I32) { Mutable = true },
            new StructDef("Circle", I32, I64) { Mutable = true, Base = new StructType(0) },
            new StructDef("Other", I32) { Mutable = true },
        };
        IrType shape = IrType.Gc(IrType.Struct(0)), circle = IrType.Gc(IrType.Struct(1));
        void Body(FunctionBuilder f)
        {
            int s = f.Local(shape, "s", mutable: true);
            int c = f.Local(circle, "c", mutable: true);
            int n = f.Local(I32, "n", mutable: true);
            int maybeShape = f.Local(new OptionalType(shape), "maybe_shape", mutable: true);
            int maybeCircle = f.Local(new OptionalType(circle), "maybe_circle", mutable: true);
            int rawCircle = f.Local(IrType.PtrMut(IrType.Struct(1)), "raw_circle", mutable: true);
            int rawShape = f.Local(IrType.PtrMut(IrType.Struct(0)), "raw_shape", mutable: true);
            f.Assign(s, Rvalue.HandleCast(Copy(c), shape))                                  // up: fine
             .Assign(maybeShape, Rvalue.HandleCast(Copy(maybeCircle), new OptionalType(shape)))
             .Assign(rawShape, Rvalue.HandleCast(Copy(rawCircle), IrType.PtrMut(IrType.Struct(0))))
             .Assign(c, Rvalue.HandleCast(Copy(s), circle))                                  // down
             .Assign(s, Rvalue.HandleCast(Copy(n), shape))                                   // not a handle
             .Assign(rawShape, Rvalue.HandleCast(Copy(c), IrType.PtrMut(IrType.Struct(0))))  // gc → *mut
             .Assign(c, Rvalue.HandleCast(Copy(c), shape))                                   // the result is the target
             .Assign(maybeCircle, Rvalue.HandleCast(Copy(maybeShape), new OptionalType(circle)))
             .Return();
        }
        Assert.Equal(
        [
            "UnsafeRequired in f bb0[3]: `gc Shape` → `gc Circle` is not a cast to a base: it needs an `unsafe fn` that knows the object's type",
            "TypeMismatch in f bb0[4]: a handle cast goes between `gc` (or `*mut`) handles to structs, not `i32` → `gc Shape`",
            "TypeMismatch in f bb0[5]: a handle cast goes between `gc` (or `*mut`) handles to structs, not `gc Circle` → `*mut Shape`",
            "TypeMismatch in f bb0[6]: a handle cast produces `gc Shape`",
            "UnsafeRequired in f bb0[7]: `gc Shape` → `?gc Circle` is not a cast to a base: it needs an `unsafe fn` that knows the object's type",
        ], Errors(new IrModule(structs, [Fn(Body)])));
        Assert.Equal(
        [
            "TypeMismatch in f bb0[4]: a handle cast goes between `gc` (or `*mut`) handles to structs, not `i32` → `gc Shape`",
            "TypeMismatch in f bb0[5]: a handle cast goes between `gc` (or `*mut`) handles to structs, not `gc Circle` → `*mut Shape`",
            "TypeMismatch in f bb0[6]: a handle cast produces `gc Shape`",
        ], Errors(new IrModule(structs, [Fn(Body, @unsafe: true)])));
    }

    [Fact]
    public void Only_handles_and_references_are_optional()
    {
        Assert.Equal(
        [
            "TypeMismatch in f bb0[0]: only handles and references can be null, not `i32`",
            "TypeMismatch in f bb0[1]: `wrap` produces `?gc Point`",
            "TypeMismatch in f bb0[3]: `is null` tests a `?T` into a `bool`",
            "TypeMismatch in f bb0[4]: `is null` tests a `?T` into a `bool`",
            "TypeMismatch in f bb0[6]: `unwrap` turns a `?T` into its `T`",
            "TypeMismatch in f bb0[7]: `unwrap` turns a `?T` into its `T`",
        ], Errors(f =>
        {
            int g = f.Local(IrType.Gc(Point), "g", mutable: true);
            int maybe = f.Local(new OptionalType(IrType.Gc(Point)), "maybe", mutable: true);
            int n = f.Local(I32, "n", mutable: true);
            int flag = f.Local(Bool, "flag", mutable: true);
            f.Assign(maybe, Rvalue.Wrap(Int(1)))
             .Assign(g, Rvalue.Wrap(Copy(g)))
             .Assign(maybe, Rvalue.Wrap(Copy(g)))
             .Assign(flag, Rvalue.IsNull(g))
             .Assign(n, Rvalue.IsNull(maybe))
             .Assign(flag, Rvalue.IsNull(maybe))
             .Assign(g, Rvalue.Unwrap(Copy(g)))
             .Assign(n, Rvalue.Unwrap(Copy(maybe)))
             .Assign(g, Rvalue.Unwrap(Copy(maybe)))
             .Return();
        }));
    }

    [Fact]
    public void Ids_implementations_statics_sizes_and_intrinsics_have_their_types()
    {
        var environment = IrType.Ptr(Unit);
        var module = new IrModule([PointDef, new StructDef("Shape", I32) { Mutable = true }],
        [
            Fn(f =>
            {
                int n = f.Local(I32, "n", mutable: true);
                int flag = f.Local(Bool, "flag", mutable: true);
                int size = f.Local(IrType.U64, "size", mutable: true);
                int text = f.Local(IrType.Ref(IrType.ArrayOf(IrType.U16)), "text", mutable: true);
                int real = f.Local(IrType.F64, "real", mutable: true);
                int thread = f.Local(I64, "thread", mutable: true);
                int byNumber = f.Local(new FunctionType([I32], Unit), "by_number");
                int byPointer = f.Local(new FunctionType([environment], Unit), "by_pointer");
                int env = f.Local(environment, "env");
                var add = new Requirement("add", [I32, I32], I32);
                int adder = f.Local(new FunctionType([I32, I32], I32), "adder", mutable: true);
                f.Assign(n, Rvalue.ClassId(I32))
                 .Assign(n, Rvalue.ClassId(Point))
                 .Assign(n, Rvalue.ClassId(IrType.Struct(9)))
                 .Assign(flag, Rvalue.ClassId(IrType.Struct(1)))
                 .Assign(n, Rvalue.ClassId(IrType.Struct(1), end: true))
                 .Assign(n, Rvalue.Implementation(add))
                 .Assign(adder, Rvalue.Implementation(add))
                 .Assign(flag, Rvalue.TypeId(Point))
                 .Assign(n, Rvalue.TypeId(Point))
                 .Assign(text, Rvalue.Static(3))
                 .Assign(text, Rvalue.Static(-1))
                 .Assign(n, Rvalue.Static(0))
                 .Assign(text, Rvalue.Static(0))
                 .Assign(size, Rvalue.SizeOf(IrType.ArrayOf(I32)))
                 .Assign(size, Rvalue.SizeOf(Point))
                 .Assign(real, new IntrinsicRvalue("no.such", []))
                 .Assign(real, new IntrinsicRvalue("math.pow", [Float(2)]))
                 .Assign(real, new IntrinsicRvalue("math.sqrt", [Int(4)]))
                 .Assign(n, new IntrinsicRvalue("math.sqrt", [Float(4)]))
                 .Assign(real, new IntrinsicRvalue("math.sqrt", [Float(4)]))
                 .Assign(thread, new IntrinsicRvalue("thread.start", [Copy(byNumber), Copy(env)]))
                 .Assign(thread, new IntrinsicRvalue("thread.start", [Copy(byPointer)]))
                 .Assign(thread, new IntrinsicRvalue("thread.start", [Copy(env), Copy(env)]))
                 .Assign(thread, new IntrinsicRvalue("thread.start", [Copy(byPointer), Copy(env)]))
                 .Return();
            }),
        ])
        { Data = [new StaticData(IrType.U16, [72, 105])] };
        Assert.Equal(
        [
            "TypeMismatch in f bb0[0]: `classid` names a class and is an `i32`",
            "TypeMismatch in f bb0[1]: `classid` names a class and is an `i32`",
            "TypeMismatch in f bb0[2]: `classid` names a class and is an `i32`",
            "TypeMismatch in f bb0[3]: `classid` names a class and is an `i32`",
            "TypeMismatch in f bb0[5]: `impl` is the function type of its requirement",
            "TypeMismatch in f bb0[7]: `typeid` is an `i32`",
            "TypeMismatch in f bb0[9]: `static#3` does not exist",
            "TypeMismatch in f bb0[10]: `static#-1` does not exist",
            "TypeMismatch in f bb0[11]: `static#0` is `&[u16]`, but `_1` is `i32`",
            "OperationNotAllowed in f bb0[13]: `SizeOf` requires a `fixedsize` type, got `[i32]`",
            "TypeMismatch in f bb0[15]: no runtime intrinsic `no.such`",
            "TypeMismatch in f bb0[16]: `math.pow` takes (f64, f64) and gives `f64`",
            "TypeMismatch in f bb0[17]: `math.sqrt` takes (f64) and gives `f64`",
            "TypeMismatch in f bb0[18]: `math.sqrt` takes (f64) and gives `f64`",
            "TypeMismatch in f bb0[20]: `thread.start` takes (fn(u8) -> (), *()) and gives `i64`",
            "TypeMismatch in f bb0[21]: `thread.start` takes (fn(u8) -> (), *()) and gives `i64`",
            "TypeMismatch in f bb0[22]: `thread.start` takes (fn(u8) -> (), *()) and gives `i64`",
        ], Errors(module));
    }

    [Fact]
    public void Places_index_with_integers_and_read_raw_pointers_only_in_unsafe_functions()
    {
        void Body(FunctionBuilder f)
        {
            int array = f.Local(IrType.Box(IrType.ArrayOf(I32)), "array");
            int flag = f.Local(Bool, "flag");
            int n = f.Local(I32, "n", mutable: true);
            int raw = f.Local(IrType.PtrMut(I32), "raw");
            int rawPoint = f.Local(IrType.PtrMut(Point), "raw_point");
            f.Assign(n, Copy(new Place(array).Deref().Index(flag)))
             .Assign(n, Copy(new Place(raw).Deref()))
             .Assign(n, Copy(new Place(rawPoint).Deref().Field(0)))
             .Return();
        }
        Assert.Equal(
        [
            "TypeMismatch in f bb0[0]: index `_2` of `(*_1)[_2]` must be an integer",
            "UnsafeRequired in f bb0[1]: dereference of raw pointer in `(*_4)` requires an `unsafe fn`",
            "UnsafeRequired in f bb0[2]: dereference of raw pointer in `(*_5).0` requires an `unsafe fn`",
        ], Errors(Body));
        Assert.Equal(["TypeMismatch in f bb0[0]: index `_2` of `(*_1)[_2]` must be an integer"], Errors(Body, @unsafe: true));
        // Without a collector object handles are raw pointers to structs: reading through them is the frontend's to check.
        Assert.Equal(
        [
            "TypeMismatch in f bb0[0]: index `_2` of `(*_1)[_2]` must be an integer",
            "UnsafeRequired in f bb0[1]: dereference of raw pointer in `(*_4)` requires an `unsafe fn`",
        ], Errors(new IrModule([PointDef], [Fn(Body)]), GcConfig.Manual));
    }

    [Fact]
    public void Regions_need_a_gc_mode_with_regions_and_only_signatures_name_them()
    {
        Assert.Equal(
        [
            "RegionsNotAvailable in f bb0[0]: arena regions are not available in GC mode Default",
            "RegionsNotAvailable in f bb0[1]: arena regions are not available in GC mode Default",
        ], Errors(f => f.RegionEnter(0).RegionExit(0).Return()));

        var annotated = new FunctionBuilder("annotated", Unit);
        annotated.RegionParam("a");
        annotated.Argument(IrType.Gc(Point), "p", region: 3);
        annotated.Return();
        var built = annotated.Build();
        built = built with { Locals = [.. built.Locals, new LocalDecl(IrType.Gc(Point), "q", Region: 0)] };
        Assert.Equal(
        [
            "RegionNesting in annotated: `_1` refers to region parameter 3, but the function declares 1",
            "RegionNesting in annotated: `_2` is not an argument or the return place; only signatures carry region annotations",
        ], Errors(new IrModule([PointDef], [built]), GcConfig.Arena));
    }

    // ── Calls ──────────────────────────────────────────────────────

    [Fact]
    public void Indirect_calls_match_the_function_type_of_their_callee()
    {
        var signature = new FunctionType([I32], I32);
        IrFunction Call(Func<FunctionBuilder, int, int, int, Operand[]> arguments, bool intoUnit = false, bool throughNumber = false)
        {
            return Fn(f =>
            {
                int code = f.Local(signature, "code");
                int n = f.Local(I32, "n", mutable: true);
                int unit = f.Local(Unit, "unit", mutable: true);
                int flag = f.Local(Bool, "flag");
                int next = f.NewBlock();
                f.CallIndirect(Copy(throughNumber ? n : code), arguments(f, n, flag, code), intoUnit ? unit : n, next);
                f.At(next).Return();
            });
        }
        string[] Of(IrFunction function) => Errors(new IrModule([], [function]));

        Assert.Empty(Of(Call((_, n, _, _) => [Copy(n)])));
        Assert.Equal(["TypeMismatch in f bb0[0]: an indirect call needs a `fn(…) -> …`, not `i32`"], Of(Call((_, n, _, _) => [Copy(n)], throughNumber: true)));
        Assert.Equal(["TypeMismatch in f bb0[0]: `fn(i32) -> i32` takes 1 argument(s), got 0"], Of(Call((_, _, _, _) => [])));
        Assert.Equal(["TypeMismatch in f bb0[0]: argument 0 of `fn(i32) -> i32` is `bool`"], Of(Call((_, _, flag, _) => [Copy(flag)])));
        Assert.Equal(["TypeMismatch in f bb0[0]: `fn(i32) -> i32` returns `i32`, not `()`"], Of(Call((_, n, _, _) => [Copy(n)], intoUnit: true)));

        var good = Call((_, n, _, _) => [Copy(n)]);
        var call = (CallTerminator)good.Blocks[0].Terminator;
        Assert.Equal(["TypeMismatch in f bb0[0]: an indirect call names no function and takes no type arguments"], Of(WithTerminator(good, 0, call with { Function = 0 })));
        Assert.Equal(
        [
            "TypeMismatch in f bb0[0]: an indirect call names no function and takes no type arguments",
            "TypeMismatch in f bb0[0]: `fn(i32) -> i32` takes 1 argument(s), got 2",
        ], Of(WithTerminator(good, 0, call with { TypeArguments = [I32], Arguments = [Int(1), Int(2)] })));
    }

    [Fact]
    public void Calls_through_a_requirement_match_it()
    {
        IrFunction Call(int param, int index, Func<int, int, Operand[]> arguments, bool intoNumber = false)
        {
            var f = new FunctionBuilder("f", Unit);
            var t = f.Generic("T", TypeConstraint.Copy);
            f.Require(0, new Requirement("add", [t, t], t));
            int x = f.Argument(t, "x");
            int n = f.Local(I32, "n", mutable: true);
            int sum = f.Local(t, "sum", mutable: true);
            int next = f.NewBlock();
            f.CallRequired(param, index, arguments(x, n), intoNumber ? n : sum, next);
            f.At(next).Return();
            return f.Build();
        }
        string[] Of(IrFunction function) => Errors(new IrModule([], [function]));

        Assert.Empty(Of(Call(0, 0, (x, _) => [Copy(x), Copy(x)])));
        Assert.Equal(["TypeMismatch in f bb0[0]: requirement 0 of type parameter 3 does not exist"], Of(Call(3, 0, (x, _) => [Copy(x), Copy(x)])));
        Assert.Equal(["TypeMismatch in f bb0[0]: requirement 1 of type parameter 0 does not exist"], Of(Call(0, 1, (x, _) => [Copy(x), Copy(x)])));
        Assert.Equal(["TypeMismatch in f bb0[0]: requirement -1 of type parameter 0 does not exist"], Of(Call(0, -1, (x, _) => [Copy(x), Copy(x)])));
        Assert.Equal(["TypeMismatch in f bb0[0]: `add(T, T) -> T` takes 2 argument(s), got 1"], Of(Call(0, 0, (x, _) => [Copy(x)])));
        Assert.Equal(["TypeMismatch in f bb0[0]: argument 1 of `add(T, T) -> T` is `i32`"], Of(Call(0, 0, (x, n) => [Copy(x), Copy(n)])));
        Assert.Equal(["TypeMismatch in f bb0[0]: `add(T, T) -> T` returns `T`, but `_2` is `i32`"], Of(Call(0, 0, (x, _) => [Copy(x), Copy(x)], intoNumber: true)));

        var good = Call(0, 0, (x, _) => [Copy(x), Copy(x)]);
        var call = (CallTerminator)good.Blocks[0].Terminator;
        Assert.Equal(["TypeMismatch in f bb0[0]: a call through `add(T, T) -> T` names no function and takes no type arguments"], Of(WithTerminator(good, 0, call with { Function = 0 })));
        Assert.Equal(["TypeMismatch in f bb0[0]: a call through `add(T, T) -> T` names no function and takes no type arguments"], Of(WithTerminator(good, 0, call with { TypeArguments = [I32] })));
    }

    [Fact]
    public void Operations_on_a_type_parameter_need_a_constraint_that_allows_them()
    {
        var f = new FunctionBuilder("f", Unit);
        var t = f.Generic("T", TypeConstraint.Numeric);
        var u = f.Generic("U");
        int x = f.Argument(t, "x");
        int y = f.Argument(u, "y");
        int r = f.Local(t, "r", mutable: true);
        int s = f.Local(u, "s", mutable: true);
        int flag = f.Local(Bool, "flag", mutable: true);
        int n = f.Local(I64, "n", mutable: true);
        f.Assign(r, Rvalue.Binary(BinaryOp.Add, Copy(x), Copy(x)))
         .Assign(r, Rvalue.Binary(BinaryOp.Shl, Copy(x), Copy(x)))
         .Assign(r, Rvalue.Binary(BinaryOp.Xor, Copy(x), Copy(x)))
         .Assign(flag, Rvalue.Binary(BinaryOp.Eq, Copy(y), Copy(y)))
         .Assign(s, Rvalue.Unary(UnaryOp.Neg, Copy(y)))
         .Assign(r, Rvalue.Unary(UnaryOp.Not, Copy(x)))
         .Assign(n, Rvalue.Cast(Copy(y), I64))
         .Assign(s, Rvalue.Cast(Copy(n), u))
         .Assign(n, Rvalue.Cast(Copy(x), I64))
         .Return();
        Assert.Equal(
        [
            "OperationNotAllowed in f bb0[1]: `Shl` on `T` requires `T: integer`, but it is only `numeric`",
            "OperationNotAllowed in f bb0[2]: `Xor` on `T` requires `T: integer | bool`, but it is only `numeric`",
            "OperationNotAllowed in f bb0[3]: `Eq` on `U` requires `U: numeric | bool`, but it is only `any`",
            "OperationNotAllowed in f bb0[4]: `Neg` on `U` requires `U: numeric`, but it is only `any`",
            "OperationNotAllowed in f bb0[5]: `Not` on `T` requires `T: integer | bool`, but it is only `numeric`",
            "OperationNotAllowed in f bb0[6]: `as` on `U` requires `U: numeric | bool`, but it is only `any`",
            "OperationNotAllowed in f bb0[7]: `as` on `U` requires `U: numeric | bool`, but it is only `any`",
        ], Errors(new IrModule([], [f.Build()])));
    }

    [Fact]
    public void Compile_reports_type_errors_and_refuses_modules_with_imports()
    {
        var bad = new IrModule([], [Fn(f =>
        {
            int n = f.Local(I32, "n");
            f.Assign(n, Rvalue.Static(0)).Return();
        }, name: "main")]);
        var result = Compiler.Compile(bad);
        Assert.False(result.Success);
        Assert.Null(result.Il);
        Assert.Equal("error[TypeMismatch]: `static#0` does not exist\n   --> main bb0[0]", Assert.Single(result.TypeErrors).ToString());
        var asObject = Compiler.CompileObject(bad);
        Assert.False(asObject.Success);
        Assert.Equal(TypeErrorKind.TypeMismatch, Assert.Single(asObject.TypeErrors).Kind);

        var importing = new IrModule([], [new FunctionBuilder("far", I32).ImportFrom("lib::far").Build()]) { Name = "app" };
        result = Compiler.Compile(importing);
        var error = Assert.Single(result.TypeErrors);
        Assert.Equal((TypeErrorKind.LinkageViolation, "app", "the module has imports: compile it with CompileObject and link it"), (error.Kind, error.Item, error.Message));
        Assert.True(Compiler.CompileObject(importing).Success);
    }
}
