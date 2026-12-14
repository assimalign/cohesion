using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// A lateral body's lexical parent containing the preceding inputs at its FROM level.
/// </summary>
internal sealed class SqlLateralScope : SqlCorrelationScope
{
    private readonly IReadOnlySet<int>? _inaccessible;
    private readonly SqlLateralScope? _groupPrefix;
    private readonly SortedSet<int> _columns = [];

    internal SqlLateralScope(int id, SqlExpressionEvaluator local, SqlCorrelationScope? parent,
        IReadOnlyList<SqlRelationBinding> bindings, IReadOnlySet<int>? inaccessible, SqlLateralScope? groupPrefix)
        : base(id, local, parent)
    {
        Bindings = bindings;
        _inaccessible = inaccessible;
        _groupPrefix = groupPrefix;
    }

    internal void CheckGroupAmbiguity(SqlColumnReferenceExpression column)
    {
        if (_groupPrefix is null || !HasName(column)) { return; }
        for (var prefix = _groupPrefix; prefix is not null; prefix = prefix._groupPrefix)
        {
            if (!prefix.HasName(column)) { continue; }
            throw new SqlPlanningException("CS01015", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ResolveLocalColumnSqlPlanning, column.TableAlias is null ? column.ColumnName : column.TableAlias + "." + column.ColumnName), column.Location);
        }
    }

    internal void CheckQualifier(SqlColumnReferenceExpression column)
    {
        if (_inaccessible is null || column.TableAlias is null) { return; }
        foreach (int i in _inaccessible)
        {
            var binding = Bindings![i];
            if ((column.SchemaName is null || binding.Source.Derived is not { IsCommonTable: true }) &&
                SqlExpressionEvaluator.MatchesQualifier(binding.Reference, column))
            { CheckAccess(binding.Offset, column); }
        }
    }

    private bool HasName(SqlColumnReferenceExpression column)
    {
        if (column.TableAlias is not null)
        {
            foreach (var binding in Bindings!)
            {
                if ((column.SchemaName is null || binding.Source.Derived is not { IsCommonTable: true }) &&
                    SqlExpressionEvaluator.MatchesQualifier(binding.Reference, column)) { return true; }
            }
            return false;
        }
        try { Local.ResolveLocalColumn(column); return true; }
        catch (SqlPlanningException error) when (error.UnresolvedColumn is not null) { return false; }
    }

    internal void Record(int ordinal, SqlColumnReferenceExpression column, SqlBoundExpression value)
    {
        CheckAccess(ordinal, column);
        // An unqualified USING output can be a widening cast or a FULL coalesce
        // of two physical columns. Both inputs must precede its evaluation.
        Collect(value);
    }

    internal void CheckGroupAmbiguity(SqlQualifiedStarExpression star)
    {
        for (var prefix = _groupPrefix; prefix is not null; prefix = prefix._groupPrefix)
        {
            if (prefix.Local.QualifiedStarOrdinals(star, allowMissing: true).Count == 0) { continue; }
            throw new SqlPlanningException("CS01015", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.ResolveLocalColumnSqlPlanning, star.TableName + ".*"), star.Location);
        }
    }

    internal void RecordStar(int ordinal, SqlQualifiedStarExpression star)
    {
        CheckAccess(ordinal, star);
        _columns.Add(ordinal);
    }

    internal void CheckAccess(int ordinal, SqlExpression expression)
    {
        int input = SourceOf(ordinal);
        if (_inaccessible?.Contains(input) == true)
        {
            var binding = Bindings![input];
            string name = binding.Reference.Alias ?? binding.Source.Name;
            throw new SqlPlanningException("CS01072", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.LateralJoinType, name), expression.Location);
        }
    }

    private void Collect(SqlBoundExpression value)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (value)
        {
            case SqlBoundVirtualColumn generated: _columns.Add(generated.Ordinal); break;
            case SqlBoundColumn column: _columns.Add(column.Ordinal); break;
            case SqlBoundCast cast: Collect(cast.Operand); break;
            case SqlBoundCoalesce coalesce:
                foreach (var operand in coalesce.Arguments) { Collect(operand); }
                break;
            default: throw new System.Diagnostics.UnreachableException();
        }
    }

    internal (string Name, bool CanSeeWithLateral)? FindSibling(SqlColumnReferenceExpression? column, SqlQualifiedStarExpression? star)
    {
        try
        {
            int ordinal;
            if (column is not null) { ordinal = Local.ResolveLocalColumn(column); }
            else
            {
                var columns = Local.QualifiedStarOrdinals(star!, allowMissing: true);
                if (columns.Count == 0) { return _groupPrefix?.FindSibling(column, star); }
                ordinal = columns[0];
            }
            int input = SourceOf(ordinal);
            var binding = Bindings![input];
            return (binding.Reference.Alias ?? binding.Source.Name, _inaccessible?.Contains(input) != true);
        }
        catch (SqlPlanningException error) when (error.UnresolvedColumn is not null)
        { return _groupPrefix?.FindSibling(column, star); }
    }

    internal SqlLateralRelation Bind(SqlDerivedRelation derived)
    {
        var bindings = Bindings!;
        var names = new List<string>(_columns.Count);
        foreach (int column in _columns)
        {
            int input = SourceOf(column);
            var binding = bindings[input];
            names.Add((binding.Reference.Alias ?? binding.Source.Name) + "." + binding.Source.Columns[column - binding.Offset].Name);
        }
        var columns = new int[_columns.Count];
        _columns.CopyTo(columns);
        return new SqlLateralRelation(derived, Id, names, columns);
    }

    private int SourceOf(int ordinal) => SourceOf(Bindings!, ordinal);

    internal static int SourceOf(IReadOnlyList<SqlRelationBinding> bindings, int ordinal)
    {
        int first = 0, last = bindings.Count - 1;
        while (first < last)
        {
            int middle = first + (last - first + 1) / 2;
            if (bindings[middle].Offset <= ordinal) { first = middle; }
            else { last = middle - 1; }
        }
        return first;
    }
}
