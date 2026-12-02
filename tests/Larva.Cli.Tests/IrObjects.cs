using System.Reflection;

namespace Larva.Cli.Tests;

/// <summary>
/// Larva objects (<c>.lvo</c>) for <c>larva link</c> and <c>larva native</c>, made with the Larva.IR library of the larva
/// under test (its <c>Larva.IR.dll</c>, loaded from beside <c>larva.dll</c>: this project does not reference it). The
/// module <c>calc</c>: <c>main() -&gt; i64 { 42 }</c>, <c>add(a, b) -&gt; i64 { a + b }</c> and
/// <c>quotient(a, b) -&gt; i64 { a / b }</c>.
/// </summary>
internal static class IrObjects
{
    private static readonly Lazy<Assembly> ir = new(() => Assembly.LoadFrom(Path.Combine(Path.GetDirectoryName(LarvaProcess.Dll)!, "Larva.IR.dll")));

    private static Type TypeOf(string name) => ir.Value.GetType(name, throwOnError: true)!;

    private static object Static(string type, string member) =>
        TypeOf(type).GetField(member, BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
        ?? TypeOf(type).GetProperty(member, BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

    /// <summary>The public method of that name whose parameters take these arguments (the rest left to their defaults), called.</summary>
    private static object? Invoke(Type type, object? target, string name, params object?[] arguments)
    {
        var flags = BindingFlags.Public | (target is null ? BindingFlags.Static : BindingFlags.Instance);
        foreach (var method in type.GetMethods(flags).Where(m => m.Name == name))
        {
            var parameters = method.GetParameters();
            if (parameters.Length < arguments.Length
                || parameters.Skip(arguments.Length).Any(p => !p.HasDefaultValue && !p.IsDefined(typeof(ParamArrayAttribute)))
                || !arguments.Select((a, i) => a is null ? !parameters[i].ParameterType.IsValueType : parameters[i].ParameterType.IsInstanceOfType(a)).All(fits => fits))
                continue;
            object?[] all = [.. arguments, .. parameters.Skip(arguments.Length).Select(p => p.IsDefined(typeof(ParamArrayAttribute))
                ? Array.CreateInstance(p.ParameterType.GetElementType()!, 0) : p.DefaultValue)];
            return method.Invoke(target, all);
        }
        throw new MissingMethodException(type.FullName, name);
    }

    private static object? Call(object target, string name, params object?[] arguments) => Invoke(target.GetType(), target, name, arguments);

    private static object Place(int local) => Activator.CreateInstance(TypeOf("Larva.IR.Place"), local, Array.CreateInstance(TypeOf("Larva.IR.Projection"), 0))!;

    private static object Copy(int local) => Invoke(TypeOf("Larva.IR.Operand"), null, "Copy", Place(local))!;

    /// <summary><c>name(a: i64, b: i64) -&gt; i64 { a op b }</c>.</summary>
    private static object Binary(string name, string op)
    {
        object i64 = Static("Larva.IR.IrType", "I64");
        object builder = Activator.CreateInstance(TypeOf("Larva.IR.FunctionBuilder"), name, i64)!;
        int a = (int)Call(builder, "Argument", i64, "a")!, b = (int)Call(builder, "Argument", i64, "b")!;
        object value = Invoke(TypeOf("Larva.IR.Rvalue"), null, "Binary", Enum.Parse(TypeOf("Larva.IR.BinaryOp"), op), Copy(a), Copy(b))!;
        Call(Call(builder, "Assign", Static("Larva.IR.FunctionBuilder", "ReturnPlace"), value)!, "Return");
        return Call(builder, "Build")!;
    }

    /// <summary><c>main() -&gt; i64 { 42 }</c>.</summary>
    private static object Main()
    {
        object i64 = Static("Larva.IR.IrType", "I64");
        object builder = Activator.CreateInstance(TypeOf("Larva.IR.FunctionBuilder"), "main", i64)!;
        object constant = Invoke(TypeOf("Larva.IR.Operand"), null, "Int", new System.Numerics.BigInteger(42), i64)!;
        object value = Invoke(TypeOf("Larva.IR.Rvalue"), null, "Use", constant)!;
        Call(Call(builder, "Assign", Static("Larva.IR.FunctionBuilder", "ReturnPlace"), value)!, "Return");
        return Call(builder, "Build")!;
    }

    /// <summary>The module <c>calc</c> compiled to an object and saved at <paramref name="path"/>; the path.</summary>
    public static string Calc(string path)
    {
        var functions = Array.CreateInstance(TypeOf("Larva.IR.IrFunction"), 3);
        functions.SetValue(Main(), 0);
        functions.SetValue(Binary("add", "Add"), 1);
        functions.SetValue(Binary("quotient", "Div"), 2);
        object module = Activator.CreateInstance(TypeOf("Larva.IR.IrModule"), Array.CreateInstance(TypeOf("Larva.IR.StructDef"), 0), functions)!;
        module.GetType().GetProperty("Name")!.SetValue(module, "calc");
        object result = Invoke(TypeOf("Larva.IR.Compiler"), null, "CompileObject", module)!;
        object? compiled = result.GetType().GetProperty("Object")!.GetValue(result);
        Assert.True(compiled is not null, "the module compiles: " + string.Join("; ", (IEnumerable<object>)result.GetType().GetProperty("TypeErrors")!.GetValue(result)!));
        Invoke(TypeOf("Larva.IR.Linking.ObjectFile"), null, "Save", compiled, path);
        return path;
    }
}
