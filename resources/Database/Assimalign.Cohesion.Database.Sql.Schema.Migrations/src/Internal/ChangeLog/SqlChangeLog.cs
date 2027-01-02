using System.Collections.Generic;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// An immutable snapshot of a declared change log, taken when the engine builds.
/// </summary>
/// <param name="ChangeSets">The change sets in execution order.</param>
/// <param name="AllowsRollback">Whether the caller requested rollback of newer changes.</param>
internal sealed record SqlChangeLog(IReadOnlyList<SqlChangeSet> ChangeSets, bool AllowsRollback);
