namespace Assimalign.Cohesion.Database.Sql;

/// <summary>
/// How a SQL engine's build provisions one declared database (owner decision 55 of 2026-10-09):
/// set per database on <see cref="SqlDatabaseBuilder.Provisioning"/>, never per environment.
/// </summary>
public enum SqlProvisioningMode : byte
{
    /// <summary>
    /// Creates a missing database, stores the declared principals and runs each outstanding script
    /// from its committed prefix. This is the default.
    /// </summary>
    Apply = 0,

    /// <summary>
    /// Requires an existing database, each declared principal stored as it is declared, and matching
    /// completed receipts for the declared scripts. Suppliers run, but the engine executes no script
    /// statements.
    /// </summary>
    Verify = 1,
}
