namespace Larva.Hir.Lowering
{
    using Larva.IR;
    using H = Larva.Hir;
    using IR = Larva.IR;

    /// <summary>
    /// Equality, hash and text for any type: <c>System.Runtime.Records.Same</c>, <c>HashOf</c> and <c>TextOf</c> ask for
    /// <c>IHashable.Equals</c>, <c>IHashable.Hash</c> and <c>IToString.ToString</c> on their type parameter, and a compiler
    /// calls them for a field of any type (a generic record's, a tuple's). A type that implements the interface answers
    /// directly once generics are resolved, and a value without an <c>Equals</c> of its own is compared field by field, as
    /// its <c>==</c> is (or by its <c>op ==</c>: <see cref="ValueEquality"/>); for the others this registers the last resorts:
    /// <list type="bullet">
    /// <item>an object (a handle): <c>Records.SameObject</c>, <c>ObjectHash</c>, <c>ObjectText</c> (the same object, any's
    /// virtual <c>Hash()</c> and <c>ToString()</c>);</item>
    /// <item>a nullable object: null against null, else its object's answer;</item>
    /// <item>another nullable, an array: null against null, element by element (<c>Records.SameNullable</c>, <c>Equal</c>…);</item>
    /// <item>anything else: <c>Records.NoSame</c>, <c>NoHash</c>, <c>NoText</c>.</item>
    /// </list>
    /// </summary>
    public sealed partial class HirLowerer
    {
        private void RegisterStructural()
        {
            int records = Assembly.Types.FindIndex(t => t.FullName == "System.Runtime.Records");
            int hashable = Assembly.Types.FindIndex(t => t.FullName == "System.IHashable");
            int toString = Assembly.Types.FindIndex(t => t.FullName == "System.IToString");
            int text = Assembly.Types.FindIndex(t => t.FullName == "System.String");
            if (records < 0 || hashable < 0 || toString < 0 || text < 0)
                return;
            int Method(int type, string name, int parameters) =>
                Assembly.Types[type].Methods.FindIndex(m => m.Name == name && m.Parameters.Count == parameters);
            int? Function(string name, int parameters) =>
                Method(records, name, parameters) is int m and >= 0 && MethodFunctions.TryGetValue(H.MemberToken.Def(records, m), out int f) ? f : null;
            int equals = Method(hashable, "Equals", 1), hash = Method(hashable, "Hash", 0), show = Method(toString, "ToString", 0);
            if (equals < 0 || hash < 0 || show < 0)
                return;
            var context = new GenericContext(0);
            var str = Lower(new H.NamedType(H.TypeToken.Def(text), [H.HirType.U8]), "System.Runtime.Records", context);
            var kinds = new (string Requirement, int Arity, IrType Result, string Object, string Value)[]
            {
                (RequirementName(Types[hashable], Assembly.Types[hashable].Methods[equals]), 2, IrType.Bool, "SameObject", "NoSame"),
                (RequirementName(Types[hashable], Assembly.Types[hashable].Methods[hash]), 1, IrType.U64, "ObjectHash", "NoHash"),
                (RequirementName(Types[toString], Assembly.Types[toString].Methods[show]), 1, str, "ObjectText", "NoText"),
            };
            string fallback = Requirements.FallbackSuffix;
            foreach (var (requirement, arity, result, objectName, valueName) in kinds)
            {
                if (Function(objectName, arity) is int objectFunction)
                    Implementations.Add(new Implementation(requirement + fallback, AddFunction(ObjectFallback(requirement, arity, result, objectFunction))));
                if (Function("NullText", 0) is int nullText)
                    Implementations.Add(new Implementation(requirement + fallback, AddFunction(NullableFallback(requirement, arity, result, nullText))));
                foreach (string shape in arity == 2 ? new[] { "SameNullable", "Equal" } : result == IrType.U64 ? ["HashNullable", "Hash"] : ["TextNullable", "Text"])
                {
                    if (Function(shape, arity) is int shaped)
                        Implementations.Add(new Implementation(requirement + fallback, shaped));
                }
                if (Function(valueName, arity) is int valueFunction)
                    Implementations.Add(new Implementation(requirement + fallback + fallback, valueFunction));
            }
            // An enum has a ToString() of its own (its member's name), and no interface that says so.
            foreach (var info in Types.Where(t => t.IsEnum && t.GenericCount == 0))
            {
                int own = info.Definition.Methods.FindIndex(m => !m.IsStatic && m.Name == "ToString" && m.Parameters.Count == 0);
                if (own >= 0 && MethodFunctions.TryGetValue(H.MemberToken.Def(info.Index, own), out int named))
                    Implementations.Add(new Implementation(kinds[2].Requirement, named));
            }
            if (Method(records, "Same", 2) is var same and >= 0)
                ValueEquality(kinds[0].Requirement, H.MemberToken.Def(records, same), hashable);
        }

