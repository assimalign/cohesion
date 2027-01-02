namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// One script the build still has to run: the statements of a change set, followed by the INSERT
/// that records it.
/// </summary>
/// <param name="Run">
/// The run that first started the step. A step that resumes keeps it, because it is part of the script name.
/// </param>
/// <param name="Outcome">What the final INSERT records.</param>
/// <param name="ChangeSet">The declaration with the original ID spelling on resume.</param>
internal sealed record SqlChangeStep(long Run, SqlChangeOutcome Outcome, SqlChangeSet ChangeSet)
{
    internal SqlChangeRollback? Rollback { get; init; }
    internal bool Revert { get; init; }

    internal string Name => Rollback is { } undo
        ? SqlChangeScriptName.Rollback(Run, undo.Position, ChangeSet.Id, Revert)
        : SqlChangeScriptName.Apply(Run, ChangeSet.Id);
}
