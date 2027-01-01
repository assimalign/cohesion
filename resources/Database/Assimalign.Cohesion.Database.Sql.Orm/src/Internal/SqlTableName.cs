using System;

using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Names a table together with its schema, and compares both as the database does.
/// </summary>
internal readonly struct SqlTableName : IEquatable<SqlTableName>
{
    // The database looks here for a table without a schema, so both spellings are the same table.
    private const string defaultSchema = "dbo";

    public SqlTableName(string? schema, string name)
    {
        Schema = schema;
        Name = name;
    }

    /// <summary>
    /// Gets the schema, or <see langword="null"/> when the statements leave it to the database.
    /// </summary>
    public string? Schema { get; }

    public string Name { get; }

    /// <summary>
    /// Writes the name for a statement.
    /// </summary>
    /// <returns>The quoted name.</returns>
    public string ToSql() => Schema is null ? QueryStatement.Quote(Name) : $"{QueryStatement.Quote(Schema)}.{QueryStatement.Quote(Name)}";

    public bool Equals(SqlTableName other)
        => Name.Equals(other.Name, StringComparison.OrdinalIgnoreCase)
            && (Schema ?? defaultSchema).Equals(other.Schema ?? defaultSchema, StringComparison.OrdinalIgnoreCase);

    public override bool Equals(object? obj) => obj is SqlTableName other && Equals(other);

    public override int GetHashCode()
        => HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(Schema ?? defaultSchema), StringComparer.OrdinalIgnoreCase.GetHashCode(Name));

    /// <inheritdoc />
    public override string ToString() => Schema is null ? Name : $"{Schema}.{Name}";
}
