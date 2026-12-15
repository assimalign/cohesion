using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A SQL function's relational result contract. TABLE has named outputs, SETOF T has one
/// unnamed output, and SETOF RECORD takes its output descriptor from each FROM item.
/// </summary>
[DebuggerDisplay("{Declaration,nq}")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlFunctionResultSet
{
    private SqlFunctionResultSet(string[] names, SqlType[] types)
    {
        Names = names;
        Types = types;
    }

    internal string[] Names { get; }
    internal SqlType[] Types { get; }
    internal bool IsRecord => Types.Length == 0;

    // The existing function registry needs a concrete type for overload registration.
    // Only inputs participate in that choice. Scalar binding rejects this entire family
    // before it can expose the first field or the open record's placeholder.
    internal SqlType RegistrationType => IsRecord ? SqlType.Text : Types[0];

    internal string Declaration => IsRecord ? "SETOF RECORD"
        : Names.Length == 0 ? "SETOF " + SqlDefinitionBinder.TypeName(Types[0])
        : "TABLE(" + string.Join(", ", Names.Select((name, index) =>
            SqlObjectIdentity.Quote(name) + " " + SqlDefinitionBinder.TypeName(Types[index]))) + ")";

    internal static bool IsSet(string declaration)
        => declaration.StartsWith("SETOF ", StringComparison.Ordinal) || declaration.StartsWith("TABLE(", StringComparison.Ordinal);

    // The catalog's ReturnType is the canonical SQL spelling. Reuse the declaration
    // grammar to handle type arguments, commas and doubled quotes inside identifiers.
    internal static SqlFunctionResultSet? Load(string declaration, SqlFunctionEnvironment environment)
    {
        if (!IsSet(declaration)) { return null; }
        try
        {
            var request = SqlQueryRequest.FromSql("CREATE FUNCTION __result() RETURNS " + declaration +
                " BEGIN ATOMIC SELECT NULL; END", null, SqlQueryRequest.CeilingParserOptions);
            if (request.Statement.SqlExpression is SqlCreateFunctionExpression { ReturnsSet: true } create &&
                Declare(create, environment) is { } shape && shape.Declaration == declaration)
            { return shape; }
        }
        catch (DatabaseParseException failure)
        { throw new SqlExecutionException(SqlExecutionException.DamagedDefinitionCode, failure.Message, failure); }
        throw new SqlExecutionException(SqlExecutionException.DamagedDefinitionCode, ErrorMessages.SqlCatalogFunctionArgument);
    }

    internal static SqlFunctionResultSet? Declare(SqlCreateFunctionExpression create, SqlFunctionEnvironment environment)
    {
        if (!create.ReturnsSet) { return null; }
        if (create.ReturnColumns.Count > 0)
        { return Resolve(create.ReturnColumns, environment, create.Location, recordList: false); }
        if (create.ReturnType.Equals("RECORD", StringComparison.OrdinalIgnoreCase)) { return new([], []); }
        return new([], [DeclaredType(create.ReturnType, environment, create.Location)]);
    }

    internal static SqlFunctionResultSet Resolve(IReadOnlyList<SqlFunctionParameter> columns,
        SqlFunctionEnvironment environment, Location? location, bool recordList)
    {
        var names = new string[columns.Count];
        var types = new SqlType[columns.Count];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < names.Length; i++)
        {
            names[i] = columns[i].Name;
            if (string.IsNullOrWhiteSpace(names[i]) || !seen.Add(names[i]))
            {
                throw new SqlPlanningException(recordList ? "CS01093" : SqlDefinitionBinder.DefinitionCode,
                    ErrorMessages.FunctionOutputNames, location);
            }
            types[i] = recordList ? SqlDefinitionBinder.ResolveType(columns[i].DataType, environment, location)
                : DeclaredType(columns[i].DataType, environment, location);
            if (types[i].Storage.Type == DatabaseType.Array) { throw new SqlPlanningException("CK00001", ErrorMessages.ArrayUnsupported, location); }
        }
        return new(names, types);
    }

    private static SqlType DeclaredType(string name, SqlFunctionEnvironment environment, Location? location)
    {
        var type = SqlDefinitionBinder.ResolveType(name, environment, location);
        if (type.Storage.Type == DatabaseType.Array) { throw new SqlPlanningException("CK00001", ErrorMessages.ArrayUnsupported, location); }
        // pg_proc stores type identities. A typmod belongs to a call's record
        // descriptor or a domain, and is discarded in a function declaration.
        return type.IsDomain ? type : SqlType.ForStorage(new DatabaseTypeInfo(type.Storage.Type));
    }

    internal SqlBoundCast[] BindOutputs(string name, IReadOnlyList<SqlProjection> projections,
        SqlFunctionEnvironment environment, Collation collation, Location? location, bool recordList)
    {
        // PostgreSQL check_sql_fn_retval_ext checks even empty results and inserts
        // assignment casts. The executor applies each prepared cast to its output slot.
        string code = recordList ? "CS01093" : SqlDefinitionBinder.DefinitionCode;
        if (projections.Count != Types.Length)
        {
            throw new SqlPlanningException(code, string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.FunctionOutputWidth, name, Types.Length, projections.Count), location);
        }
        var outputs = new SqlBoundCast[Types.Length];
        for (int i = 0; i < outputs.Length; i++)
        {
            var projection = projections[i];
            var target = Types[i];
            var domain = projection.Metadata?.DomainName is { } sourceName ? environment.Types.Find(sourceName) : null;
            var source = projection.Type == DatabaseType.Null ? DatabaseType.String : projection.Type;
            var casts = environment.Types.ResolveCasts(domain, target);
            var cast = source == DatabaseType.Array ? null : casts[(int)source];
            if (cast?.Context == SqlCastContext.Explicit || cast is null && source != target.Storage.Type)
            {
                throw new SqlPlanningException(code, string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.FunctionOutputType, name, i + 1, SqlType.NameOf(source), target.Name), location);
            }
            // Each ResolveCasts array belongs to this output. Preserve custom casts
            // and the general evaluator's semantics. PostgreSQL numeric.c rounds a
            // result to an integer before checking its range. float.c uses rint.
            if (cast is not null && SqlStandardCasts.Contains(cast))
            {
                if (source is DatabaseType.Decimal or DatabaseType.Float32 or DatabaseType.Float64 &&
                    target.Storage.Type is DatabaseType.Int16 or DatabaseType.Int32 or DatabaseType.Int64)
                {
                    casts[(int)source] = new SqlCast(cast.Source, cast.Target, cast.Context, value =>
                        cast.Apply(value switch
                        {
                            decimal number => decimal.Round(number, MidpointRounding.AwayFromZero),
                            float number => MathF.Round(number),
                            double number => Math.Round(number),
                            _ => value,
                        }));
                }
                else if (source == DatabaseType.Boolean && target.Storage.Type is DatabaseType.String or DatabaseType.Character)
                {
                    casts[(int)source] = new SqlCast(cast.Source, cast.Target, cast.Context,
                        static value => (bool)value ? "true" : "false");
                }
            }
            outputs[i] = new SqlBoundCast(new SqlBoundColumn(i), target.Name, target, casts,
                environment.Database, collation, location, source, assignment: true);
        }
        return outputs;
    }

    private sealed class DebugView
    {
        public DebugView(SqlFunctionResultSet value) { _ = value; }
    }
}
