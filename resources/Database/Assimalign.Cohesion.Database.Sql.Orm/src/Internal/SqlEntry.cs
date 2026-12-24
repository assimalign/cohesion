using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Remembers an entity and what the database has for it.
/// </summary>
internal sealed class SqlEntry
{
    public SqlEntry(SqlEntityMap map, object entity, object?[]? row)
    {
        Map = map;
        Entity = entity;
        Row = row;
    }

    public SqlEntityMap Map { get; }

    public object Entity { get; }

    /// <summary>
    /// Gets the stored values, or <see langword="null"/> when the entity was not loaded.
    /// </summary>
    public object?[]? Row { get; set; }

    /// <summary>
    /// Gets the relationships as they are stored: the related entity or a list of the related entities. One that was not
    /// loaded is missing here.
    /// </summary>
    public Dictionary<SqlLink, IReadOnlyList<object>> Related { get; } = [];
}
