namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// One declared change set.
/// </summary>
/// <param name="Id">The permanent name, unique in the database ignoring case.</param>
/// <param name="Author">Who wrote the change, when the log says so.</param>
/// <param name="Comment">Why the change was made, when the log says so.</param>
/// <param name="Sql">The statements to run once.</param>
/// <param name="RollbackSql">The statements that undo the change, when the log has them.</param>
/// <param name="RunsOnChange">Whether changed SQL runs again instead of being refused.</param>
internal sealed record SqlChangeSet(string Id, string? Author, string? Comment, string Sql, string? RollbackSql,
    bool RunsOnChange)
{
    internal string Checksum { get; init; } = SqlChangeChecksum.Compute(Sql);
}