        /// <summary>
        /// The <c>Equals</c> generic code finds for a type that implements none: its <c>op ==</c> when it declares one, else
        /// (a value) its fields one by one, so a <c>T</c> compares as the type does outside generic code.
        /// </summary>
        private void ValueEquality(string requirement, H.MemberToken same, int hashable)
        {
            bool counted = (Options.Gc.Capabilities & GcCapabilities.RefCounting) != 0;
            foreach (var info in Types)
            {
                var type = info.Definition;
                if (type.Kind is not (H.TypeKind.Struct or H.TypeKind.Class) || info.IsPrimitive || (type.Flags & (H.TypeFlags.Static | H.TypeFlags.Generated)) != 0
                    || type.Interfaces.Any(i => i is H.NamedType { Type: { IsDefinition: true } at } && at.Index == hashable))
                    continue;
                var self = new H.NamedType(H.TypeToken.Def(info.Index), OwnParameters(info));
                H.Expr a = new H.ParamExpr(0, self), b = new H.ParamExpr(1, self);
                var body = Declared(self, a, b);
                if (body is null)
                {
                    var fields = Enumerable.Range(0, type.Fields.Count).Where(f => (type.Fields[f].Flags & (H.FieldFlags.Static | H.FieldFlags.Const)) == 0).ToList();
                    // Where references are counted, a value that holds objects is not a type argument: generic code never sees it.
                    if (type.Kind != H.TypeKind.Struct || counted && HoldsObjects(self, []) || fields.Any(f => type.Fields[f].Type is H.InlineArrayType or H.PackExpansionType or H.ReferenceType))
                        continue;
                    foreach (int f in fields)
                    {
                        var member = H.MemberToken.Def(info.Index, f);
                        var field = type.Fields[f].Type;
                        H.Expr x = new H.FieldExpr(a, member, field), y = new H.FieldExpr(b, member, field);
                        var equal = Declared(field, x, y) ?? (field is H.PrimitiveType or H.PointerType ? new H.BinaryExpr(H.BinaryOp.Equal, x, y, H.HirType.Bool)
                            : new H.CallExpr(null, same, [field], [x, y], H.HirType.Bool));
                        body = body is null ? equal : new H.BinaryExpr(H.BinaryOp.And, body, equal, H.HirType.Bool);
                    }
                    body ??= new H.LiteralExpr(new H.BoolConstant(true), H.HirType.Bool);
                }
                string where = $"{info.Name}.$same";
                var context = new GenericContext(info.GenericCount);
                int function = Functions.Count;
                Functions.Add(null);
                var parameter = Lower(self, where, context);
                Plans.Add(new MethodPlan(info.Index, -1, function, null, [parameter, parameter], IrType.Bool)
                {
                    Name = where,
                    Generics = FunctionGenerics(info, null, where),
                    Synthetic = new H.MethodDef("$same", H.HirType.Bool, [new H.Parameter("a", self), new H.Parameter("b", self)])
                    {
                        Flags = H.MethodFlags.Static | H.MethodFlags.Generated,
                        Body = new H.HirBody([], new H.BlockStmt([new H.ReturnStmt(body)])),
                    },
                });
                Implementations.Add(new Implementation(requirement, function));
            }

            bool HoldsObjects(H.HirType type, HashSet<H.HirType> seen) => type switch
            {
                H.PrimitiveType or H.PointerType or H.GenericParamType or H.NativeFuncType => false,
                H.NullableType n => HoldsObjects(n.Inner, seen),
                H.NamedType { Type: { IsDefinition: true } at } named => Assembly.Types[at.Index].Kind switch
                {
                    H.TypeKind.Enum or H.TypeKind.Bitflags => false,
                    H.TypeKind.Struct => seen.Add(type) && Assembly.Types[at.Index].Fields.Any(f => (f.Flags & (H.FieldFlags.Static | H.FieldFlags.Const)) == 0
                        && HoldsObjects(Substitute(f.Type, named.Arguments), seen)),
                    _ => true,
                },
                _ => true,
            };

            // `a == b` through the type's own `op ==` on two of itself (null: it declares none).
            H.Expr? Declared(H.HirType type, H.Expr a, H.Expr b)
            {
                if (type is not H.NamedType { Type: { IsDefinition: true } at } named)
                    return null;
                var definition = Assembly.Types[at.Index];
                foreach (var op in definition.Operators.Where(o => o.Symbol == "=="))
                {
                    var method = definition.Methods[op.Method];
                    if (method.IsStatic && method.Generics.Count == 0 && method.Result == H.HirType.Bool && method.Parameters.Count == 2
                        && method.Parameters.All(p => Substitute(p.Type, named.Arguments) == type))
                        return new H.CallExpr(null, H.MemberToken.Def(at.Index, op.Method), named.Arguments, [a, b], H.HirType.Bool);
                }
                return null;
            }
        }

