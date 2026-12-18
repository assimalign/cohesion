using System;
using System.Collections.Generic;
using System.Text.Json;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Language;

/// <summary>The executable OQL function vocabulary, arities, kinds and static result types.</summary>
public static class OqlFunctions
{
    private static readonly OqlFunction[] _functions =
    [
        new("GEO_DISTANCE", 2, 2, DatabaseType.Decimal),
        new("GEO_WITHIN", 2, 2, DatabaseType.Boolean),
        new("GEO_INTERSECTS", 2, 2, DatabaseType.Boolean),
        new("GEO_WITHIN_DISTANCE", 3, 3, DatabaseType.Boolean),
        new("PLANAR_WITHIN_BOX", 3, 3, DatabaseType.Boolean),
        new("PLANAR_WITHIN_CIRCLE", 3, 3, DatabaseType.Boolean),
        new("PLANAR_WITHIN_POLYGON", 2, 2, DatabaseType.Boolean),
        new("PLANAR_DISTANCE", 2, 2, DatabaseType.Decimal),
        new("VECTOR_DISTANCE", 3, 3, DatabaseType.Decimal),
        new("KNN_DISTANCE", 3, 3, DatabaseType.Decimal),
        new("APPROX_VECTOR_DISTANCE", 3, 3, DatabaseType.Decimal),
        new("ANN_DISTANCE", 3, 3, DatabaseType.Decimal),
        new("SEARCH", 2, 3, DatabaseType.Boolean),
        new("SEARCH_SCORE", 0, 1, DatabaseType.Decimal),
        new("META", 0, 1, DatabaseType.Json),
        new("COUNT", 1, 1, DatabaseType.Int64, true),
        new("SUM", 1, 1, DatabaseType.Decimal, true),
        new("AVG", 1, 1, DatabaseType.Decimal, true),
        new("MIN", 1, 1, DatabaseType.Null, true),
        new("MAX", 1, 1, DatabaseType.Null, true),
        new("ARRAY_AGG", 1, 1, DatabaseType.Json, true),
        new("BOOL_AND", 1, 1, DatabaseType.Boolean, true),
        new("BOOL_OR", 1, 1, DatabaseType.Boolean, true),
        new("EVERY", 1, 1, DatabaseType.Boolean, true),
        new("STDDEV", 1, 1, DatabaseType.Decimal, true),
        new("VARIANCE", 1, 1, DatabaseType.Decimal, true),
        new("ROW_NUMBER", 0, 0, DatabaseType.Int64),
        new("RANK", 0, 0, DatabaseType.Int64),
        new("DENSE_RANK", 0, 0, DatabaseType.Int64),
        new("PERCENT_RANK", 0, 0, DatabaseType.Decimal),
        new("CUME_DIST", 0, 0, DatabaseType.Decimal),
        new("NTILE", 1, 1, DatabaseType.Int64),
        new("LAG", 1, 3, DatabaseType.Null),
        new("LEAD", 1, 3, DatabaseType.Null),
        new("FIRST_VALUE", 1, 1, DatabaseType.Null),
        new("LAST_VALUE", 1, 1, DatabaseType.Null),
        new("NTH_VALUE", 2, 2, DatabaseType.Null),
        new("RATIO_TO_REPORT", 1, 1, DatabaseType.Decimal),
        new("LOWER", 1, 1, DatabaseType.String, false, JsonValueKind.String),
        new("UPPER", 1, 1, DatabaseType.String, false, JsonValueKind.String),
        new("LENGTH", 1, 1, DatabaseType.Int64, false, JsonValueKind.String),
        new("SUBSTR", 2, 3, DatabaseType.String, false, JsonValueKind.String, JsonValueKind.Number),
        new("POSITION", 2, 2, DatabaseType.Int64, false, JsonValueKind.String),
        new("CONTAINS", 2, 2, DatabaseType.Boolean, false, JsonValueKind.String),
        new("STARTS_WITH", 2, 2, DatabaseType.Boolean, false, JsonValueKind.String),
        new("ENDS_WITH", 2, 2, DatabaseType.Boolean, false, JsonValueKind.String),
        new("REPLACE", 3, 4, DatabaseType.String, false,
            JsonValueKind.String, JsonValueKind.String, JsonValueKind.String, JsonValueKind.Number),
        new("TRIM", 1, 2, DatabaseType.String, false, JsonValueKind.String),
        new("CONCAT", 2, int.MaxValue, DatabaseType.String, false, JsonValueKind.String),
        new("ABS", 1, 1, DatabaseType.Decimal, false, JsonValueKind.Number),
        new("ROUND", 1, 2, DatabaseType.Decimal, false, JsonValueKind.Number),
        new("TRUNC", 1, 2, DatabaseType.Decimal, false, JsonValueKind.Number),
        new("FLOOR", 1, 1, DatabaseType.Decimal, false, JsonValueKind.Number),
        new("CEIL", 1, 1, DatabaseType.Decimal, false, JsonValueKind.Number),
        new("POWER", 2, 2, DatabaseType.Decimal, false, JsonValueKind.Number),
        new("SQRT", 1, 1, DatabaseType.Decimal, false, JsonValueKind.Number),
        new("NOW_STR", 0, 0, DatabaseType.String),
        new("NOW_MILLIS", 0, 0, DatabaseType.Int64),
        new("STR_TO_MILLIS", 1, 1, DatabaseType.Int64, false, JsonValueKind.String),
        new("MILLIS_TO_STR", 1, 1, DatabaseType.String, false, JsonValueKind.Number),
        new("TYPE", 1, 1, DatabaseType.String),
        new("IS_ARRAY", 1, 1, DatabaseType.Boolean),
        new("IS_OBJECT", 1, 1, DatabaseType.Boolean),
        new("IS_STRING", 1, 1, DatabaseType.Boolean),
        new("IS_NUMBER", 1, 1, DatabaseType.Boolean),
        new("IS_BOOLEAN", 1, 1, DatabaseType.Boolean),
        new("ARRAY_LENGTH", 1, 1, DatabaseType.Int64, false, JsonValueKind.Array),
        new("ARRAY_CONTAINS", 2, 2, DatabaseType.Boolean, false, JsonValueKind.Array, JsonValueKind.Undefined),
        new("COALESCE", 2, int.MaxValue, DatabaseType.Null),
        new("IFMISSING", 2, int.MaxValue, DatabaseType.Null),
        new("IFNULL", 2, int.MaxValue, DatabaseType.Null),
        new("IFMISSINGORNULL", 2, int.MaxValue, DatabaseType.Null),
    ];
    private static readonly IReadOnlyList<OqlFunction> _all = Array.AsReadOnly(_functions);

    /// <summary>Gets the immutable function table in declaration order.</summary>
    public static IReadOnlyList<OqlFunction> All => _all;

    /// <summary>Finds an executable function by its case-insensitive name.</summary>
    /// <param name="name">The function name.</param>
    /// <returns>The definition, or null for an unknown function.</returns>
    public static OqlFunction? Find(string name)
    {
        if (name is null) { return null; }
        foreach (var function in _functions)
        {
            if (string.Equals(function.Name, name, StringComparison.OrdinalIgnoreCase)) { return function; }
        }
        return null;
    }
}
