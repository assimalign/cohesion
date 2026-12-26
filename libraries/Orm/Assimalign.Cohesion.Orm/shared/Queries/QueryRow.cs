// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Is one row for a part of a query. Each database adds what its client returns.
/// </summary>
internal readonly partial struct QueryRow
{
    /// <summary>
    /// Reads a value.
    /// </summary>
    /// <param name="column">The index of the value among those of the part.</param>
    /// <param name="type">The stored type.</param>
    /// <param name="path">What names the value in an error message.</param>
    /// <returns>The stored value.</returns>
    /// <exception cref="System.InvalidOperationException">The stored type cannot hold the value.</exception>
    public partial object? Read(int column, StoredType type, object path);
}