        /// <summary>An object of any class (<c>gc S</c>): as an <c>any</c>, to <paramref name="function"/> of System.Runtime.Records.</summary>
        private IrFunction ObjectFallback(string requirement, int arity, IrType result, int function)
        {
            var b = new FunctionBuilder($"{requirement}$object", result) { Unsafe = true, Linkage = Linkage.Internal };
            var handle = Handle(b.Generic("S"));
            var parameters = new int[arity];
            for (int a = 0; a < arity; a++)
                parameters[a] = b.Argument(handle, $"a{a}");
            var arguments = new List<Operand>();
            for (int a = 0; a < arity; a++)
            {
                int root = b.Local(RootHandle, null, mutable: true);
                b.Assign(root, Rvalue.HandleCast(Operand.Copy(parameters[a]), RootHandle));
                arguments.Add(Operand.Copy(root));
            }
            int done = b.NewBlock();
            b.Call(function, [.. arguments], FunctionBuilder.ReturnPlace, done);
            b.At(done).Return();
            return b.Build();
        }

        /// <summary>
        /// A nullable object (<c>?gc S</c>): equal when both are null or both hold equal objects; null hashes to 0 and shows
        /// as "null"; else the requirement for what it holds.
        /// </summary>
        private IrFunction NullableFallback(string requirement, int arity, IrType result, int nullText)
        {
            var b = new FunctionBuilder($"{requirement}$nullable", result) { Unsafe = true, Linkage = Linkage.Internal };
            var t = Handle(b.Generic("S"));
            var nullable = new OptionalType(t);
            var arguments = new int[arity];
            var inner = new int[arity];
            var isNull = new int[arity];
            for (int a = 0; a < arity; a++)
                arguments[a] = b.Argument(nullable, $"a{a}");
            for (int a = 0; a < arity; a++)
            {
                inner[a] = b.Local(t, null, mutable: true);
                isNull[a] = b.Local(IrType.Bool, null, mutable: true);
            }
            int f = b.Local(new FunctionType([.. Enumerable.Repeat(t, arity)], result), null, mutable: true);
            int some = b.NewBlock(), done = b.NewBlock();
            for (int a = 0; a < arity; a++)
                b.Assign(isNull[a], Rvalue.IsNull(new Place(arguments[a])));
            if (arity == 1)
            {
                int none = b.NewBlock();
                b.If(Operand.Copy(isNull[0]), none, some);
                if (result == IrType.U64)
                    b.At(none).Assign(FunctionBuilder.ReturnPlace, Rvalue.Use(Operand.Const(0, IrType.U64))).Return();
                else
                {
                    int shown = b.NewBlock();
                    b.At(none).Call(nullText, [], FunctionBuilder.ReturnPlace, shown);
                    b.At(shown).Return();
                }
            }
            else
            {
                // Both null: equal. One null: not. Neither: compare what they hold.
                int firstNull = b.NewBlock(), firstSome = b.NewBlock(), unequal = b.NewBlock();
                b.If(Operand.Copy(isNull[0]), firstNull, firstSome);
                b.At(firstNull).Assign(FunctionBuilder.ReturnPlace, Rvalue.Use(Operand.Copy(isNull[1]))).Return();
                b.At(firstSome).If(Operand.Copy(isNull[1]), unequal, some);
                b.At(unequal).Assign(FunctionBuilder.ReturnPlace, Rvalue.Use(Operand.Bool(false))).Return();
            }
            b.At(some);
            for (int a = 0; a < arity; a++)
                b.Assign(inner[a], Rvalue.Unwrap(Operand.Copy(arguments[a])));
            b.Assign(f, Rvalue.Implementation(new Requirement(requirement, [.. Enumerable.Repeat(t, arity)], result)))
             .CallIndirect(Operand.Copy(f), [.. inner.Select(i => Operand.Copy(i))], FunctionBuilder.ReturnPlace, done);
            b.At(done).Return();
            return b.Build();
        }
    }
}
