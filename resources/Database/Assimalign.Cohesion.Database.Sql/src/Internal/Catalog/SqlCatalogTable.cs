using System;
using System.Collections.Generic;
using System.Linq;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The catalog's description of one table: identity, columns, constraints, and the
/// physical layout its stored rows use.
/// </summary>
/// <remarks>
/// <para>
/// Collection inputs are copied into read-only collections so published descriptions remain stable.
/// </para>
/// <para>
/// <see cref="Columns"/> are the table's live columns, in order: what <c>SELECT *</c>
/// returns, what INSERT without a column list fills and what every name resolves
/// against. A row version stores one component per <i>physical ordinal</i>, and a
/// column keeps its physical ordinal for the life of its physical owner. Dropping a column
/// removes it from <see cref="Columns"/> and records its physical ordinal in
/// <see cref="DroppedColumnOrdinals"/>; adding one appends a new physical ordinal
/// after every existing one. A physical ordinal is never reused, so a component
/// always belongs to the same column, whichever definition wrote or reads the
/// version. This is PostgreSQL's dropped-attribute design: a dropped column keeps its
/// <c>attnum</c> with <c>attisdropped</c> set (<c>src/include/catalog/pg_attribute.h:139-140</c>),
/// and a new column takes <c>relnatts + 1</c> (<c>src/backend/commands/tablecmds.c:7445-7446</c>).
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("SqlCatalogTable {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlCatalogTable.DebugView))]
internal sealed class SqlCatalogTable
{
    private readonly int[] _physicalOrdinals;

    // Dropped ordinals may arrive in any order. Live columns take the remaining
    // positions in order. Unique constraints are represented by indexes.
    public SqlCatalogTable(
        ulong objectId,
        string schema,
        string name,
        IReadOnlyList<SqlCatalogColumn> columns,
        IReadOnlyList<string>? primaryKeyColumns = null,
        DatabaseObjectOwner owner = DatabaseObjectOwner.Adhoc,
        string? owningSchema = null,
        IReadOnlyList<SqlCatalogConstraint>? constraints = null,
        IReadOnlyList<int>? droppedColumnOrdinals = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(columns);
        SqlCatalogOwnership.Validate(owner, owningSchema);

        if (columns.Count == 0)
        {
            throw new SqlCatalogException("CS03053", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlCatalogTableSqlCatalog, schema, name));
        }

        ObjectId = objectId;
        Schema = schema;
        Name = name;
        var liveColumns = columns.ToArray();
        Columns = Array.AsReadOnly(liveColumns);
        PrimaryKeyColumns = Array.AsReadOnly(primaryKeyColumns?.ToArray() ?? []);
        Owner = owner;
        OwningSchema = owningSchema;
        var constraintCopy = new SqlCatalogConstraint[constraints?.Count ?? 0];
        for (int index = 0; index < constraintCopy.Length; index++)
        {
            constraintCopy[index] = constraints![index] ?? throw new ArgumentException(ErrorMessages.SqlCatalogTableArgument, nameof(constraints));
            HasDeferrableForeignKeys |= constraintCopy[index].IsDeferrable;
        }
        Constraints = Array.AsReadOnly(constraintCopy);

        int[] dropped = droppedColumnOrdinals?.ToArray() ?? [];
        Array.Sort(dropped);
        PhysicalColumnCount = columns.Count + dropped.Length;
        for (int index = 0; index < dropped.Length; index++)
        {
            if (dropped[index] < 0 || dropped[index] >= PhysicalColumnCount)
            {
                throw new ArgumentException(
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlCatalogTableArgument2, dropped[index], schema, name, PhysicalColumnCount),
                    nameof(droppedColumnOrdinals));
            }

            if (index > 0 && dropped[index] == dropped[index - 1])
            {
                throw new ArgumentException(
                    string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SqlCatalogTableArgument3, dropped[index], schema, name), nameof(droppedColumnOrdinals));
            }
        }

        DroppedColumnOrdinals = Array.AsReadOnly(dropped);
        _physicalOrdinals = new int[columns.Count];
        for (int physical = 0, live = 0, next = 0; physical < PhysicalColumnCount; physical++)
        {
            if (next < dropped.Length && dropped[next] == physical)
            {
                next++;
                continue;
            }

            HasGeneratedColumns |= columns[live].Generation is not null;
            if (columns[live].Generation is { IsVirtual: true } generation)
            {
                HasVirtualColumns = true;
                liveColumns[live] = columns[live].WithGeneration(generation with { Source = this, Ordinal = live });
            }
            _physicalOrdinals[live++] = physical;
        }
    }

    // The table's stable object identity — the value data rows, index
    // registrations, and lock resources are keyed by.
    // TRUNCATE and table rewrite replace this owner identity atomically. Older snapshots keep reading
    // this owner, shown under the names a statement binds (SqlCatalog.ShowRetiredOwners).
    public ulong ObjectId { get; }

    // Bound once, before publication. The same name can have a different storage owner
    // in a reader's retained catalog. Each description carries that owner's key layout.
    internal SqlCatalogIndex? ClusteredIndex { get; set; }

    internal SqlCatalogIndex? RowNumberIndex { get; set; }

    internal SqlCatalogTable WithRowNumberIndex(SqlCatalogIndex? numbers)
        => new(ObjectId, Schema, Name, Columns, PrimaryKeyColumns, Owner, OwningSchema,
            Constraints, DroppedColumnOrdinals) { ClusteredIndex = ClusteredIndex, RowNumberIndex = numbers };

    // Logical callers use the visible list. Physical writers and retirement
    // also need the single shared lookup tree when the table has one.
    internal IReadOnlyList<SqlCatalogIndex> AllIndexes(IReadOnlyList<SqlCatalogIndex> visible)
        => RowNumberIndex is { } numbers ? [.. visible, numbers] : visible;

    // A retired owner can have a key column that the present definition hides.
    internal int[]? ShownClusteringOrdinals { get; set; }

    internal bool HasGeneratedColumns { get; }
    internal bool HasVirtualColumns { get; }

    public string Schema { get; }

    public string Name { get; }

    // What created this table. Script-owned tables can only be changed by
    // declared scripts. Ad-hoc tables remain mutable through sessions.
    public DatabaseObjectOwner Owner { get; }

    /// <summary>
    /// The database whose scripts provisioned this table, or null for an ad-hoc table.
    /// This is distinct from <see cref="Schema"/>, which is the table's SQL namespace.
    /// </summary>
    public string? OwningSchema { get; }

    public IReadOnlyList<SqlCatalogColumn> Columns { get; }

    // The number of physical columns: one per live column and one per dropped column.
    // A row version written under this definition stores a component for each of them up to
    // the last live column; dropped ordinals behind it store nothing. A version written under
    // an earlier definition can store fewer (the columns added since are its missing tail)
    // and one written under a later definition can store more.
    public int PhysicalColumnCount { get; }

    // The physical ordinals of the dropped columns, ascending. A version stores a
    // component at each of them that comes before one of its live columns (the dropped
    // value, or NULL when written after the drop), which every read skips; the ordinals
    // are never reused within this owner. A table rewrite publishes a fresh compact owner.
    public IReadOnlyList<int> DroppedColumnOrdinals { get; }

    public IReadOnlyList<string> PrimaryKeyColumns { get; }

    public IReadOnlyList<SqlCatalogConstraint> Constraints { get; }

    internal bool HasDeferrableForeignKeys { get; }

    // The physical ordinal of a live column: the position of its component in every
    // row version stored for the table.
    public int GetPhysicalOrdinal(int ordinal)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(ordinal, _physicalOrdinals.Length);
        return _physicalOrdinals[ordinal];
    }

    // Finds a column by name (ordinal, case-insensitive per SQL identifier rules).
    public SqlCatalogColumn? FindColumn(string name)
    {
        for (int i = 0; i < Columns.Count; i++)
        {
            var column = Columns[i];
            if (string.Equals(column.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return column;
            }
        }

        return null;
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Internal.SqlCatalogTable _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlCatalogTable value)
        {
            _target = value;
        }

        public ulong ObjectId => _target.ObjectId;
        public string Schema => _target.Schema;
        public string Name => _target.Name;
        public global::Assimalign.Cohesion.Database.DatabaseObjectOwner Owner => _target.Owner;
        public string? OwningSchema => _target.OwningSchema;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Sql.Internal.SqlCatalogColumn> Columns => _target.Columns;
        public int PhysicalColumnCount => _target.PhysicalColumnCount;
        public global::System.Collections.Generic.IReadOnlyList<int> DroppedColumnOrdinals => _target.DroppedColumnOrdinals;
        public global::System.Collections.Generic.IReadOnlyList<string> PrimaryKeyColumns => _target.PrimaryKeyColumns;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Sql.Internal.SqlCatalogConstraint> Constraints => _target.Constraints;
    }
}
