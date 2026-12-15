using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Language;

/// <summary>
/// The null, uniqueness and output clauses of a SQL/JSON constructor or aggregate.
/// </summary>
[System.Diagnostics.DebuggerDisplay("RETURNING {Returning}")]
public sealed class SqlJsonConstructorOptions
{
    internal SqlJsonConstructorOptions(bool? absentOnNull, bool? withUniqueKeys, string? returning, DatabaseTypeInfo? returningType)
    {
        AbsentOnNull = absentOnNull;
        WithUniqueKeys = withUniqueKeys;
        Returning = returning;
        ReturningType = returningType;
    }

    /// <summary>
    /// Gets the explicit null policy, with true for ABSENT ON NULL and null for the operation's default.
    /// </summary>
    public bool? AbsentOnNull { get; }

    /// <summary>
    /// Gets the explicit uniqueness policy, with null for the operation's default.
    /// </summary>
    public bool? WithUniqueKeys { get; }

    /// <summary>
    /// Gets the explicit RETURNING declaration, or null for the inferred output type.
    /// </summary>
    public string? Returning { get; }

    /// <summary>
    /// Gets the resolved built-in RETURNING type, if present.
    /// </summary>
    public DatabaseTypeInfo? ReturningType { get; }
}
