using System.Collections.Generic;

using Assimalign.Cohesion.Database.Sql.Client;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Collects the parameters of a statement while its text is written.
/// </summary>
internal sealed class SqlStatement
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

    public SqlCommand CreateCommand(string text)
    {
        SqlCommand command = new(text);
        for (int i = 0; i < Parameters.Count; i++)
        {
            command.WithParameter($"@p{i}", Parameters[i]);
        }

        return command;
    }
}
