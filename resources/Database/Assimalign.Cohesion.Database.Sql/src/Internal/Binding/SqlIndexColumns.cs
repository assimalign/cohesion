using System;
using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The leaf layout for one pairing of a table version and an index definition.
/// </summary>
[DebuggerDisplay("{Index.Name,nq} ({EntryBytes} estimated bytes)")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlIndexColumns
{
    private SqlColumnMask _available;
    private readonly bool _missing;

    internal bool FromKey(int ordinal) => _available.Contains(ordinal, exact: true);

    internal SqlIndexColumns(SqlBoundTable definition, SqlCatalogIndex index, Collation defaultCollation)
    {
        var table = definition.Table;
        Index = index;
        Keys = index.IsClustered && table.ShownClusteringOrdinals is { } shown ? shown
            : definition.GetKey(index.ColumnNames).Ordinals;
        Included = index.IncludedColumns.Count == 0 ? [] : definition.GetKey(index.IncludedColumns).Ordinals;
        List<int>? originals = null;
        // A leaf has a two-byte slot and key length, three eight-byte fields and,
        // when present, a two-byte payload length. This estimates step-zero entries.
        EntryBytes = 28 + (Included.Length == 0 ? 0 : 2);
        foreach (int ordinal in Keys)
        {
            if (ordinal < 0) { continue; }
            var column = table.Columns[ordinal];
            _missing |= column.MissingValueLiteral is not null;
            EntryBytes += Width(column);
            bool exact = column.Enum is not null ||
                SqlIndexKeyEncoding.CanReconstruct(column.Type, column.Collation ?? defaultCollation);
            if (!exact && Included.Length != 0)
            {
                (originals ??= []).Add(ordinal);
                EntryBytes += Width(column);
                exact = true;
            }
            if (exact || SqlIndexKeyEncoding.CanCompare(column.Type.Type))
            { _available.Set(ordinal, exact, table.Columns.Count); }
        }
        Originals = originals?.ToArray() ?? [];
        foreach (int ordinal in Included)
        {
            var column = table.Columns[ordinal];
            _missing |= column.MissingValueLiteral is not null;
            EntryBytes += Width(column);
            _available.Set(ordinal, true, table.Columns.Count);
        }
        for (int i = 0; i < index.PredicateColumns.Count; i++)
        { _missing |= table.Columns[SqlPlanExecutor.FindColumnOrdinal(table, index.PredicateColumns[i])].MissingValueLiteral is not null; }
        if (!index.IsClustered && table.ClusteredIndex is { } main)
        {
            var clustering = definition.GetIndex(main);
            EntryBytes += 2 + (Included.Length == 0 ? 2 : 0);
            foreach (int ordinal in clustering.Keys)
            {
                if (ordinal < 0) { continue; }
                EntryBytes += Width(table.Columns[ordinal]);
                if (clustering.FromKey(ordinal)) { _available.Set(ordinal, true, table.Columns.Count); }
            }
        }
        RowBytes = SqlRowCodec.VersionPrefixSize + 4;
        for (int i = 0; i < table.Columns.Count; i++)
        {
            var column = table.Columns[i];
            // Virtual ordinals are presence cells. Binding also requires their inputs.
            if (column.IsVirtual) { _available.Set(i, true, table.Columns.Count); }
            RowBytes += column.IsVirtual ? 1 : Width(column);
            if (index.IsClustered)
            {
                EntryBytes += column.IsVirtual || FromKey(i) ? 1 : Width(column);
            }
        }
        if (index.IsClustered) { EntryBytes += 2; }
    }

    internal SqlCatalogIndex Index { get; }
    internal int[] Keys { get; }
    internal int[] Included { get; }
    internal int[] Originals { get; }
    internal int EntryBytes { get; }
    internal int RowBytes { get; }

    internal bool Supplies(SqlReadColumns reads) => Index.IsClustered || !_missing && reads.SuppliedBy(_available);

    private static int Width(SqlCatalogColumn column)
    {
        int width = SqlRowCodec.FixedColumnWidth(column.Type.Type);
        if (width != 0) { return width; }
        if (column.Type.Type == DatabaseType.Decimal) { return 15; }
        return 4 + Math.Min(column.Type.MaxLength ?? 32, 32);
    }

    private sealed class DebugView
    {
        public DebugView(SqlIndexColumns columns) { _ = columns; }
    }
}
