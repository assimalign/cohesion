using System;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlExpressionEvaluator
{
    private DatabaseTypeInfo ArrayElement(SqlArrayExpression array)
    {
        if (array.Elements.Count == 0) { throw new SqlPlanningException(SqlArray.InvalidCode, ErrorMessages.EmptyArray, array.Location); }
        DatabaseType type = DatabaseType.Null;
        foreach (var element in array.Elements)
        {
            type = CombineRowType(type, element);
            if (type == DatabaseType.Array || SourceDomain(element) is not null) { throw SqlArray.Invalid(); }
        }
        return new DatabaseTypeInfo(type == DatabaseType.Null ? DatabaseType.String : type);
    }

    private SqlBoundExpression BindArray(SqlArrayExpression array, DatabaseTypeInfo? target, out SqlCollationCandidate collation)
    {
        SqlArray.CheckCount(array.Elements.Count);
        var element = target ?? ArrayElement(array);
        var items = new SqlBoundExpression[array.Elements.Count];
        collation = default;
        for (int i = 0; i < items.Length; i++)
        {
            var syntax = array.Elements[i];
            if (StaticTypeOf(syntax) == DatabaseType.Array) { throw SqlArray.Invalid(); }
            items[i] = Bind(syntax, out SqlCollationCandidate candidate);
            collation = SqlCollationCandidate.Fold(collation, candidate);
        }
        return new SqlBoundArray(element, items, target is not null);
    }

    private SqlArray EvaluateArray(SqlBoundArray array, object?[] row)
    {
        long size = 96 + 16L * array.Items.Length;
        SqlJsonPathExecution.CheckArraySize(size);
        var values = new object?[array.Items.Length];
        for (int i = 0; i < values.Length; i++)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            values[i] = EvaluateCore(array.Items[i], row);
            size += SqlHashJoinTable.ValueBytes(values[i]);
            SqlJsonPathExecution.CheckArraySize(size);
        }
        return SqlArray.Create(array.Element, values, array.ExplicitCast);
    }
}
