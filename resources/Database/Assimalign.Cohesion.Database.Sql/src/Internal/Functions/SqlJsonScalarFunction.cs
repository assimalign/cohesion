using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>Converts a single value or constructs a JSON array or object.</summary>
[System.Diagnostics.DebuggerDisplay("{Name,nq}")]
internal sealed class SqlJsonScalarFunction : SqlScalarFunction
{
    internal SqlJsonScalarFunction(SqlJsonConstructor constructor)
        : base(constructor.Name, constructor.IsConversion ? [SqlType.Any] : [], constructor.Result,
            SqlFunctionVolatility.Immutable, constructor.IsConversion
                ? SqlNullBehavior.ReturnsNullOnNullInput : SqlNullBehavior.CalledOnNullInput,
            variadicParameter: constructor.IsConversion ? null : SqlType.Any)
    {
        Constructor = constructor;
    }

    internal SqlJsonConstructor Constructor { get; }

    protected override SqlValue InvokeCore(scoped in SqlArguments arguments)
    {
        if (Name == "TO_JSONB" && arguments[0].Type == DatabaseType.JsonBinary) { return arguments[0]; }
        using var writer = new SqlJsonConstructorWriter(Constructor, arguments.Context.CancellationToken);
        if (Constructor.IsConversion) { return writer.Convert(arguments[0]); }
        for (int index = 0; index < arguments.Count;)
        {
            if (Constructor.IsObject) { writer.AddPair(arguments[index], arguments[index + 1], index); index += 2; }
            else { writer.AddItem(arguments[index], index++); }
        }
        return writer.Finish();
    }
}
