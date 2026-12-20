using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Language.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// Represents a column definition in a CREATE TABLE statement.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlColumnDefinition")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Sql.Language.SqlColumnDefinition.DebugView))]
public sealed class SqlColumnDefinition
{
    private readonly SqlSyntaxList<SqlConstraintDefinition> _constraints;

    /// <summary>
    /// Initializes a new <see cref="SqlColumnDefinition"/>.
    /// </summary>
    /// <param name="columnName">The column name.</param>
    /// <param name="dataType">The data type name.</param>
    /// <param name="isNullable">Whether the column allows NULL values.</param>
    /// <param name="isPrimaryKey">Whether the column is a primary key.</param>
    /// <param name="defaultValue">The default value expression, if any.</param>
    /// <param name="constraints">The normalized column constraints.</param>
    /// <param name="collationName">The declared collation name, or null to inherit the database default.</param>
    /// <param name="identity">The identity generation facet, when declared.</param>
    /// <param name="resolvedType">The resolved built-in type, or null for an engine-resolved domain.</param>
    /// <param name="isExplicitlyNullable">Whether a NULL declaration was written, for table-constraint conflict checking.</param>
    /// <param name="typeName">The decoded type name retained by the parser.</param>
    /// <param name="generationExpression">The generation expression, when present.</param>
    /// <param name="isVirtual">Whether the expression is evaluated on read.</param>
    internal SqlColumnDefinition(string columnName, string dataType, bool isNullable, bool isPrimaryKey, SqlExpression? defaultValue,
        SqlSyntaxList<SqlConstraintDefinition>? constraints = null, string? collationName = null, DatabaseTypeInfo? resolvedType = null, SqlIdentityDefinition? identity = null,
        bool isExplicitlyNullable = false, string? typeName = null, SqlExpression? generationExpression = null, bool isVirtual = false)
    {
        GenerationExpression = generationExpression;
        IsVirtual = isVirtual;
        Identity = identity;
        ColumnName = columnName;
        DataType = dataType;
        TypeName = typeName ?? dataType;
        ResolvedType = resolvedType;
        IsNullable = isNullable;
        IsExplicitlyNullable = isExplicitlyNullable;
        IsPrimaryKey = isPrimaryKey;
        DefaultValue = defaultValue;
        _constraints = constraints ?? [];
        CollationName = collationName;
    }

    /// <summary>
    /// Gets the column name.
    /// </summary>
    public string ColumnName { get; }

    /// <summary>
    /// Gets the data type name (e.g., <c>INT</c>, <c>TEXT</c>, <c>VARCHAR(100)</c>).
    /// </summary>
    public string DataType { get; }

    internal string TypeName { get; }

    /// <summary>
    /// Gets the built-in type resolved during parsing, or null when the name requires
    /// the engine's domain catalog or the type is invalid.
    /// </summary>
    public DatabaseTypeInfo? ResolvedType { get; }

    /// <summary>
    /// Gets whether the column allows NULL values.
    /// </summary>
    public bool IsNullable { get; }

    internal bool IsExplicitlyNullable { get; }

    /// <summary>
    /// Gets whether the column is marked as a primary key.
    /// </summary>
    public bool IsPrimaryKey { get; }

    /// <summary>
    /// Gets the default value expression, if present.
    /// </summary>
    public SqlExpression? DefaultValue { get; }

    /// <summary>
    /// Gets whether this is a virtual generated column, including an omitted generation kind.
    /// </summary>
    public bool IsVirtual { get; }

    /// <summary>
    /// Gets the expression in GENERATED ALWAYS AS (...), or null for other columns.
    /// </summary>
    public SqlExpression? GenerationExpression { get; }

    /// <summary>Gets the identity facet, or null for an ordinary column.</summary>
    public SqlIdentityDefinition? Identity { get; }

    /// <summary>Gets normalized constraints declared on this column.</summary>
    public IReadOnlyList<SqlConstraintDefinition> Constraints => _constraints;

    /// <summary>Gets the declared collation name, or null to inherit the database default.</summary>
    public string? CollationName { get; }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Sql.Language.SqlColumnDefinition _target;

        public DebugView(global::Assimalign.Cohesion.Database.Sql.Language.SqlColumnDefinition value)
        {
            _target = value;
        }

        public bool IsVirtual => _target.IsVirtual;
        public SqlExpression? GenerationExpression => _target.GenerationExpression;
        public string ColumnName => _target.ColumnName;
        public string DataType => _target.DataType;
        public global::Assimalign.Cohesion.Database.Types.DatabaseTypeInfo? ResolvedType => _target.ResolvedType;
        public bool IsNullable => _target.IsNullable;
        public bool IsPrimaryKey => _target.IsPrimaryKey;
        public global::Assimalign.Cohesion.Database.Sql.Language.SqlExpression? DefaultValue => _target.DefaultValue;
        public global::Assimalign.Cohesion.Database.Sql.Language.SqlIdentityDefinition? Identity => _target.Identity;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Sql.Language.SqlConstraintDefinition> Constraints => _target.Constraints;
        public string? CollationName => _target.CollationName;
    }
}
