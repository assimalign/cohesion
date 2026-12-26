using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>One projected output column of a SELECT.</summary>
/// <param name="Name">The output column name (alias, column name, or a synthesized name).</param>
/// <param name="ColumnOrdinal">The source column ordinal for pass-through projections; null for computed ones.</param>
/// <param name="Expression">The computed expression; null for pass-through projections. Planning reads it for types and collations.</param>
/// <param name="Type">The declared output type (<see cref="DatabaseType.Null"/> when not statically known).</param>
[global::System.Diagnostics.DebuggerDisplay("SqlProjection {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Internal.SqlProjection.DebugView))]
internal sealed record SqlProjection(string Name, int? ColumnOrdinal, SqlExpression? Expression, DatabaseType Type)
{
    /// <summary>Gets the bound computed expression the executor evaluates; null for pass-through projections.</summary>
    internal SqlBoundExpression? Value { get; init; }

    /// <summary>Distinguishes real output names from display-only synthesized names for CTAS.</summary>
    internal bool HasOutputName { get; init; } = true;

    /// <summary>Tracks a display-only name through pass-through projections without changing CTAS naming policy.</summary>
    internal bool HasSynthesizedName { get; init; }

    /// <summary>Gets the logical element type for an array projection.</summary>
    internal DatabaseType? ElementType { get; init; }

    internal DatabaseTypeInfo OutputStorage()
    {
        if (Type == DatabaseType.Array && ElementType is null) { throw SqlArray.Invalid(); }
        return new DatabaseTypeInfo(Type, MaxLength, elementType:
            ElementType is { } element ? new DatabaseTypeInfo(element, MaxLength) : null);
    }

    internal int? MaxLength { get; init; }

    /// <summary>Gets the collation <c>DISTINCT</c> compares and hashes the output's values under.</summary>
    internal SqlBoundCollation Collation { get; init; }

    /// <summary>Gets provenance needed only while binding a derived output; absent on ordinary stored queries.</summary>
    internal SqlProjectionMetadata? Metadata { get; init; }

    // Share a byte for these independent type facts. Projections are also
    // allocated for every pass-through column and copied when binding groups.
    [System.Flags]
    private enum TypeFlags : byte { None = 0, Nullable = 1, Unresolved = 2, KeepsLargeValue = 4 }
    private TypeFlags _typeFlags = TypeFlags.Nullable;

    /// <summary>Whether this output depends on an application call with no element type.</summary>
    internal bool HasUnresolvedResult
    {
        get => (_typeFlags & TypeFlags.Unresolved) != 0;
        init => _typeFlags = value ? _typeFlags | TypeFlags.Unresolved : _typeFlags & ~TypeFlags.Unresolved;
    }

    /// <summary>
    /// Gets whether a grouped output may be NULL: false only for a bare call of an aggregate that
    /// never returns NULL, such as <c>COUNT</c>, which counts 0 for an empty group.
    /// </summary>
    internal bool IsNullable
    {
        get => (_typeFlags & TypeFlags.Nullable) != 0;
        init => _typeFlags = value ? _typeFlags | TypeFlags.Nullable : _typeFlags & ~TypeFlags.Nullable;
    }

    /// <summary>
    /// Gets or sets whether a pass-through output hands on the row's marker for a value stored
    /// outside the row (<see cref="SqlLargeValue"/>) and not the value. Only the planner sets it, for
    /// rows that stay inside the statement: the input of a grouping or a window, a derived table, a
    /// view and a CTE. A row that leaves the statement always holds its values.
    /// </summary>
    internal bool KeepsLargeValue
    {
        get => (_typeFlags & TypeFlags.KeepsLargeValue) != 0;
        set => _typeFlags = value ? _typeFlags | TypeFlags.KeepsLargeValue : _typeFlags & ~TypeFlags.KeepsLargeValue;
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Internal.SqlProjection _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Internal.SqlProjection value)
        {
            _target = value;
        }

        public string Name => _target.Name;
        public int? ColumnOrdinal => _target.ColumnOrdinal;
        public global::Assimalign.Cohesion.Database.Sql.Language.SqlExpression? Expression => _target.Expression;
        public global::Assimalign.Cohesion.Database.Types.DatabaseType Type => _target.Type;
    }
}
