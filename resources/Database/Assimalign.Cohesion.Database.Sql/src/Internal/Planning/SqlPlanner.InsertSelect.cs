using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    private bool _inferringAssignment;

    /// <summary>
    /// Validates the source shape before execution, including queries that return
    /// no rows. Value-dependent conversions are checked by the shared insert path.
    /// </summary>
    private SqlInsertSelectPlan PlanInsertSelect(SqlCatalogTable table, IReadOnlyList<int> targetOrdinals,
        SqlQueryBodyExpression source, SqlIdentityOverride overriding, bool implicitList)
    {
        SqlPlan plan;
        _inferringAssignment = _functions.Types.HasApplicationCasts;
        if (_functions.Types.HasEnums)
        {
            for (int i = 0; i < table.Columns.Count; i++)
            {
                if (table.Columns[i].Enum is not null) { _inferringAssignment = true; break; }
            }
        }
        try { plan = PlanQuery(source); }
        finally { _inferringAssignment = false; }
        var projections = InsertSourceProjections(plan);
        if (table.HasGeneratedColumns && implicitList && projections.Count < targetOrdinals.Count)
        {
            targetOrdinals = Enumerable.Range(0, projections.Count).ToArray();
        }
        if (projections.Count != targetOrdinals.Count)
        {
            throw new SqlPlanningException("CS05013",
                string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.InsertSelectWidth, projections.Count, targetOrdinals.Count), source.Location);
        }
        for (int i = 0; i < projections.Count; i++)
        {
            var target = table.Columns[targetOrdinals[i]];
            ValidateGeneratedWrite(target, null);
            if (table.HasGeneratedColumns && target.Identity is { IsAlways: true } && overriding == SqlIdentityOverride.None)
            {
                throw SqlPlanningException.IdentityViolation(target.Name, ErrorMessages.IdentityInsertForbidden);
            }
            if (projections[i].HasUnresolvedResult) { SqlWindowBinding.Include(SqlWindowUsage.UnknownRead); }
            var sourceType = projections[i].Type;
            // Write includes target domain checks after the source dependency test.
            SqlWindowBinding.Assignment(target, sourceType, projections[i].Metadata?.DomainName, checkDomain: false);
            if (target.Enum is { } enumeration && sourceType != DatabaseType.Null &&
                projections[i].Expression is not (SqlLiteralExpression { LiteralType: SqlLiteralType.String } or SqlParameterExpression) &&
                (projections[i].Metadata?.DomainName is not { } name || _functions.Types.Find(name)?.Enum != enumeration))
            {
                throw SqlEnumOperations.Mismatch().At(source.Location);
            }
            if (!CanAssignInsertType(sourceType, target.Type.Type))
            {
                throw new SqlPlanningException("CS05013",
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlPlannerPlanInsertSelectSqlPlanning, i + 1, sourceType, target.Name, target.Type.Type), source.Location);
            }
            if (target.Identity is not null && overriding == SqlIdentityOverride.User)
            { ValidateIgnoredIdentityInput(target, sourceType, projections[i].Value, projections[i].Expression); }
        }
        return overriding == SqlIdentityOverride.None ? new SqlInsertSelectPlan(table, targetOrdinals, plan)
            : new SqlIdentityInsertSelectPlan(table, targetOrdinals, plan, overriding);
    }

    /// <summary>Reads projected types through the closed query plan family.</summary>
    private IReadOnlyList<SqlProjection> InsertSourceProjections(SqlPlan plan)
    {
        var (projections, columns, bindings) = QueryOutput(plan);
        var evaluator = new SqlExpressionEvaluator(columns, _parameters, bindings, defaultCollation: _catalog.DefaultCollation, functions: _functions, cancellationToken: _cancellationToken);
        return projections.Select(projection => projection.Type == DatabaseType.Null && projection.Expression is not null
            ? projection with { Type = evaluator.ProjectionType(projection.Expression) }
            : projection).ToArray();
    }

    /// <summary>
    /// Mirrors the implicit conversion families of literal insertion. Unknown or
    /// NULL results are validated as values; incompatible declared types fail even
    /// when the source is empty.
    /// </summary>
    private static bool CanAssignInsertType(DatabaseType source, DatabaseType target)
    {
        if (source == DatabaseType.Null || source == target || target is DatabaseType.String or DatabaseType.Character or DatabaseType.Json)
        {
            return true;
        }
        static bool IsNumber(DatabaseType type) => type is DatabaseType.Int8 or DatabaseType.Int16
            or DatabaseType.Int32 or DatabaseType.Int64 or DatabaseType.Float32 or DatabaseType.Float64 or DatabaseType.Decimal;

        return target switch
        {
            DatabaseType.Geometry or DatabaseType.Geography => SqlSpatialModifier.IsSpatial(source) || source is DatabaseType.String or DatabaseType.Character,
            DatabaseType.Array => source is DatabaseType.String or DatabaseType.Character,
            DatabaseType.Boolean => IsNumber(source) || source is DatabaseType.String or DatabaseType.Character or DatabaseType.Json,
            DatabaseType.Int8 or DatabaseType.Int16 or DatabaseType.Int32 or DatabaseType.Int64
                or DatabaseType.Float32 or DatabaseType.Float64 or DatabaseType.Decimal
                => IsNumber(source) || source is DatabaseType.Boolean or DatabaseType.String or DatabaseType.Character or DatabaseType.Json,
            DatabaseType.Binary => source is DatabaseType.Binary or DatabaseType.JsonBinary,
            DatabaseType.JsonBinary => source is DatabaseType.Binary or DatabaseType.Json or DatabaseType.String or DatabaseType.Character,
            DatabaseType.Date => source is DatabaseType.String or DatabaseType.Character or DatabaseType.Json or DatabaseType.DateTime,
            DatabaseType.Time or DatabaseType.DateTime or DatabaseType.DateTimeOffset or DatabaseType.TimeSpan or DatabaseType.Guid
                => source is DatabaseType.String or DatabaseType.Character or DatabaseType.Json,
            _ => false,
        };
    }
}
