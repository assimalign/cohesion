using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlExpressionEvaluator
{
    private SqlFunction ResolveConstructorOverload(SqlFunctionCallExpression call, SqlFunction function) => function switch
    {
        SqlArrayAggregateFunction => ResolveArrayAggregate(call),
        SqlJsonScalarFunction scalar => new SqlJsonScalarFunction(ResolveJsonConstructor(call, scalar.Constructor)),
        SqlJsonAggregateFunction aggregate => new SqlJsonAggregateFunction(ResolveJsonConstructor(call, aggregate.Constructor)),
        _ => function,
    };

    private SqlJsonConstructor ResolveJsonConstructor(SqlFunctionCallExpression call, SqlJsonConstructor prototype)
    {
        prototype.CheckCall(call);
        var arguments = new SqlJsonConstructor.Argument[call.Arguments.Count];
        var types = new Dictionary<SqlExpression, DatabaseType>();
        bool jsonb = false;
        for (int index = 0; index < arguments.Length; index++)
        {
            var argument = call.Arguments[index];
            if ((prototype.IsConversion || prototype.Name == "JSONB_AGG") && argument is SqlLiteralExpression { LiteralType: SqlLiteralType.String or SqlLiteralType.Null })
            { throw SqlEvaluationException.FunctionArgumentTypeMismatch(prototype.Name, ErrorMessages.JsonConstructorUnknownArgument, prototype.Name + "(value)"); }
            var type = JsonOperandType(argument, types: types);
            if (prototype.Name == "ARRAY_TO_JSON" && type != DatabaseType.Array)
            { throw SqlEvaluationException.FunctionArgumentTypeMismatch(prototype.Name, SqlType.NameOf(type), "ARRAY_TO_JSON(array)"); }
            if (call.Quantifier == SqlSetQuantifier.Distinct && type == DatabaseType.Json)
            { throw new SqlPlanningException("CS05032", ErrorMessages.JsonAggregateDistinctType, argument.Location); }
            arguments[index] = new(type, type == DatabaseType.Decimal ? OutputTypeInfo(argument)?.Scale : null);
            jsonb |= type == DatabaseType.JsonBinary;
        }

        var options = call.JsonConstructor;
        var target = prototype.Result;
        if (options?.Returning is not null)
        {
            if (options.ReturningType is not { } type ||
                type.Type is not (DatabaseType.Json or DatabaseType.JsonBinary or DatabaseType.String or DatabaseType.Character or DatabaseType.Binary) ||
                type.Type == DatabaseType.Binary && type.MaxLength is not null)
            { throw new SqlPlanningException("CS01069", ErrorMessages.JsonConstructorReturning, call.Location); }
            target = SqlType.ForStorage(type);
        }
        else if (options is not null && jsonb) { target = SqlType.Jsonb; }

        return new SqlJsonConstructor(prototype.Name, target, options, arguments);
    }

    internal SqlBoundExpression[] BindJsonConstructorArguments(IReadOnlyList<SqlExpression> syntax)
    {
        var operands = new SqlBoundExpression[syntax.Count];
        var types = new Dictionary<SqlExpression, DatabaseType>();
        for (int index = 0; index < operands.Length; index++)
        {
            operands[index] = BindAlternativeOperand(syntax[index], out SqlCollationCandidate _, false, types, jsonPosition: true);
            CheckCollectionElement(operands[index]);
        }
        return operands;
    }
}
