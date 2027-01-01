namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// The newest row that <c>dbo.__cohesion_changes</c> holds for one change set.
/// </summary>
/// <param name="Position">The order of execution across all runs.</param>
/// <param name="Run">The engine build that wrote the row.</param>
/// <param name="Id">The change set.</param>
/// <param name="Checksum">The checksum of the SQL that ran, led by the version of the algorithm.</param>
/// <param name="Outcome">What happened.</param>
/// <param name="RollbackSql">The recorded SQL that undoes the change, when there is any.</param>
internal sealed record SqlChangeRecord(long Position, long Run, string Id, string Checksum, SqlChangeOutcome Outcome,
    string? RollbackSql);
