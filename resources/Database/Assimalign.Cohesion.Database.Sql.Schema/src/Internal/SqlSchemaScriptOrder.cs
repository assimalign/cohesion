using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Types;

using Kind = Assimalign.Cohesion.Database.Sql.Schema.SqlSchemaMigrationOperationKind;
using Operation = Assimalign.Cohesion.Database.Sql.Schema.SqlSchemaMigrationOperation;

namespace Assimalign.Cohesion.Database.Sql.Schema.Internal;

/// <summary>Orders independently committed statements. A dependency always wins over the preferred phase.</summary>
internal static class SqlSchemaScriptOrder
{
    private static readonly StringComparer _names = StringComparer.OrdinalIgnoreCase;

    internal static IReadOnlyList<Operation> Schedule(SqlCompiledSchema? current, SqlCompiledSchema desired, List<Operation> changes)
    {
        var oldTables = (current?.Tables ?? []).ToDictionary(table => table.Id);
        var newTables = desired.Tables.ToDictionary(table => table.Id);
        var original = changes.ToLookup(Table);
        // A foreign key can compare equal in the two documents yet be invalid between the
        // two ALTERs. The same applies when its parent unique index is rebuilt.
        foreach (var table in current?.Tables ?? [])
        {
            if (!newTables.TryGetValue(table.Id, out var target)) { continue; }
            foreach (var key in table.Constraints)
            {
                if (key.Kind != CompiledSchemaConstraintKind.Reference ||
                    original[table.Id].Any(op => op.Kind == Kind.DropConstraint && _names.Equals(op.ObjectName, key.Name)))
                { continue; }
                var parent = key.Target;
                if (!original[table.Id].Any(op => Retypes(op, key.Columns)) &&
                    !original[parent].Any(op => Retypes(op, key.ReferencedColumns) || DropsParentKey(op, key)))
                { continue; }
                var replacement = target.Constraints.Single(value => _names.Equals(value.Name, key.Name));
                changes.Add(new Operation(Kind.DropConstraint, SqlSchemaMigrationSafety.Safe, key.Name, table.Name, constraint: key, schemaName: table.Schema));
                changes.Add(new Operation(Kind.AddConstraint, SqlSchemaMigrationSafety.Safe, replacement.Name, target.Name, constraint: replacement, schemaName: target.Schema));
            }
        }

        var byTable = changes.ToLookup(Table);
        var dependents = new Dictionary<Operation, List<Operation>>();
        var incoming = changes.ToDictionary(op => op, _ => 0);
        var phases = new Dictionary<Operation, int>();
        var lastAddition = new Dictionary<SqlTableId, Operation>();
        void Before(Operation first, Operation second)
        {
            if (!dependents.TryGetValue(first, out var list)) { dependents.Add(first, list = []); }
            list.Add(second);
            incoming[second]++;
        }

        foreach (var op in changes)
        {
            var local = byTable[Table(op)];
            int phase = op.Kind switch
            {
                Kind.AddSchema => -1,
                Kind.DropSchema => 15,
                Kind.AddDomain => 0,
                Kind.AddTable => 1,
                Kind.AddColumn when op.Column!.IsNullable => 2,
                Kind.AlterColumn when IsSafeMetadataChange(op) => 2,
                Kind.AddIndex => 3,
                Kind.AddConstraint => 4,
                Kind.AddColumn or Kind.AlterColumn => 6,
                Kind.AlterTable => 7,
                Kind.DropConstraint => 10,
                Kind.DropIndex => 11,
                Kind.DropColumn => 12,
                Kind.DropTable => 13,
                _ => 14,
            };
            if (op.Kind == Kind.AddColumn)
            {
                // A required addition can delay a later nullable one, never reverse their order.
                if (lastAddition.TryGetValue(Table(op), out var previous)) { Before(previous, op); }
                lastAddition[Table(op)] = op;
            }
            if (op.Kind is Kind.AddConstraint or Kind.AddIndex or Kind.AlterTable)
            {
                foreach (var prior in local)
                {
                    // A table has one primary key, so the old key goes before any new one.
                    if (prior.Kind is Kind.DropIndex or Kind.DropConstraint &&
                        (_names.Equals(prior.ObjectName, op.Kind == Kind.AlterTable ? op.Table!.PrimaryKey!.Name : op.ObjectName) ||
                            op.Kind == Kind.AlterTable && DropsPrimaryKey(current, prior)))
                    {
                        Before(prior, op);
                        phases[prior] = 5;
                        phase = op.Kind == Kind.AddConstraint ? 9 : 8;
                    }
                    if (prior.Kind is Kind.AlterColumn or Kind.AddColumn && UsesColumn(op, prior.ObjectName))
                    {
                        Before(prior, op);
                        if (prior.Kind == Kind.AlterColumn || !prior.Column!.IsNullable)
                        { phase = op.Kind == Kind.AddConstraint ? 9 : 8; }
                    }
                }
                if (op.Constraint is { Kind: CompiledSchemaConstraintKind.Reference } key)
                {
                    foreach (var parent in byTable[key.Target])
                    {
                        if (parent.Kind == Kind.AlterTable ||
                            parent.Kind == Kind.AddIndex && parent.Index!.IsUnique && Matches(parent.Index.Columns, key.ReferencedColumns) ||
                            parent.Kind is Kind.AddColumn or Kind.AlterColumn && key.ReferencedColumns.Contains(parent.ObjectName, _names))
                        { Before(parent, op); }
                    }
                }
            }
            if (op.Kind == Kind.DropConstraint)
            {
                var key = op.Constraint!;
                foreach (var child in local)
                {
                    if (child.Kind == Kind.AlterColumn && (key.Kind == CompiledSchemaConstraintKind.Check || key.Columns.Contains(child.ObjectName, _names)))
                    { Before(op, child); phase = 5; }
                }
                if (key.Kind == CompiledSchemaConstraintKind.Reference)
                {
                    foreach (var parent in byTable[key.Target])
                    {
                        if (DropsParentKey(parent, key) || Retypes(parent, key.ReferencedColumns))
                        { Before(op, parent); phase = 5; }
                    }
                }
            }
            if (op.Kind == Kind.DropIndex)
            {
                // A dropped primary key is not among the indexes. Its columns change after it is gone.
                var index = oldTables[Table(op)].Indexes.SingleOrDefault(value => _names.Equals(value.Name, op.ObjectName));
                foreach (var column in local)
                {
                    if (column.Kind == Kind.AlterColumn && (index is null
                        ? oldTables[Table(op)].PrimaryKey!.Columns.Contains(column.ObjectName, _names)
                        : UsesColumn(index, column.ObjectName)))
                    { Before(op, column); phase = 5; }
                }
            }
            phases.TryAdd(op, phase);
        }

        // Initial operations are already ordinal by table and index. The original position
        // breaks ties within a table, in particular for the append order of new columns.
        var ordinal = new Dictionary<Operation, int>();
        var ready = new PriorityQueue<Operation, (int Phase, int Ordinal)>();
        int sequence = 0;
        foreach (var op in changes.OrderBy(op => op.SchemaName, StringComparer.Ordinal).ThenBy(op => Table(op).Name, StringComparer.Ordinal))
        {
            ordinal[op] = sequence++;
            if (incoming[op] == 0) { ready.Enqueue(op, (phases[op], ordinal[op])); }
        }
        var result = new List<Operation>(changes.Count);
        while (ready.TryDequeue(out var op, out _))
        {
            result.Add(op);
            if (!dependents.TryGetValue(op, out var list)) { continue; }
            foreach (var next in list)
            {
                if (--incoming[next] == 0) { ready.Enqueue(next, (phases[next], ordinal[next])); }
            }
        }
        if (result.Count != changes.Count)
        {
            string message = string.Format(CultureInfo.CurrentCulture, ErrorMessages.ScriptDependencyCycle,
                changes.First(op => incoming[op] != 0).ObjectName);
            throw new SqlSchemaMigrationException(message, [new Diagnostic { Code = "CS03105", Message = message, Severity = DiagnosticSeverity.Error }]);
        }
        return result;

        static bool Matches(IReadOnlyList<string> columns, IReadOnlyList<string> target)
            => columns.Count == target.Count && columns.All(column => target.Contains(column, _names));

        // The engine refuses to drop a primary key that a foreign key references by the same set of columns.
        bool DropsParentKey(Operation op, CompiledSchemaConstraint key)
            => op.Kind == Kind.DropIndex && (oldTables[Table(op)].Indexes.Any(index =>
                index.IsUnique && _names.Equals(index.Name, op.ObjectName) && Matches(index.Columns, key.ReferencedColumns)) ||
                DropsPrimaryKey(current, op) && oldTables[Table(op)].PrimaryKey!.Columns is var columns &&
                columns.Count == key.ReferencedColumns.Count && columns.All(column => key.ReferencedColumns.Contains(column, _names)));
    }

