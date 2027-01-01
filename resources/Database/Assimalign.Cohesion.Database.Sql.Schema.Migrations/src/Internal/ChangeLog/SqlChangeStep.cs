namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// One script the build still has to run: the statements of a change set, followed by the INSERT
/// that records it.
/// </summary>
/// <param name="Run">
/// The run that first started the step. A step that resumes keeps it, because it is part of the script name.
/// </param>
/// <param name="Outcome">What the final INSERT records.</param>
/// <param name="ChangeSet">
/// The declared change set. For a rollback, one rebuilt from the recorded row, because the log does not declare it.
/// </param>
internal sealed record SqlChangeStep(long Run, SqlChangeOutcome Outcome, SqlChangeSet ChangeSet);
