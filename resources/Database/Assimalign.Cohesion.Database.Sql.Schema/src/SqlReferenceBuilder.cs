namespace Assimalign.Cohesion.Database.Sql.Schema;

/// <summary>
/// Configures referential actions on a foreign key.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("SqlReferenceBuilder")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class SqlReferenceBuilder
{
    internal CompiledSchemaConstraint Constraint { get; private set; }

    internal SqlReferenceBuilder(CompiledSchemaConstraint constraint) => Constraint = constraint;

    /// <summary>
    /// Chooses the action when a referenced row is deleted.
    /// </summary>
    /// <param name="action">The referential action.</param>
    /// <returns>This reference builder.</returns>
    public SqlReferenceBuilder OnDelete(CompiledSchemaReferentialAction action)
    {
        Constraint = Constraint with { OnDelete = action };
        return this;
    }

    /// <summary>
    /// Chooses the action when a referenced row is updated.
    /// </summary>
    /// <param name="action">The referential action.</param>
    /// <returns>This reference builder.</returns>
    public SqlReferenceBuilder OnUpdate(CompiledSchemaReferentialAction action)
    {
        Constraint = Constraint with { OnUpdate = action };
        return this;
    }

    private sealed class DebugView
    {
        public DebugView(SqlReferenceBuilder value) => _ = value;
    }
}