    /// <summary>
    /// Returns whether <paramref name="op"/> drops the current primary key of its table. A script drops
    /// a changed key as its index, named for the key.
    /// </summary>
    internal static bool DropsPrimaryKey(SqlCompiledSchema? current, Operation op)
        => op.Kind == Kind.DropIndex && current?.Tables.FirstOrDefault(table => table.Id == Table(op)) is
            { PrimaryKey: { } key } && _names.Equals(key.Name, op.ObjectName);

    private static SqlTableId Table(Operation op) => new(op.SchemaName, op.ParentName ?? op.ObjectName);

    private static bool UsesColumn(Operation op, string column) => op.Kind switch
    {
        Kind.AlterTable => op.Table!.PrimaryKey!.Columns.Contains(column, _names),
        Kind.AddConstraint => op.Constraint!.Kind == CompiledSchemaConstraintKind.Check || op.Constraint.Columns.Contains(column, _names),
        _ => UsesColumn(op.Index!, column),
    };

    private static bool UsesColumn(CompiledSchemaIndex index, string column)
        => index.Predicate is not null || index.Columns.Contains(column, _names) || index.IncludedColumns.Contains(column, _names);

    private static bool IsSafeMetadataChange(Operation op)
    {
        var old = op.PreviousColumn!;
        var column = op.Column!;
        return op.Safety == SqlSchemaMigrationSafety.Safe && old.Type == column.Type && old.Scale == column.Scale &&
            _names.Equals(old.CustomType, column.CustomType) &&
            (old.Type != DatabaseType.Character || old.MaxLength == column.MaxLength);
    }

    private static bool Retypes(Operation op, IReadOnlyList<string> columns)
        => op.Kind == Kind.AlterColumn && columns.Contains(op.ObjectName, _names) &&
            op.PreviousColumn! with { IsNullable = op.Column!.IsNullable, DefaultLiteral = op.Column.DefaultLiteral } != op.Column;
}
