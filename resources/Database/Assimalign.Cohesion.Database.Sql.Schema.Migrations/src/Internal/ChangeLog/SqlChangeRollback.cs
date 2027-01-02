namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// The first position to remove and the two possible sources of SQL for that step.
/// Keep the source rows so the engine can authenticate their original scripts.
/// </summary>
internal sealed record SqlChangeRollback(long Position, SqlChangeRecord? Previous, SqlChangeRecord? Source)
{
    internal static SqlChangeRollback From(SqlChangeRecord latest, long position)
    {
        return new(position, latest.At(position).Previous, latest.RollbackSource);
    }

    // Keep the exact LF and separator across versions, including when the
    // stored rollback ends in a line comment. A receipt pins the entire body.
    internal SqlChangeStep Step(long run, string id, bool revert)
    {
        string? body = Previous?.Body;
        if (!revert)
        {
            if (Source?.RollbackSql is not { } rollback) { throw SqlChangeLogHistory.Invalid(id); }
            body = body is null ? rollback : rollback + "\n;\n" + body;
        }
        if (body is null) { throw SqlChangeLogHistory.Invalid(id); }
        return new(run, SqlChangeOutcome.RolledBack, new(id, null, null, body, null, false))
        {
            Rollback = this,
            Revert = revert
        };
    }
}
