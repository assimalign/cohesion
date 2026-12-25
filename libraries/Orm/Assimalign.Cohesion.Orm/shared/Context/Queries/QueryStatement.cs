using System.Collections.Generic;

// Deviates from the repo RootNamespace rule per design decision: the ORM of each database compiles this file into its own
// assembly, and the type keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <summary>
/// Collects the parameters of a statement while its text is written. Each database adds how its client takes them.
/// </summary>
internal sealed partial class QueryStatement
{
    public List<object?> Parameters { get; } = [];

    /// <summary>
    /// Puts a name in quotes, so that it can be a reserved word or have any character.
    /// </summary>
    /// <param name="name">The name in the database.</param>
    /// <returns>The quoted name.</returns>
    public static string Quote(string name) => $"\"{name.Replace("\"", "\"\"")}\"";

    public string AddParameter(object? value)
    {
        Parameters.Add(value);
        return $"@p{Parameters.Count - 1}";
    }
}
