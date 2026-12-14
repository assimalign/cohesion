using System;
using System.Collections.Generic;
using System.Globalization;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanner
{
    private SqlCatalogColumn PlanGeneration(SqlCatalogTable table, int ordinal, SqlExpression expression, bool isVirtual,
        IReadOnlyList<SqlColumnDefinition>? declarations = null)
    {
        SqlPlanExecutor.BindGeneration(table, ordinal, _catalog.DefaultCollation, _functions, _cancellationToken,
            out var generation, expression, declarations, isVirtual);
        return table.Columns[ordinal].WithGeneration(generation);
    }

    private SqlAlterColumnPlan PlanDropExpression(SqlTableReference reference, SqlAlterDropExpressionAction action)
    {
        var table = ResolveTable(reference);
        var column = table.Columns[FindColumnOrdinal(table, action.ColumnName)];
        if (column.IsVirtual)
        {
            throw new SqlPlanningException("CS03090", string.Format(CultureInfo.CurrentCulture, ErrorMessages.VirtualDropExpression, column.Name));
        }
        if (column.Generation is null && !action.IfExists)
        {
            throw new SqlPlanningException("CS03089", string.Format(CultureInfo.CurrentCulture, ErrorMessages.GeneratedRequired, column.Name));
        }
        return new SqlAlterColumnPlan(table, column.Generation is null ? column : column.WithGeneration(null));
    }

    internal static void RequireStoredKey(SqlCatalogColumn column)
    {
        if (column.IsVirtual)
        {
            throw new SqlPlanningException("CS03090", string.Format(CultureInfo.CurrentCulture, ErrorMessages.VirtualKey, column.Name));
        }
    }

    internal static SqlPlanningException GeneratedAlter(string name)
        => new("CS03087", string.Format(CultureInfo.CurrentCulture, ErrorMessages.GeneratedAlter, name));

    private static void ValidateGeneratedWrite(SqlCatalogColumn column, SqlExpression? expression)
    {
        if (column.Generation is not null && expression is not SqlDefaultExpression)
        {
            throw new SqlPlanningException("CS03088", string.Format(CultureInfo.CurrentCulture, ErrorMessages.GeneratedWrite,
                column.Name), expression?.Location);
        }
    }
}
