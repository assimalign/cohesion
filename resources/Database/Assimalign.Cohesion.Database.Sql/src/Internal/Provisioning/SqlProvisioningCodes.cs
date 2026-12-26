namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Diagnostic codes for database and script declarations.
/// </summary>
internal static class SqlProvisioningCodes
{
    /// <summary>
    /// An existing database whose default collation is not the declared one: a key's collation id
    /// is persisted in it and cannot change.
    /// </summary>
    internal const string CollationMismatch = "CS03102";

    /// <summary>
    /// A database declared in Verify mode does not exist.
    /// </summary>
    internal const string Drift = "CS03103";

    /// <summary>
    /// A database declared in Verify mode lacks a script or a principal as it is declared.
    /// </summary>
    internal const string Unverified = "CS03202";

    /// <summary>A startup script statement was refused.</summary>
    internal const string ScriptStatementRefused = "CS03204";

    /// <summary>
    /// A supplier returned an invalid list, name or body, or a name already declared.
    /// </summary>
    internal const string InvalidScriptDeclaration = "CS03206";
}
