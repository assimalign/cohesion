namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// An execution or rollback in position order. Previous links only executions still in effect at that point.
/// </summary>
internal sealed record SqlChangeRecord(long Position, long Run, string Id, string Checksum, SqlChangeOutcome Outcome,
    string Body, string? RollbackSql = null, string? Author = null, string? Comment = null, SqlChangeRecord? Previous = null)
{
    internal long FirstPosition { get; } = Previous?.FirstPosition ?? Position;

    // A rerun may omit rollback SQL. Carry the last source forward so removing
    // many separated reruns does not repeatedly scan the whole chain.
    private readonly SqlChangeRecord? _inherited = Previous?.RollbackSource;
    internal SqlChangeRecord? RollbackSource => RollbackSql is null ? _inherited : this;

    internal SqlChangeRecord At(long position)
    {
        var first = this;
        while (first.Position > position && first.Previous is { } prior) { first = prior; }
        if (first.Position != position) { throw SqlChangeLogHistory.Invalid(Id); }
        return first;
    }

    internal SqlChangeStep Original() => new(Run, Outcome,
        new SqlChangeSet(Id, Author, Comment, Body, RollbackSql, false) { Checksum = Checksum });
}
