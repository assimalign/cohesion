using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Sql.Orm;

/// <summary>
/// Describes a column of a table.
/// </summary>
public sealed class SqlOrmColumn : IOrmStoreMember
{
    internal SqlOrmColumn(SqlOrmTable table, string name, string? type, IOrmEntityMember? member)
    {
        Table = table;
        Name = name;
        Type = type;
        Member = member;
    }

    /// <summary>
    /// Gets the table of the column.
    /// </summary>
    public SqlOrmTable Table { get; }

    /// <summary>
    /// Gets the name of the column in the database, such as <c>InfoSurname</c>.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the SQL type that the model declares, or <see langword="null"/> when the runtime type of the value decides it.
    /// </summary>
    public string? Type { get; }

    /// <summary>
    /// Gets the member of the entity that the column stores, such as <c>Info.Surname</c>. It is the navigation for a foreign
    /// key without a property, and <see langword="null"/> in a join table. The key of a row that several entities share has
    /// the member of the first one.
    /// </summary>
    public IOrmEntityMember? Member { get; }

    /// <inheritdoc />
    public override string ToString() => Type is null ? Name : $"{Name} {Type}";
}
