using System;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed class SqlArrayFunction : SqlScalarFunction
{
    internal static readonly DatabaseTypeInfo TextElement = new(DatabaseType.String);
    internal static readonly DatabaseTypeInfo IntegerElement = new(DatabaseType.Int32);

    internal static bool IsName(string name)
        => name.Equals("CARDINALITY", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("STRING_TO_ARRAY", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("REGEXP_MATCH", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("REGEXP_SPLIT_TO_ARRAY", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("ARRAY_AGG", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("ARRAY_", StringComparison.OrdinalIgnoreCase) && name.ToUpperInvariant() is
                "ARRAY_LENGTH" or "ARRAY_POSITION" or "ARRAY_POSITIONS" or "ARRAY_APPEND" or "ARRAY_PREPEND" or
                "ARRAY_CAT" or "ARRAY_REMOVE" or "ARRAY_REPLACE" or "ARRAY_TO_STRING";

    internal SqlArrayFunction(string name, int arity, DatabaseTypeInfo result)
        : base(name, CreateParameters(arity), SqlType.ForStorage(result),
            SqlFunctionVolatility.Immutable, SqlNullBehavior.CalledOnNullInput)
    {
    }

    // The binder checks the relationship between array and scalar arguments,
    // including element types that the catalog's scalar overload lattice cannot see.
    private static SqlType[] CreateParameters(int arity)
    {
        var parameters = new SqlType[arity];
        Array.Fill(parameters, SqlType.Any);
        return parameters;
    }

    protected override SqlValue InvokeCore(scoped in SqlArguments arguments)
    {
        var values = new object?[arguments.Count];
        DatabaseTypeInfo? element = null;
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = arguments[i].ToObject();
            if (values[i] is SqlArray array) { element ??= array.Element; }
        }
        if (element is null && (Name is "ARRAY_APPEND" or "ARRAY_PREPEND"))
        {
            var type = arguments[Name == "ARRAY_APPEND" ? 1 : 0].Type;
            element = type == DatabaseType.Null ? TextElement : new DatabaseTypeInfo(type);
        }
        return SqlValue.FromObject(SqlArrayOperations.Evaluate(Name, values, element ?? TextElement,
            arguments.Context.Collation, SqlJsonPathExecution.ForExpression(arguments.Context.CancellationToken)));
    }
}
