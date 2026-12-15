using System;
using System.Globalization;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>The bound output and argument types of a JSON constructor or aggregate.</summary>
[System.Diagnostics.DebuggerDisplay("{Name,nq}")]
internal sealed class SqlJsonConstructor
{
    internal SqlJsonConstructor(string name, SqlType result, SqlJsonConstructorOptions? options = null, Argument[]? arguments = null)
    {
        Name = name;
        Result = result;
        Arguments = arguments ?? [];
        IsObject = name is "JSON_OBJECT" or "JSON_OBJECTAGG" or "JSONB_BUILD_OBJECT" or "JSONB_OBJECT_AGG";
        IsAggregate = name is "JSON_OBJECTAGG" or "JSON_ARRAYAGG" or "JSONB_AGG" or "JSONB_OBJECT_AGG";
        AbsentOnNull = options?.AbsentOnNull ?? name is "JSON_ARRAY" or "JSON_ARRAYAGG";
        UniqueKeys = options?.WithUniqueKeys == true;
    }

    internal string Name { get; }
    internal SqlType Result { get; }
    internal Argument[] Arguments { get; }
    internal bool IsObject { get; }
    internal bool IsAggregate { get; }
    internal bool AbsentOnNull { get; }
    internal bool UniqueKeys { get; }
    internal bool IsConversion => Name is "TO_JSONB" or "TO_JSON" or "ARRAY_TO_JSON";
    internal bool IsJsonb => Result.Storage.Type == DatabaseType.JsonBinary;

    internal Argument ArgumentAt(int index) => index < Arguments.Length ? Arguments[index] : default;

    internal void CheckCall(SqlFunctionCallExpression call)
    {
        if (call.JsonConstructor is null && Name is "JSON_OBJECT" or "JSON_ARRAY" or "JSON_OBJECTAGG" or "JSON_ARRAYAGG")
        { throw SqlEvaluationException.FunctionArgumentTypeMismatch(Name, ErrorMessages.JsonConstructorOrdinaryCall, Name); }
        if (IsObject && (call.Arguments.Count & 1) != 0)
        {
            throw SqlEvaluationException.FunctionSignatureMismatch(Name, ErrorMessages.JsonConstructorPairedArguments,
                call.Arguments.Count.ToString(CultureInfo.InvariantCulture), Name + "(key, value, ...)");
        }
    }

    internal readonly record struct Argument(DatabaseType Type, int? Scale);
}
